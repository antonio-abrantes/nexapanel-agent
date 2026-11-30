using System.Text.Json;
using NexaPanel.Agent.Configuration;

namespace NexaPanel.Agent.Hosting;

internal sealed record CommandEntry(string Intent, DateTimeOffset RetainUntil, string Status);

internal sealed class CommandJournal(string directory)
{
    private const int Capacity = 256;
    private string PathName => Path.Combine(directory, "command-journal.json");
    private Dictionary<string, CommandEntry>? entries;

    public CommandEntry? Begin(string requestId, string intent, DateTimeOffset now)
    {
        var current = Load();
        if (current.TryGetValue(requestId, out var existing) && existing.RetainUntil > now)
            return existing;

        var retained = current.Where(entry => entry.Value.RetainUntil > now).ToDictionary();
        if (retained.Count >= Capacity) throw new IOException("Registro de comandos cheio.");
        retained.Add(requestId, new(intent, now.AddHours(24), "uncertain"));
        Save(retained);
        return null;
    }

    public void Finish(string requestId, string status)
    {
        var current = new Dictionary<string, CommandEntry>(Load());
        current[requestId] = current[requestId] with { Status = status };
        Save(current);
    }

    private Dictionary<string, CommandEntry> Load()
    {
        if (entries is not null) return entries;
        try
        {
            using var input = File.OpenRead(PathName);
            if (input.Length > 65536) throw new IOException("Registro de comandos inválido.");
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CommandEntry>>(input);
            if (loaded is null || loaded.Count > Capacity || loaded.Values.Any(value => value is null))
                throw new IOException("Registro de comandos inválido.");
            return entries = loaded;
        }
        catch (FileNotFoundException) { return entries = []; }
    }

    private void Save(Dictionary<string, CommandEntry> values)
    {
        LocalState.Write(PathName, JsonSerializer.SerializeToUtf8Bytes(values));
        entries = values;
    }
}
