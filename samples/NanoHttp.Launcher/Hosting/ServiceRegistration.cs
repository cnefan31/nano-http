using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;
using NanoHttp.Launcher.Hosting;
using NanoHttp.Launcher.Jobs;
using NanoHttp.Launcher.Protocols.Http;
using NanoHttp.Launcher.Protocols.Mcp;
using NanoHttp.Launcher.Protocols.OpcUa;
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;
using NanoHttp.OpcUa;
using NanoHttp.Server.Hosting;

namespace NanoHttp.Launcher.Hosting;

/// <summary>
/// 依赖注入注册：一个容器里同时装「共享数据层 + 后台任务 + 三个协议」。
/// 三协议都从同一个容器解析同一个 <see cref="DeviceState"/>。
/// </summary>
public static class ServiceRegistration
{
    /// <summary>
    /// 把三个协议与共享数据注册进同一个 <see cref="IServiceCollection"/>。
    /// 自测也直接用它（不启网络时手工 start 各组件）。
    /// </summary>
    public static void AddLauncher(IServiceCollection services, int httpPort, int opcUaPort)
    {
        // ---- 共享数据（单例，三协议共用） ----
        services.AddSingleton<DeviceState>();
        services.AddSingleton<SingletonProbe>();
        services.AddScoped<ScopedProbe>();
        services.AddTransient<TransientProbe>();
        services.AddScoped<ScopeProbe>();

        // ---- 后台任务 ----
        services.AddSingleton<JobRegistry>(sp => new JobRegistry(new PeriodicJob[]
        {
            sp.GetRequiredService<SamplerJob>(),
            sp.GetRequiredService<CounterJob>(),
            sp.GetRequiredService<StatsJob>(),
        }));
        services.AddSingleton<SamplerJob>();
        services.AddSingleton<CounterJob>();
        services.AddSingleton<StatsJob>();
        services.AddHostedService(sp => sp.GetRequiredService<SamplerJob>());
        services.AddHostedService(sp => sp.GetRequiredService<CounterJob>());
        services.AddHostedService(sp => sp.GetRequiredService<StatsJob>());

        // ---- HTTP（NanoHttp.Server，含 /mcp 端点） ----
        services.AddNanoServer(o =>
        {
            o.Host = "127.0.0.1";
            o.Port = httpPort;
            o.EnableCors = true;
            o.AnonymousPaths.Add("/api/health");
        }, server =>
        {
            // 静态页面：浏览器打开 http://127.0.0.1:8095/ 即是可视化测试台。
            // wwwroot/index.html 随程序发布（CopyToOutputDirectory）。
            server.UseStaticFiles("/", Path.Combine(AppContext.BaseDirectory, "wwwroot"), 0);
            HttpApi.Map(server);
        });

        // HTTP 侧要拿到依赖注入容器（每请求作用域）
        services.AddSingleton<McpServer>(sp => McpTools.Build(
            sp.GetRequiredService<DeviceState>(),
            sp.GetRequiredService<JobRegistry>()));

        // ---- MCP（挂在 HTTP 的 /mcp 上，与 HTTP API 同端口） ----
        services.AddSingleton<McpHttpTransport>(sp => new McpHttpTransport(
            sp.GetRequiredService<McpServer>(),
            new McpHttpOptions { Path = "/mcp", EnableSubscriptions = false }));

        // ---- OPC UA（独立端口） ----
        services.AddSingleton(sp => new OpcUaServer(new OpcUaServerOptions
        {
            ApplicationName = "NanoHttp.Launcher",
            ApplicationUri = "urn:nanohttp:launcher",
            Port = opcUaPort,
            ListenAddress = System.Net.IPAddress.Loopback,
            Logger = sp.GetService<ILogger<OpcUaServer>>(),
        }));

        services.AddSingleton<OpcUaBridge>();
        services.AddHostedService(sp => sp.GetRequiredService<OpcUaBridge>());

        // ---- 蓝图：把 MCP 端点与 OPC UA 启动挂到托管服务上 ----
        services.AddHostedService<LauncherHost>();
    }
}
