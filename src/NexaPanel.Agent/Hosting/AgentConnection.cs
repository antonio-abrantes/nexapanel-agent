using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexaPanel.Agent.Configuration;
using NexaPanel.Agent.Metrics;

namespace NexaPanel.Agent.Hosting;

internal sealed record AgentStatus(string Text, string? PairingCode = null);

internal sealed class AgentConnection(LocalState store, AgentConfiguration settings,
    Func<AgentConfiguration> currentSettings, IProgress<AgentStatus> progress)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Identifier = new("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Credential = new("^[!-~]{1,256}$", RegexOptions.CultureInvariant);
    private static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
    private readonly Uri server = AgentConfiguration.ParseServer(settings.ServerUrl)!;

    public async Task RunAsync(bool requestPairing, CancellationToken stop)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(8) };
        var enrollment = store.ReadEnrollment();
        if (enrollment.Server != server.AbsoluteUri)
            enrollment = new Enrollment(server.AbsoluteUri, enrollment.DeviceId);

        if (enrollment.Credential is null)
        {
            if (!requestPairing && enrollment.Pending is null)
            {
                Show("Pronto para parear.");
                return;
            }
            if (enrollment.Pending is null || enrollment.Pending.StartedAt.AddMinutes(10) <= DateTimeOffset.UtcNow)
            {
                if (!requestPairing)
                {
                    Show("Código expirado. Solicite um novo pareamento.");
                    return;
                }
                enrollment = enrollment with { Pending = new PairingAttempt(Guid.NewGuid().ToString("N"),
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), settings.ComputerName, DateTimeOffset.UtcNow) };
                store.Save(enrollment);
            }

            enrollment = await PairAsync(client, enrollment, stop);
            if (enrollment.Credential is null) return;
        }

        using var transport = new HttpMessageInvoker(handler, disposeHandler: false);
        using var collector = new ComputerMetrics(settings.SelectedVolumes());
        using var controls = new ComputerControls(currentSettings, new CommandJournal(store.DirectoryPath));
        var retry = 2;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                Show("Conectando ao servidor.");
                await SessionAsync(transport, enrollment, collector, controls, () => retry = 2, stop);
            }
            catch (RevokedException)
            {
                store.Save(enrollment with { Credential = null, ComputerId = null, Pending = null });
                Show("Acesso revogado ou inválido. Solicite um novo pareamento.");
                return;
            }
            catch (Exception exception) when (!stop.IsCancellationRequested &&
                exception is WebSocketException or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                Show("Offline. Tentando reconectar.");
            }
            await Task.Delay(TimeSpan.FromSeconds(retry) + TimeSpan.FromMilliseconds(Random.Shared.Next(1000)), stop);
            retry = Math.Min(retry * 2, 30);
        }
    }

    private async Task<Enrollment> PairAsync(HttpClient client, Enrollment enrollment, CancellationToken stop)
    {
        var attempt = enrollment.Pending!;
        string? code = null;
        string? id = null;
        bool exchanging = false;
        int retry = 2;
        while (attempt.StartedAt.AddMinutes(10) > DateTimeOffset.UtcNow)
        {
            try
            {
                if (id is null)
                {
                    using var create = new HttpRequestMessage(HttpMethod.Post, "api/v1/pairings")
                    {
                        Content = JsonContent.Create(new {
                            kind = "agent", deviceId = enrollment.DeviceId, name = attempt.Name,
                            requestSecret = attempt.Secret, protocolVersion = 1
                        }, options: Json),
                    };
                    create.Headers.TryAddWithoutValidation("Idempotency-Key", attempt.Key);
                    var response = await RequestAsync(client, create, stop);
                    id = RequireId(response, "id");
                    code = RequireId(response, "code");
                }
                Show("Aguardando aprovação na administração do NexaPanel.", code);
                using var poll = new HttpRequestMessage(HttpMethod.Get, $"api/v1/pairings/{id}/status");
                poll.Headers.Authorization = new("Bearer", attempt.Secret);
                var state = await RequestAsync(client, poll, stop);
                var status = ReadString(state, "status");
                if (status == "approved")
                {
                    exchanging = true;
                    using var exchange = new HttpRequestMessage(HttpMethod.Post, $"api/v1/pairings/{id}/exchange")
                    {
                        Content = JsonContent.Create(new { }, options: Json),
                    };
                    exchange.Headers.Authorization = new("Bearer", attempt.Secret);
                    var result = await RequestAsync(client, exchange, stop);
                    var computer = RequireId(result, "computerId");
                    var credential = ReadString(result, "credential");
                    if (credential is null || !Credential.IsMatch(credential)) throw new JsonException("Credencial inválida.");
                    var paired = enrollment with { ComputerId = computer, Credential = credential, Pending = null };
                    store.Save(paired);
                    return paired;
                }
                if (status != "pending")
                {
                    Show(status == "expired" ? "Código expirado. Solicite um novo pareamento." : "Pareamento recusado ou encerrado.");
                    break;
                }
                retry = 2;
            }
            catch (PairingException exception) when (exception.Status == HttpStatusCode.TooManyRequests ||
                (int)exception.Status >= 500)
            {
                Show("Pareamento aguardando conexão com o servidor.", code);
                retry = Math.Min(retry * 2, 30);
            }
            catch (PairingException exception)
            {
                Show(exception.Code switch {
                    "pairing_consumed" => "A entrega foi interrompida. Solicite um novo código de pareamento.",
                    "pairing_expired" => "Código expirado. Solicite um novo pareamento.",
                    "conflict" => "Já existe uma solicitação para este computador. Aguarde a expiração ou recuse a solicitação na web.",
                    _ => "Pareamento recusado ou indisponível.",
                });
                break;
            }
            catch (Exception exception) when (!stop.IsCancellationRequested &&
                exception is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                Show(exchanging ? "Entrega da credencial interrompida. Conferindo com o servidor." :
                    "Pareamento aguardando conexão com o servidor.", code);
                retry = Math.Min(retry * 2, 30);
            }
            await Task.Delay(TimeSpan.FromSeconds(retry), stop);
        }

        if (attempt.StartedAt.AddMinutes(10) <= DateTimeOffset.UtcNow)
            Show("Código expirado. Solicite um novo pareamento.");
        var cleared = enrollment with { Pending = null };
        store.Save(cleared);
        return cleared;
    }

    private static async Task<JsonElement> RequestAsync(HttpClient client, HttpRequestMessage request, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.Content.Headers.ContentLength > 8192) throw new JsonException("Resposta grande.");
        await using var body = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[8193];
        int length = 0;
        while (length < buffer.Length)
        {
            int count = await body.ReadAsync(buffer.AsMemory(length), token);
            if (count == 0) break;
            length += count;
        }
        if (length == buffer.Length) throw new JsonException("Resposta grande.");
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                using var error = JsonDocument.Parse(buffer.AsMemory(0, length));
                code = ReadString(error.RootElement, "code");
            }
            catch (JsonException) { }
            throw new PairingException(response.StatusCode, code);
        }
        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
        return document.RootElement.Clone();
    }

    private async Task SessionAsync(HttpMessageInvoker transport, Enrollment enrollment, ComputerMetrics collector,
        ComputerControls controls, Action connected, CancellationToken stop)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + enrollment.Credential);
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
        handshake.CancelAfter(TimeSpan.FromSeconds(8));
        var destination = new UriBuilder(server) { Scheme = server.Scheme == "https" ? "wss" : "ws", Path = "/ws/v1/agents" };
        try { await socket.ConnectAsync(destination.Uri, transport, handshake.Token); }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new RevokedException();
        }

        using var sequenceLock = new SemaphoreSlim(1, 1);
        using var sessionStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = sessionStop.Token;
        int sequence = 0;
        string? session = null;
        const int wireLimit = 4096;
        int sendLimit = wireLimit;
        async Task SendAsync(string type, object payload, CancellationToken cancel)
        {
            await sequenceLock.WaitAsync(cancel);
            try
            {
                var messageId = Guid.NewGuid().ToString("N");
                var bytes = session is null
                    ? JsonSerializer.SerializeToUtf8Bytes(new { protocolVersion = 1, type, messageId, sequence = ++sequence, payload }, Json)
                    : JsonSerializer.SerializeToUtf8Bytes(new { protocolVersion = 1, type, messageId, sessionId = session, sequence = ++sequence, payload }, Json);
                if (bytes.Length > sendLimit) throw new IOException("Limite da mensagem excedido.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            }
            finally { sequenceLock.Release(); }
        }

        collector.Begin();
        var capabilities = collector.Capabilities;
        await SendAsync("hello", new { appVersion = Version, deviceId = enrollment.DeviceId,
            capabilities, limits = new { maxMessageBytes = wireLimit, maxLogicalProcessors = collector.LogicalCount } }, handshake.Token);
        var welcome = await ReceiveAsync(socket, wireLimit, handshake.Token);
        if (ReadString(welcome, "type") != "welcome" || !welcome.TryGetProperty("payload", out var welcomePayload))
            throw new JsonException("Resposta de sessão inválida.");
        session = RequireId(welcome, "sessionId");
        int offline = Number(welcomePayload, "offlineTimeoutMs", 2000, 90000);
        bool cpuThermalMetrics = welcomePayload.TryGetProperty("cpuThermalMetrics", out var thermalMetrics) &&
            thermalMetrics.ValueKind == JsonValueKind.True;
        bool cpuTjMax = welcomePayload.TryGetProperty("cpuTjMax", out var tjMaxSupport) &&
            tjMaxSupport.ValueKind == JsonValueKind.True;
        bool mediaCommands = welcomePayload.TryGetProperty("mediaCommands", out var mediaSupport) &&
            mediaSupport.ValueKind == JsonValueKind.True;
        sendLimit = Math.Min(wireLimit, Number(welcomePayload, "maxMessageBytes", 1024, 16384));
        int received = Number(welcome, "sequence", 1, int.MaxValue);
        connected();
        Show("Conectado. Enviando métricas autorizadas.");

        async Task ListenAsync()
        {
            while (!token.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(offline);
                var message = await ReceiveAsync(socket, wireLimit, timeout.Token);
                if (ReadString(message, "sessionId") != session) throw new JsonException("Sessão inválida.");
                received = Number(message, "sequence", received + 1, int.MaxValue);
                if (ReadString(message, "type") == "heartbeat")
                    await SendAsync("heartbeat.ack", new { }, token);
                else if (mediaCommands && ReadString(message, "type") == "command.execute")
                {
                    var reply = await controls.ExecuteAsync(message.GetProperty("payload"), token);
                    await SendAsync("command.result", reply, token);
                }
                else if (ReadString(message, "type") == "error" && message.TryGetProperty("payload", out var error) &&
                    ReadString(error, "code") is "revoked" or "unauthorized")
                    throw new RevokedException();
            }
        }

        async Task PublishAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.IntervalSeconds));
            while (await timer.WaitForNextTickAsync(token))
            {
                var records = collector.Collect();
                var commands = mediaCommands ? await controls.CollectAsync(records, token) : [];
                var nextCapabilities = collector.Capabilities with { Commands = commands };
                if (nextCapabilities with { Commands = capabilities.Commands } != capabilities ||
                    !commands.SequenceEqual(capabilities.Commands))
                {
                    await SendAsync("capabilities.update", nextCapabilities, token);
                    capabilities = nextCapabilities;
                }
                var batch = new List<Metric>();
                var size = 256;
                foreach (var metric in records)
                {
                    if (!cpuThermalMetrics && metric.Key is CpuPackageTemperature.AverageKey or CpuPackageTemperature.HeadroomKey)
                        continue;
                    if (!cpuTjMax && metric.Key == CpuPackageTemperature.TjMaxKey) continue;
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(metric, Json).Length + 1;
                    if (batch.Count > 0 && (size + bytes > sendLimit || batch.Count == 32))
                    {
                        await SendAsync("metrics.update", new { values = batch }, token);
                        batch.Clear();
                        size = 256;
                    }
                    if (size + bytes > sendLimit) continue;
                    batch.Add(metric);
                    size += bytes;
                }
                if (batch.Count > 0) await SendAsync("metrics.update", new { values = batch }, token);
            }
        }

        Task listener = ListenAsync();
        Task publisher = PublishAsync();
        Task first = await Task.WhenAny(listener, publisher);
        sessionStop.Cancel();
        try { await first; }
        finally
        {
            try { await (first == listener ? publisher : listener); }
            catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or IOException or JsonException) { }
        }
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, int limit, CancellationToken token)
    {
        byte[] buffer = new byte[limit];
        int length = 0;
        while (length < buffer.Length)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            if (frame.MessageType != WebSocketMessageType.Text) throw new IOException("Conexão encerrada.");
            length += frame.Count;
            if (!frame.EndOfMessage) continue;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (Number(json.RootElement, "protocolVersion", 1, 1) != 1) throw new JsonException("Protocolo incompatível.");
            return json.RootElement.Clone();
        }
        throw new IOException("Mensagem grande.");
    }

    private void Show(string text, string? code = null)
    {
        progress.Report(new AgentStatus(text, code));
        store.Log(text);
    }

    private static string? ReadString(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
    private static string RequireId(JsonElement value, string key) =>
        ReadString(value, key) is { } id && Identifier.IsMatch(id) ? id : throw new JsonException("Identificador inválido.");
    private static int Number(JsonElement value, string key, int min, int max) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt32(out var number) && number >= min && number <= max ? number : throw new JsonException("Número inválido.");

    private sealed class PairingException(HttpStatusCode status, string? code) : Exception
    {
        public HttpStatusCode Status { get; } = status;
        public string? Code { get; } = code;
    }

    private sealed class RevokedException : Exception;
}
