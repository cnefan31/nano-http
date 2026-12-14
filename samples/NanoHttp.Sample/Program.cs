using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using NanoHttp.Http;
using NanoHttp.Sample;
using NanoHttp.Server;
using NanoHttp.Server.Hosting;
using NanoHttp.Server.Http;
using NanoHttp.Server.Security;
using NanoHttp.Server.WebSockets;

namespace NanoHttp.Sample;

/// <summary>
/// NanoHttp.Sample：演示 NanoHttp.Server 的路由、静态文件、JWT 鉴权、DI、WebSocket 与日志。
/// <code>
/// dotnet run -- --standalone   # 独立模式（自建 Main 循环）
/// dotnet run                   # 通用主机模式（IHost + DI + 日志 + 优雅停机）
/// </code>
/// </summary>
public static class Program
{
    private const string JwtSecret = "nanohttp_sample_jwt_secret_2026";
    private const int Port = 8091;

    public static async Task<int> Main(string[] args)
    {
        bool standalone = args.Contains("--standalone");
        return standalone
            ? await RunStandaloneAsync().ConfigureAwait(false)
            : await RunGenericHostAsync(args).ConfigureAwait(false);
    }

    private static void ConfigureServer(NanoWebServer server)
    {
        server.MapGet("/api/health", (req, res) => res.WriteAsync("ok"));
        server.MapGet("/api/runtime", (req, res) => res.WriteJsonAsync(
            JsonSerializer.Serialize(new RuntimeInfo(Environment.Version.ToString(), Environment.ProcessorCount), SampleJson.Default.RuntimeInfo)));
        server.MapPost("/api/login", (req, res) =>
        {
            string body = req.ReadBodyAsString();
            string token = Jwt.Generate("{\"sub\":\"demo\",\"exp\":" + NanoWebServer.UnixSeconds(3600) + "}", JwtSecret);
            _ = body;
            return res.WriteJsonAsync(JsonSerializer.Serialize(new LoginResponse(token), SampleJson.Default.LoginResponse));
        });
        server.MapGet("/api/di", (req, res) =>
        {
            var stamp = req.GetService<RequestCounter>();
            return res.WriteJsonAsync(JsonSerializer.Serialize(new DiInfo(stamp?.Next() ?? -1), SampleJson.Default.DiInfo));
        });
        server.MapPost("/api/echo", async (req, res) =>
        {
            string body = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
            await res.WriteAsync(body, ContentTypes.Json).ConfigureAwait(false);
        });
        server.MapGet("/api/info", (req, res) => res.WriteJsonAsync(JsonSerializer.Serialize(
            new InfoResponse(req.Method, req.Path, req.QueryString, req.Scheme, req.ProtocolVersion, req.RemoteEndPoint?.ToString()),
            SampleJson.Default.InfoResponse)));
    }

    private static void RegisterWebSocket(NanoWebServer server)
    {
        server.WebSockets.OnMessage = (clientId, message, reply) => reply("echo:" + message);
        server.WebSockets.OnConnectionChanged = (clientId, connected) =>
        {
            Console.WriteLine($"[ws] {clientId} {(connected ? "connected" : "disconnected")} (online={server.WebSockets.Count})");
            return Task.CompletedTask;
        };
    }

    private static async Task<int> RunGenericHostAsync(string[] args)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
        // 日志：改用 NLog。nlog.config 随程序发布，同时输出控制台与滚动文件。
        // 级别过滤在 nlog.config 的 rules 中完成（Microsoft.* 只记 Warning+）。
        builder.Logging.ClearProviders();
        builder.Logging.AddNLog();

        builder.Services.AddNanoServer(
            options =>
            {
                options.Host = "127.0.0.1";
                options.Port = Port;
                options.JwtSecret = JwtSecret;
                options.JwtClockSkew = TimeSpan.FromSeconds(30);
                options.BlacklistCleanupInterval = TimeSpan.FromMinutes(5);
                options.EnableCors = true;
                options.EnableWebSocket = true;
                options.EnableWebSocketHeartbeat = true;
                options.StaticFilePrefix = "/";
                options.StaticFileRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
                options.StaticFilesBeforeAuth = true;
                options.AnonymousPaths.Add("/api/health");
                options.AnonymousPaths.Add("/api/runtime");
                options.AnonymousPaths.Add("/api/login");
                options.AnonymousPaths.Add("/api/di");
                options.AnonymousPaths.Add("/");
                options.AnonymousPaths.Add("/index.html");
            },
            server =>
            {
                ConfigureServer(server);
            });

        builder.Services.AddSingleton<RequestCounter>();

        using IHost host = builder.Build();
        var server = host.Services.GetRequiredService<NanoWebServer>();
        RegisterWebSocket(server);

        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunStandaloneAsync()
    {
        await using var server = new NanoWebServer();
        server.Logger = new ConsoleLogger();
        server.EnableWebSocket = true;
        server.UseCors();
        server.AllowAnonymous("/api/health");
        server.AllowAnonymous("/api/runtime");
        server.AllowAnonymous("/api/login");
        server.AllowAnonymous("/api/di");
        server.AllowAnonymous("/");
        server.AllowAnonymous("/index.html");
        server.UseJwtAuth(JwtSecret);
        server.UseStaticFiles("/", Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        ConfigureServer(server);
        RegisterWebSocket(server);
        server.Listen("127.0.0.1", Port);

        await server.StartAsync().ConfigureAwait(false);
        Console.WriteLine($"NanoHttp.Sample 已启动：{server.Prefix}");

        var tcs = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => tcs.TrySetResult();
        await tcs.Task.ConfigureAwait(false);

        await server.StopAsync().ConfigureAwait(false);
        return 0;
    }
}

public sealed record RuntimeInfo(string Runtime, int Cpus);

public sealed record LoginResponse(string Token);

/// <summary>请求作用域计数器（演示 DI 的 Scoped 生命周期）。</summary>
public sealed class RequestCounter
{
    private int _value;
    public int Next() => ++_value;
}

/// <summary>最小的控制台日志器（独立模式不需要 Microsoft.Extensions.Logging 的 Console provider）。</summary>
internal sealed class ConsoleLogger : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Console.WriteLine($"[{logLevel}] {formatter(state, exception)}");
}
