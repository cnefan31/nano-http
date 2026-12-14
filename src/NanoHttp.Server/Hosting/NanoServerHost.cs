using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NanoHttp.Server.Hosting;

/// <summary>
/// 把 <see cref="NanoWebServer"/> 包装为 .NET 通用主机的 <see cref="IHostedService"/>。
/// </summary>
public sealed class NanoServerHost : IHostedService, IAsyncDisposable
{
    private readonly NanoWebServer _server;
    private readonly ILogger<NanoServerHost>? _logger;
    private readonly Action<NanoWebServer>? _configure;

    /// <summary>用现成实例构造。</summary>
    public NanoServerHost(NanoWebServer server, Action<NanoWebServer>? configure = null, ILogger<NanoServerHost>? logger = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _configure = configure;
        _logger = logger;
    }

    /// <summary>底层服务器实例，便于注册路由。</summary>
    public NanoWebServer Server => _server;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _configure?.Invoke(_server);

        await _server.StartAsync().ConfigureAwait(false);

        _logger?.LogInformation("NanoHttp.Server 已启动：{Prefix}", _server.Prefix);
        foreach (string addr in NanoWebServer.GetLocalAddresses())
        {
            _logger?.LogInformation("局域网地址：{Address}", addr);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger?.LogInformation("NanoHttp.Server 正在停止…");
        await _server.StopAsync().ConfigureAwait(false);
        _logger?.LogInformation("NanoHttp.Server 已停止。");
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync().ConfigureAwait(false);
    }
}
