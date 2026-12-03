using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using NexaPanel.Agent.Configuration;
using NexaPanel.Agent.Hosting;

namespace NexaPanel.Agent;

internal static class Program
{
    internal static readonly string AppVersion = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);

    [STAThread]
    private static int Main(string[] args)
    {
        bool check = args is ["--check"];
        bool background = args is ["--background"];
        bool console = args.Length > 0 && !background;
        if (console) AttachConsole(uint.MaxValue);

        if (args.Length == 1 && args[0] == "--version")
        {
            Console.WriteLine($"NexaPanel Agent {AppVersion}");
            return 0;
        }

        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine("NexaPanel.Agent [--background | --check | --version | --help]");
            return 0;
        }

        if (args.Length > 0 && !check && !background)
        {
            Console.Error.WriteLine("Argumento inválido. Use --help.");
            return 2;
        }

        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("O agente requer Windows x64.");
            return 1;
        }
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            using var mutex = new Mutex(false, @"Global\NexaPanel.Agent." + user.User?.Value);
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                if (!background && !check)
                    MessageBox.Show("O agente já está aberto na bandeja do Windows.", "NexaPanel Agent");
                return 0;
            }
            try
            {
                var store = new LocalState();
                var settings = store.Configuration();
                if (check)
                {
                    var valid = settings.IsValid();
                    Console.WriteLine(valid ? "Configuração local válida." : "Configuração local inválida.");
                    return valid ? 0 : 1;
                }
                ApplicationConfiguration.Initialize();
                using var window = new AgentWindow(store, settings, background);
                Application.Run(window);
                return 0;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            const string message = "Não foi possível abrir os dados locais do NexaPanel Agent.";
            if (console) Console.Error.WriteLine(message);
            else MessageBox.Show(message, "NexaPanel Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint process);
}
