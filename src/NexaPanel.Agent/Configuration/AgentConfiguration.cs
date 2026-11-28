using System.Text.Json;

namespace NexaPanel.Agent.Configuration;

internal sealed record AgentConfiguration
{
    public string ComputerName { get; init; } = "NexaPanel PC";
    public string? ServerUrl { get; init; }

    public static AgentConfiguration Load(string directory)
    {
        var localPath = Path.Combine(directory, "appsettings.local.json");
        var path = File.Exists(localPath)
            ? localPath
            : Path.Combine(directory, "appsettings.json");

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<AgentConfiguration>(stream)
            ?? throw new JsonException("Configuração vazia.");
    }

    public bool IsValid()
    {
        if (string.IsNullOrWhiteSpace(ComputerName))
        {
            return false;
        }

        return ServerUrl is null ||
            (Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri) &&
             uri.Scheme == Uri.UriSchemeHttps &&
             string.IsNullOrEmpty(uri.UserInfo));
    }
}
