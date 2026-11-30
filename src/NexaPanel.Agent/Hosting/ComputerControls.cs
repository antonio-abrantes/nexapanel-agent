using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NexaPanel.Agent.Configuration;
using NexaPanel.Agent.Metrics;
using Windows.Media.Control;

namespace NexaPanel.Agent.Hosting;

internal sealed record CommandReply(string RequestId, string Command, string Status);

internal sealed class ComputerControls(Func<AgentConfiguration> settings, CommandJournal journal) : IDisposable
{
    private static readonly MetricOrigin Player = new("windows-media", "media_session");
    private static readonly MetricOrigin Audio = new("windows-core-audio", "system");
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool sentReadings;
    private string? lastPlayer;

    public async Task<string[]> CollectAsync(List<Metric> metrics, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var options = settings();
            bool interactive = (options.AllowMedia || options.AllowAudio) && DesktopAvailable();
            var now = DateTime.UtcNow;
            List<string> commands = [];
            if (!options.AllowMedia && !options.AllowAudio && !sentReadings) return [];
            sentReadings = options.AllowMedia || options.AllowAudio;
            lastPlayer = null;
            string? player = null, title = null;
            bool? playing = null;
            int? volume = null;
            bool? mute = null;
            if (interactive && options.AllowMedia)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    var session = await CurrentSessionAsync(timeout.Token);
                    if (session is not null)
                    {
                        var info = session.GetPlaybackInfo();
                        lastPlayer = session.SourceAppUserModelId;
                        player = LimitText(lastPlayer);
                        if (info is not null)
                        {
                            playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                            if (info.Controls.IsPlayPauseToggleEnabled) commands.Add("media.playPause");
                            if (info.Controls.IsNextEnabled) commands.Add("media.next");
                            if (info.Controls.IsPreviousEnabled) commands.Add("media.previous");
                        }
                        title = LimitText((await session.TryGetMediaPropertiesAsync().AsTask(timeout.Token))?.Title);
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested && (Unavailable(error) || error is OperationCanceledException)) { }
            }
            if (interactive && options.AllowAudio)
            {
                try
                {
                    (volume, mute) = AudioEndpoint.Read();
                    commands.AddRange(["audio.setVolume", "audio.setMute"]);
                }
                catch (Exception error) when (Unavailable(error)) { }
            }
            metrics.Add(Metric.Read("media.player", "text", "text", player, now, Player));
            metrics.Add(Metric.Read("media.title", "text", "text", title, now, Player));
            metrics.Add(Metric.Read("media.playing", "boolean", "bool", playing, now, Player));
            metrics.Add(Metric.Read("audio.volume.percent", "number", "%", volume, now, Audio));
            metrics.Add(Metric.Read("audio.mute", "boolean", "bool", mute, now, Audio));
            return commands.ToArray();
        }
        finally { gate.Release(); }
    }

    public async Task<CommandReply> ExecuteAsync(JsonElement payload, CancellationToken token)
    {
        var requestId = payload.GetProperty("requestId").GetString() ?? throw new JsonException();
        var command = payload.GetProperty("command").GetString() ?? throw new JsonException();
        if (requestId.Length is < 1 or > 64 || requestId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_') ||
            !DateTimeOffset.TryParse(payload.GetProperty("expiresAt").GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var expires)) throw new JsonException();
        var parameters = payload.GetProperty("params");
        bool mediaCommand = command is "media.playPause" or "media.next" or "media.previous";
        double percent = 0;
        bool valid = parameters.ValueKind == JsonValueKind.Object && command switch
        {
            "audio.setVolume" => parameters.EnumerateObject().Count() == 1 &&
                parameters.TryGetProperty("percent", out var level) && level.ValueKind == JsonValueKind.Number &&
                level.TryGetDouble(out percent) && percent is >= 0 and <= 100,
            "audio.setMute" => parameters.EnumerateObject().Count() == 1 &&
                parameters.TryGetProperty("mute", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => mediaCommand && !parameters.EnumerateObject().Any()
        };
        if (!valid) throw new JsonException();
        bool mute = command == "audio.setMute" && parameters.GetProperty("mute").GetBoolean();
        var intent = command switch
        {
            "audio.setVolume" => command + ":" + percent.ToString("R", CultureInfo.InvariantCulture),
            "audio.setMute" => command + ":" + mute,
            _ => command
        };

        await gate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (expires <= now || expires > now.AddSeconds(30)) return new(requestId, command, "expired");
            if (!Allowed() || !DesktopAvailable()) return new(requestId, command, "unavailable");
            CommandEntry? previous;
            try { previous = journal.Begin(requestId, intent, now); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return new(requestId, command, "unavailable");
            }
            if (previous is not null)
                return new(requestId, command, previous.Intent == intent ? previous.Status : "failed");
            var status = "unavailable";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) status = "expired";
            else
            {
                deadline.CancelAfter(remaining);
                bool dispatched = false;
                try
                {
                    var playerSession = mediaCommand ? await CurrentSessionAsync(deadline.Token) : null;
                    deadline.Token.ThrowIfCancellationRequested();
                    if (Allowed() && DesktopAvailable() && DateTimeOffset.UtcNow < expires)
                    {
                        if (mediaCommand && lastPlayer is not null && playerSession?.SourceAppUserModelId == lastPlayer &&
                            playerSession.GetPlaybackInfo()?.Controls is { } controls)
                        {
                            var enabled = command switch
                            {
                                "media.playPause" => controls.IsPlayPauseToggleEnabled,
                                "media.next" => controls.IsNextEnabled,
                                _ => controls.IsPreviousEnabled
                            };
                            if (enabled)
                            {
                                dispatched = true;
                                var operation = command switch
                                {
                                    "media.playPause" => playerSession.TryTogglePlayPauseAsync(),
                                    "media.next" => playerSession.TrySkipNextAsync(),
                                    _ => playerSession.TrySkipPreviousAsync()
                                };
                                status = await operation.AsTask(deadline.Token) ? "accepted" : "failed";
                            }
                        }
                        else if (!mediaCommand)
                        {
                            status = AudioEndpoint.Apply(command, percent, mute,
                                () => Allowed() && !deadline.IsCancellationRequested && DateTimeOffset.UtcNow < expires && DesktopAvailable(),
                                () => dispatched = true) ? "accepted" : "unavailable";
                        }
                    }
                }
                catch (OperationCanceledException) { status = dispatched ? "uncertain" : "expired"; }
                catch (Exception error) when (Unavailable(error)) { status = dispatched ? "uncertain" : "unavailable"; }
            }
            try { journal.Finish(requestId, status); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { status = "uncertain"; }
            return new(requestId, command, status);
        }
        finally { gate.Release(); }

        bool Allowed() => mediaCommand ? settings().AllowMedia : settings().AllowAudio;
    }

    private static async Task<GlobalSystemMediaTransportControlsSession?> CurrentSessionAsync(CancellationToken token) =>
        (await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token)).GetCurrentSession();

    private static bool Unavailable(Exception error) => error is COMException or UnauthorizedAccessException or InvalidOperationException;

    private static string? LimitText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var output = new StringBuilder();
        var bytes = 0;
        foreach (var rune in input.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            bytes += rune.Utf8SequenceLength;
            if (bytes > 96) break;
            output.Append(rune);
        }
        return output.Length == 0 ? null : output.ToString();
    }

    private static bool DesktopAvailable()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 8, out var state, out var bytes)) return false;
        try
        {
            if (bytes < sizeof(int) || Marshal.ReadInt32(state) != 0) return false;
        }
        finally { WTSFreeMemory(state); }
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(64);
            return GetUserObjectInformationW(desktop, 2, name, 128, out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int field, out IntPtr state, out int length);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr state);

    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder name, uint bytes, out uint needed);

    public void Dispose() => gate.Dispose();
}
