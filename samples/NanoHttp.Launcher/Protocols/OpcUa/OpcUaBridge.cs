using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NanoHttp.OpcUa;

using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Protocols.OpcUa;

/// <summary>
/// 把 <see cref="DeviceState"/> 的点位映射成 OPC UA 变量节点，双向同步：
/// <list type="bullet">
/// <item>后台任务更新 -> <see cref="OpcUaServer.UpdateValue"/>（外部客户端立刻读到新值）；</item>
/// <item>外部客户端 <c>Write</c> -> <see cref="DeviceState.TrySet"/>（HTTP 与 MCP 也能读到）。</item>
/// </list>
/// OPC UA 节点用 <c>ns=1;s=&lt;点位名&gt;</c> 的字符串 NodeId，挂在 <c>Device</c> 对象下。
/// </summary>
public sealed class OpcUaBridge : BackgroundService
{
    private readonly DeviceState _state;
    private readonly OpcUaServer _server;
    private readonly ILogger<OpcUaBridge>? _logger;
    private readonly Dictionary<string, OpcUaNodeId> _ids = new(StringComparer.Ordinal);

    /// <summary>构造。</summary>
    public OpcUaBridge(DeviceState state, OpcUaServer server, ILogger<OpcUaBridge>? logger = null)
    {
        _state = state;
        _server = server;
        _logger = logger;
    }

    /// <summary>点位名 -> OPC UA NodeId。</summary>
    public IReadOnlyDictionary<string, OpcUaNodeId> NodeIds => _ids;

    /// <summary>把点位注册到 OPC UA 地址空间（在服务器启动前调用）。</summary>
    public void Register()
    {
        OpcUaAddressSpace space = _server.AddressSpace;
        OpcUaNode device = space.AddObject("Device", displayName: "Device",
            description: "NanoHttp.Launcher 设备点位");

        foreach (DeviceState.PointSnapshot point in _state.Snapshot())
        {
            OpcUaNodeId id = OpcUaNodeId.String(OpcUaAddressSpace.AppNamespaceIndex, point.Name);
            // bool 点位用 Boolean，其它用 Double（与 HTTP/MCP 的 JSON 数值一致）
            OpcUaBuiltInType type = point.Unit == "bool" ? OpcUaBuiltInType.Boolean : OpcUaBuiltInType.Double;
            object initial = type == OpcUaBuiltInType.Boolean ? point.Value != 0 : point.Value;

            space.AddVariable(point.Name, type, initial, writable: point.Writable,
                parent: device.NodeId, id: id,
                displayName: point.Name,
                description: FormattableString.Invariant($"{point.Name} ({point.Unit}) 范围 [{point.Min}, {point.Max}]"));
            _ids[point.Name] = id;
        }

        // 外部写入 → 回写共享状态
        _server.ValueWrittenByClient += OnClientWrite;
        _logger?.LogInformation("OPC UA 桥接已注册 {Count} 个点位", _ids.Count);
    }

    private void OnClientWrite(OpcUaNodeId nodeId, OpcUaVariant value)
    {
        if (nodeId.NamespaceIndex != OpcUaAddressSpace.AppNamespaceIndex || !nodeId.IsString) return;
        string? name = nodeId.StringId;
        if (name is null) return;

        double numeric = value.Type switch
        {
            OpcUaBuiltInType.Boolean => value.Scalar is bool b && b ? 1 : 0,
            _ => value.Scalar is double d ? d : value.Scalar is null ? double.NaN : Convert.ToDouble(value.Scalar, System.Globalization.CultureInfo.InvariantCulture),
        };

        if (_state.TrySet(name, numeric, "opcua", out string? error))
        {
            _logger?.LogInformation("OPC UA 写入 {Point} = {Value}", name, numeric);
        }
        else
        {
            _logger?.LogWarning("OPC UA 写入 {Point} 被拒绝：{Error}", name, error);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        var published = new Dictionary<string, (double Value, DateTime At)>(StringComparer.Ordinal);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                foreach (DeviceState.PointSnapshot point in _state.Snapshot())
                {
                    if (!_ids.TryGetValue(point.Name, out OpcUaNodeId id)) continue;

                    // 只推送「变化」的点位，避免把客户端刚写进来的值又冲回去
                    if (published.TryGetValue(point.Name, out (double Value, DateTime At) last)
                        && last.Value == point.Value && last.At == point.UpdatedAt)
                    {
                        continue;
                    }
                    published[point.Name] = (point.Value, point.UpdatedAt);

                    OpcUaNode? node = _server.AddressSpace.TryGetNode(id);
                    if (node is null) continue;
                    object value = node.DataType == OpcUaBuiltInType.Boolean ? point.Value != 0 : point.Value;
                    _server.UpdateValue(id, value, point.UpdatedAt);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _server.ValueWrittenByClient -= OnClientWrite;
        base.Dispose();
    }
}
