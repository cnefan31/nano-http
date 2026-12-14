using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NanoHttp.Server.Routing;

namespace NanoHttp.Server.Hosting;

/// <summary>把 NanoHttp.Server 注册进 .NET 依赖注入容器的扩展。</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册 NanoHttp.Server 为后台托管服务。
    /// </summary>
    public static IServiceCollection AddNanoServer(
        this IServiceCollection services,
        Action<NanoServerOptions>? configureOptions = null,
        Action<NanoWebServer>? configureServer = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (configureOptions is not null)
        {
            services.Configure(configureOptions);
        }

        services.TryAddSingleton<NanoWebServer>(sp =>
        {
            var server = new NanoWebServer();

            server.Logger = sp.GetService<ILogger<NanoWebServer>>() ?? (ILogger)NullLogger.Instance;
            server.WebSockets.Logger = sp.GetService<ILogger<WebSockets.WebSocketHub>>() ?? (ILogger)NullLogger.Instance;

            var options = sp.GetService<IOptions<NanoServerOptions>>()?.Value;

            if (options is not null)
            {
                ApplyOptions(server, options);
                configureServer?.Invoke(server);
                ApplySecurityAndStatic(server, options);
            }
            else
            {
                configureServer?.Invoke(server);
            }

            return server;
        });

        services.TryAddSingleton<WebSockets.WebSocketHub>(sp =>
            sp.GetRequiredService<NanoWebServer>().WebSockets);

        services.TryAddSingleton<NanoServerHost>(sp =>
        {
            NanoWebServer server = sp.GetRequiredService<NanoWebServer>();
            server.ServiceProvider ??= sp;
            return new NanoServerHost(server, configure: null, logger: sp.GetService<ILogger<NanoServerHost>>());
        });

        services.AddHostedService(sp => sp.GetRequiredService<NanoServerHost>());

        return services;
    }

    private static void ApplyOptions(NanoWebServer server, NanoServerOptions options)
    {
        server.Options.Host = options.Host;
        server.Options.Port = options.Port;
        server.Options.EnableWebSocket = options.EnableWebSocket;
        server.Options.JwtSecret = options.JwtSecret;
        server.Options.JwtClockSkew = options.JwtClockSkew;
        server.Options.BlacklistCleanupInterval = options.BlacklistCleanupInterval;

        server.EnableWebSocket = options.EnableWebSocket;
        server.WebSockets.Options.MaxConnections = options.WebSocketMaxConnections;
        server.WebSockets.Options.EnableHeartbeat = options.EnableWebSocketHeartbeat;
        server.WebSockets.Options.HeartbeatTimeout = options.WebSocketHeartbeatTimeout;

        foreach (string path in options.AnonymousPaths)
        {
            server.AllowAnonymous(path);
        }

        if (options.EnableCors)
        {
            server.UseCors(options.CorsAllowedOrigin);
        }

        if (options.ListenHost is not null || options.ListenPort is not null)
        {
            server.Listen(options.ListenHost ?? options.Host ?? "127.0.0.1", options.ListenPort ?? options.Port);
        }
        else
        {
            server.Listen(options.Host ?? "127.0.0.1", options.Port);
        }
    }

    private static void ApplySecurityAndStatic(NanoWebServer server, NanoServerOptions options)
    {
        bool hasStatic = !string.IsNullOrEmpty(options.StaticFilePrefix) && !string.IsNullOrEmpty(options.StaticFileRoot);
        bool hasAuth = !string.IsNullOrEmpty(options.JwtSecret);

        if (hasStatic && options.StaticFilesBeforeAuth)
        {
            server.UseStaticFiles(options.StaticFilePrefix!, options.StaticFileRoot!, options.StaticFileMaxAgeSeconds);
        }

        if (hasAuth)
        {
            server.UseJwtAuth(options.JwtSecret!, options.BlacklistCleanupInterval, options.JwtClockSkew, server.Logger);
        }

        if (hasStatic && !options.StaticFilesBeforeAuth)
        {
            server.UseStaticFiles(options.StaticFilePrefix!, options.StaticFileRoot!, options.StaticFileMaxAgeSeconds, server.Logger);
        }
    }
}
