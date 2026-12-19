using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;
using NanoHttp.Launcher.Protocols.OpcUa;
using NanoHttp.Mcp.Transport;
using NanoHttp.OpcUa;
using NanoHttp.Server;

namespace NanoHttp.Launcher.Hosting;

/// <summary>
/// 主机托管服务：把 MCP 端点挂到 HTTP 服务器、把 OPC UA 桥接注册并启动，
/// 停机时按相反顺序关掉。这样两个非 HTTP 服务都跟着通用主机的生命周期走。
/// </summary>
public sealed class LauncherHost : IHostedService
{
    private readonly NanoWebServer _web;
    private readonly McpHttpTransport _mcp;
    private readonly OpcUaServer _opcUa;
    private readonly OpcUaBridge _bridge;
    private readonly DeviceState _state;
    private readonly ILogger<LauncherHost>? _logger;

    /// <summary>构造。</summary>
    public LauncherHost(
        NanoWebServer web,
        McpHttpTransport mcp,
        OpcUaServer opcUa,
        OpcUaBridge bridge,
        DeviceState state,
        ILogger<LauncherHost>? logger = null)
    {
        _web = web;
        _mcp = mcp;
        _opcUa = opcUa;
        _bridge = bridge;
        _state = state;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // 1) MCP 端点挂到同一个 NanoWebServer（同端口 8095，路径 /mcp）
        _mcp.Map(_web);

        // 2) OPC UA 桥接注册点位（必须在 start 前，地址空间建好后不再接受新点位也可以，这里统一前置）
        _bridge.Register();
        await _opcUa.StartAsync(cancellationToken).ConfigureAwait(false);

        _logger?.LogInformation("Launcher 就绪：HTTP http://127.0.0.1:{Http}（含 /mcp） · OPC UA opc.tcp://127.0.0.1:{OpcUa}",
            _web.Options.Port, _opcUa.BoundPort);
        _logger?.LogInformation("点位数 {Points}，后台任务 {Jobs}", _state.Snapshot().Count, 3);
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _opcUa.DisposeAsync().ConfigureAwait(false);
    }
}
