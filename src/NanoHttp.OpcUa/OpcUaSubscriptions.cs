namespace NanoHttp.OpcUa;

/// <summary>订阅里的一个受监视项（MonitoredItem）。</summary>
internal sealed class OpcUaMonitoredItem
{
    /// <summary>MonitoredItemId（服务端分配）。</summary>
    public required uint Id { get; init; }

    /// <summary>客户端句柄（ClientHandle，随通知回传）。</summary>
    public required uint ClientHandle { get; init; }

    /// <summary>被监视的节点。</summary>
    public required OpcUaNodeId NodeId { get; init; }

    /// <summary>被监视的属性（本库只支持 Value=13）。</summary>
    public uint AttributeId { get; init; } = 13;

    /// <summary>采样间隔（毫秒）。</summary>
    public double SamplingIntervalMs { get; set; }

    /// <summary>队列大小（本库不排队，仅接受并回报）。</summary>
    public uint QueueSize { get; set; }

    /// <summary>监控模式：0=Disabled、1=Sampling、2=Reporting。</summary>
    public uint MonitoringMode { get; set; } = 2;

    /// <summary>上次已通知的值。</summary>
    public OpcUaDataValue? LastValue { get; set; }

    /// <summary>上次已通知的源时间戳（时间戳变化也视为变化）。</summary>
    public DateTime LastTimestamp { get; set; }

    /// <summary>上次采样时刻（按 SamplingIntervalMs 节流）。</summary>
    public DateTime LastSampledAt { get; set; }
}

/// <summary>一条待发送的数据变化通知（尚未分配 SequenceNumber）。</summary>
internal sealed class OpcUaPendingNotification
{
    public List<(uint ClientHandle, OpcUaDataValue Value)> Changes { get; } = new();
}

/// <summary>已发出的通知消息（用于 Republish）。</summary>
internal sealed class OpcUaNotificationMessage
{
    public required uint SequenceNumber { get; init; }
    public required DateTime PublishTime { get; init; }
    public required List<(uint ClientHandle, OpcUaDataValue Value)> Changes { get; init; }
}

/// <summary>一个 OPC UA 订阅（CreateSubscription 创建，随会话销毁）。</summary>
internal sealed class OpcUaSubscription
{
    /// <summary>SubscriptionId。</summary>
    public required uint Id { get; init; }

    /// <summary>发布间隔（毫秒）。</summary>
    public double PublishingIntervalMs { get; set; }

    /// <summary>生命周期计数（发布间隔数）。</summary>
    public uint LifetimeCount { get; set; }

    /// <summary>保活计数（连续多少个发布间隔无数据则发空通知）。</summary>
    public uint MaxKeepAliveCount { get; set; }

    /// <summary>每次发布最多通知数（0=不限）。</summary>
    public uint MaxNotificationsPerPublish { get; set; }

    /// <summary>是否启用发布。</summary>
    public bool PublishingEnabled { get; set; } = true;

    /// <summary>优先级。</summary>
    public byte Priority { get; set; }

    /// <summary>受监视项。</summary>
    public List<OpcUaMonitoredItem> Items { get; } = new();

    /// <summary>待发送的变化。</summary>
    public List<OpcUaPendingNotification> Pending { get; } = new();

    /// <summary>最近发出的通知（供 Republish，最多留 16 条）。</summary>
    public Queue<OpcUaNotificationMessage> Recent { get; } = new();

    /// <summary>下一个 SequenceNumber。</summary>
    public uint NextSequenceNumber { get; set; } = 1;

    /// <summary>上次发布（或响应 Publish）的时刻（UTC）。</summary>
    public DateTime LastPublishAt { get; set; } = DateTime.UtcNow;

    /// <summary>上次采样时刻（UTC）。</summary>
    public DateTime LastSampleAt { get; set; }

    /// <summary>是否已被删除。</summary>
    public bool Deleted { get; set; }

    /// <summary>自上次发布以来经过的发布间隔数。</summary>
    public uint IntervalsSincePublish { get; set; }
}

/// <summary>一个挂起的 Publish 请求（等待通知或保活到期才响应）。</summary>
internal sealed class OpcUaPendingPublish
{
    /// <summary>请求的 RequestId（响应用）。</summary>
    public required uint RequestId { get; init; }

    /// <summary>请求的 RequestHandle（写 ResponseHeader 用）。</summary>
    public required uint RequestHandle { get; init; }

    /// <summary>请求时的 TokenId（响应用）。</summary>
    public required uint TokenId { get; init; }

    /// <summary>客户端确认的序列号。</summary>
    public required List<(uint SubscriptionId, uint SequenceNumber)> Acks { get; init; }

    /// <summary>入队时刻（UTC）。</summary>
    public DateTime EnqueuedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>一条浏览引用（Browse/BrowseNext 用）。</summary>
internal readonly record struct OpcUaReference(
    OpcUaNodeId RefTypeId, bool IsForward, OpcUaNodeId TargetId, OpcUaQualifiedName BrowseName,
    string DisplayName, uint NodeClass, OpcUaNodeId TypeDefinition);

/// <summary>一个 Browse 续传点（剩余引用 + 已返回位置）。</summary>
internal sealed class OpcUaContinuationPoint
{
    public required List<OpcUaReference> Remaining { get; init; }
    public required int Index { get; set; }
}
