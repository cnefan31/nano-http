using System.Threading.Channels;

namespace NanoHttp.Mcp;

/// <summary><c>subscriptions/listen</c>（2026-07-28）的订阅过滤器。</summary>
public sealed class McpSubscriptionFilter
{
    /// <summary>是否订阅 <c>notifications/tools/list_changed</c>。</summary>
    public bool ToolsListChanged { get; init; }

    /// <summary>是否订阅 <c>notifications/prompts/list_changed</c>。</summary>
    public bool PromptsListChanged { get; init; }

    /// <summary>是否订阅 <c>notifications/resources/list_changed</c>。</summary>
    public bool ResourcesListChanged { get; init; }

    /// <summary>订阅更新通知的资源 URI。</summary>
    public IReadOnlyList<string> ResourceSubscriptions { get; init; } = [];

    internal bool Accepts(McpNotificationKind kind, string? uri) => kind switch
    {
        McpNotificationKind.ToolsListChanged => ToolsListChanged,
        McpNotificationKind.PromptsListChanged => PromptsListChanged,
        McpNotificationKind.ResourcesListChanged => ResourcesListChanged,
        McpNotificationKind.ResourceUpdated => uri is not null && ResourceSubscriptions.Contains(uri, StringComparer.Ordinal),
        _ => false,
    };
}

/// <summary>
/// 一条活跃的订阅流。首条消息是 acknowledged，其后是过滤后的通知，
/// 直至 <see cref="Dispose"/> / 取消 / 服务端优雅结束。
/// </summary>
public sealed class McpSubscription : IDisposable
{
    private readonly Channel<string> _channel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false });
    private Action? _unregister;
    private int _disposed;

    internal McpSubscription(string subscriptionIdRaw, McpSubscriptionFilter filter)
    {
        SubscriptionIdRaw = subscriptionIdRaw;
        Filter = filter;
    }

    /// <summary>订阅 ID（即 <c>subscriptions/listen</c> 请求的 JSON-RPC id 原文）。</summary>
    public string SubscriptionIdRaw { get; }

    /// <summary>本订阅的过滤器。</summary>
    public McpSubscriptionFilter Filter { get; }

    internal void Attach(Action unregister) => _unregister = unregister;

    internal ValueTask EnqueueAsync(string json) => _channel.Writer.WriteAsync(json);

    /// <summary>第一条消息：<c>notifications/subscriptions/acknowledged</c>。</summary>
    public string BuildAcknowledged() => McpNotifications.Acknowledged(
        SubscriptionIdRaw,
        Filter.ToolsListChanged,
        Filter.PromptsListChanged,
        Filter.ResourcesListChanged,
        Filter.ResourceSubscriptions);

    /// <summary>服务端优雅结束时的结果帧。</summary>
    public string BuildGracefulEnd() => McpNotifications.GracefulEnd(SubscriptionIdRaw, SubscriptionIdRaw);

    /// <summary>异步枚举订阅消息（不含 ack；ack 由 <see cref="BuildAcknowledged"/> 显式写出）。</summary>
    public async IAsyncEnumerable<string> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out string? message))
            {
                yield return message;
            }
        }
    }

    /// <summary>服务端主动优雅结束：发结束帧后关闭。</summary>
    public ValueTask EndAsync()
    {
        ValueTask result = _channel.Writer.WriteAsync(BuildGracefulEnd());
        _channel.Writer.TryComplete();
        return result;
    }

    /// <summary>结束订阅：注销并关闭通道。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _unregister?.Invoke();
        _channel.Writer.TryComplete();
    }
}
