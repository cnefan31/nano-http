using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Hosting;
using NanoHttp.Launcher.SelfTest;

namespace NanoHttp.Launcher;

/// <summary>
/// NanoHttp.Launcher：一个主机，三个协议，一个依赖注入容器，一份数据。
/// <code>
/// dotnet run                          # HTTP 8095（含 /mcp）+ OPC UA 4841
/// dotnet run -- --http 8095 --opcua 4841
/// dotnet run -- --selftest            # 进程内自测（不起网络）
/// </code>
/// </summary>
public static class Program
{
    private const int DefaultHttpPort = 8095;
    private const int DefaultOpcUaPort = 4841;

    /// <summary>入口。</summary>
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--selftest"))
        {
            return await LauncherSelfTest.RunAsync().ConfigureAwait(false);
        }

        int httpPort = ReadPort(args, "--http", DefaultHttpPort);
        int opcUaPort = ReadPort(args, "--opcua", DefaultOpcUaPort);

        return await RunHostAsync(args, httpPort, opcUaPort).ConfigureAwait(false);
    }

    private static int ReadPort(string[] args, string flag, int fallback)
    {
        int index = Array.IndexOf(args, flag);
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int parsed)) return parsed;
        return fallback;
    }

    private static async Task<int> RunHostAsync(string[] args, int httpPort, int opcUaPort)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        ServiceRegistration.AddLauncher(builder.Services, httpPort, opcUaPort);

        IHost host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
