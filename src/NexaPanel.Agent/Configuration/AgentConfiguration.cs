using System.Text.Json;
using System.Text;

namespace NexaPanel.Agent.Configuration;

internal sealed record AgentConfiguration
{
    public string ComputerName { get; init; } = Environment.MachineName;
    public string? ServerUrl { get; init; }
    public int IntervalSeconds { get; init; } = 5;
    public string Volumes { get; init; } = Path.GetPathRoot(Environment.SystemDirectory)![..2];
    public bool AllowMedia { get; init; }
    public bool AllowAudio { get; init; }

    public static AgentConfiguration Load(string directory)
    {
        var saved = Path.Combine(directory, "settings.json");
        var local = Path.Combine(AppContext.BaseDirectory, "appsettings.local.json");
        var path = File.Exists(saved) ? saved :
            File.Exists(local) ? local : Path.Combine(AppContext.BaseDirectory, "appsettings.json");

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<AgentConfiguration>(stream)
            ?? throw new JsonException("Configuração vazia.");
    }

    public static Uri? ParseServer(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) &&
        uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public string[] SelectedVolumes() => Volumes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(value => value.TrimEnd('\\').ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();

    public bool IsValid() => !string.IsNullOrWhiteSpace(ComputerName) && Encoding.UTF8.GetByteCount(ComputerName) <= 64 &&
        !ComputerName.Any(char.IsControl) && IntervalSeconds is 1 or 5 && Volumes is not null &&
        SelectedVolumes().All(value => value.Length == 2 && value[0] is >= 'A' and <= 'Z' && value[1] == ':') &&
        (ServerUrl is null || ParseServer(ServerUrl) is not null);
}
