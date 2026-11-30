using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace NexaPanel.Agent.Configuration;

internal sealed record PairingAttempt(string Key, string Secret, string Name, DateTimeOffset StartedAt);
internal sealed record Enrollment(string? Server, string DeviceId, string? ComputerId = null,
    string? Credential = null, PairingAttempt? Pending = null);

internal sealed class LocalState
{
    public string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaPanel", "Agent");
    private string IdentityPath => Path.Combine(DirectoryPath, "identity.bin");

    public LocalState()
    {
        var folder = Directory.CreateDirectory(DirectoryPath);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Usuário indisponível.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        folder.SetAccessControl(security);
    }

    public AgentConfiguration Configuration() => AgentConfiguration.Load(DirectoryPath);
    public void Save(AgentConfiguration config) => Write(Path.Combine(DirectoryPath, "settings.json"), JsonSerializer.SerializeToUtf8Bytes(config));

    public Enrollment ReadEnrollment()
    {
        if (!File.Exists(IdentityPath))
        {
            var created = new Enrollment(null, Guid.NewGuid().ToString("N"));
            Save(created);
            return created;
        }

        var decrypted = Dpapi.Transform(File.ReadAllBytes(IdentityPath), false);
        try
        {
            return JsonSerializer.Deserialize<Enrollment>(decrypted) ?? throw new JsonException("Identidade vazia.");
        }
        finally { CryptographicOperations.ZeroMemory(decrypted); }
    }

    public void Save(Enrollment enrollment) => Write(IdentityPath, Dpapi.Transform(JsonSerializer.SerializeToUtf8Bytes(enrollment), true));

    internal static void Write(string path, byte[] data)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(data);
            file.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    public void Log(string status)
    {
        try
        {
            var path = Path.Combine(DirectoryPath, "agent.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                File.Move(path, path + ".1", true);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {status}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public nint Data; }

    public static byte[] Transform(byte[] bytes, bool protect)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var output = new Blob();
        try
        {
            var input = new Blob { Length = bytes.Length, Data = handle.AddrOfPinnedObject() };
            const int uiForbidden = 1;
            bool ok = protect
                ? CryptProtectData(ref input, null, 0, 0, 0, uiForbidden, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, uiForbidden, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            handle.Free();
            if (protect) CryptographicOperations.ZeroMemory(bytes);
            if (output.Data != 0)
            {
                if (!protect)
                    for (int index = 0; index < output.Length; index++) Marshal.WriteByte(output.Data, index, 0);
                LocalFree(output.Data);
            }
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
