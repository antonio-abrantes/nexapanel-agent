using NexaPanel.Agent.Configuration;

namespace NexaPanel.Agent.Hosting;

internal static class AgentBootstrap
{
    public static int Run()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("Esta base requer Windows x64.");
            return 1;
        }

        AgentConfiguration configuration;
        try
        {
            configuration = AgentConfiguration.Load(AppContext.BaseDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine("Não foi possível ler a configuração JSON local do agente.");
            return 1;
        }

        if (!configuration.IsValid())
        {
            Console.Error.WriteLine("Configuração inválida: informe ComputerName e ServerUrl nulo ou uma URL HTTPS sem credenciais.");
            return 1;
        }

        Console.WriteLine("NexaPanel Agent: fundação local pronta.");
        Console.WriteLine(configuration.ServerUrl is null
            ? "Servidor ainda não configurado."
            : "Endereço do servidor configurado; conectividade ainda planejada.");
        Console.WriteLine("Pareamento, métricas, mídia e bandeja serão implementados nas próximas fases.");
        return 0;
    }
}
