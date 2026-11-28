using System.Reflection;
using NexaPanel.Agent.Hosting;

namespace NexaPanel.Agent;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 1 && args[0] == "--version")
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            Console.WriteLine($"NexaPanel Agent {version?.ToString(3)}");
            return 0;
        }

        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine("NexaPanel Agent — base de desenvolvimento para Windows x64.");
            Console.WriteLine("Uso: NexaPanel.Agent [--check | --version | --help]");
            Console.WriteLine("Sem argumento ou com --check: confere o ambiente e a configuração local e encerra.");
            return 0;
        }

        if (args.Length > 1 || (args.Length == 1 && args[0] != "--check"))
        {
            Console.Error.WriteLine("Argumento inválido. Use --help.");
            return 2;
        }

        return AgentBootstrap.Run();
    }
}
