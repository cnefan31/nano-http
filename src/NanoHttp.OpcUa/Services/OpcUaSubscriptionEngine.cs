using System.Buffers;
using NanoHttp.OpcUa.Encoding;

namespace NanoHttp.OpcUa.Services;

/// <summary>
/// 订阅引擎：周期采样受监视项、攒变化、应答挂起的 Publish 请求（含保活）。
/// 服务端级单例，由 <see cref="OpcUaServer"/> 在 StartAsync 时启动。
/// </summary>
internal sealed class OpcUaSubscriptionEngine
{
    private readonly OpcUaServer _server;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _nextSubscriptionId = 100;
    private int _nextMonitoredItemId = 1000;

    public OpcUaSubscriptionEngine(OpcUaServer server) => _server = server;

    /// <summary>启动后台采样/发布泵。</summary>
    public void Start()
    {
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>停止泵。</summary>
    public async Task StopAsync()
    {
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _loop = null;
        }
    }

    /// <summary>分配 SubscriptionId。</summary>
    public uint NextSubscriptionId() => (uint)Interlocked.Increment(ref _nextSubscriptionId);

    /// <summary>分配 MonitoredItemId。</summary>
    public uint NextMonitoredItemId() => (uint)Interlocked.Increment(ref _nextMonitoredItemId);

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                Tick();   // 采样 + 派发（异步写出，禁止 sync-over-async）
            }
            catch (Exception)
            {
                // 采样/发布永不因单次异常终止
            }
        }
    }

    /// <summary>一次采样 + 派发挂起的 Publish 请求。</summary>
    private void Tick()
    {
        DateTime now = DateTime.UtcNow;

        SweepExpiredSessions(now);

        foreach (OpcUaServer.SessionState session in _server.GetSessions())
        {
            List<OpcUaSubscription> subs = session.Subscriptions;
            if (subs.Count == 0) continue;

            foreach (OpcUaSubscription sub in subs)
            {
                if (sub.Deleted) continue;
                Sample(sub, now);
            }

            TryRespondToPendingPublishes(session, now);
        }
    }

    /// <summary>回收超时会话（会话活动时间超过 SessionTimeoutMilliseconds 即废弃）。</summary>
    private void SweepExpiredSessions(DateTime now)
    {
        double timeoutMs = _server.Options.SessionTimeoutMilliseconds;
        if (timeoutMs <= 0) return;

        foreach (OpcUaServer.SessionState session in _server.GetSessions())
        {
            if ((now - session.UpdatedAt).TotalMilliseconds <= timeoutMs) continue;

            foreach (OpcUaSubscription sub in session.Subscriptions) sub.Deleted = true;
            session.Subscriptions.Clear();
            session.PendingPublishes.Clear();
            _server.RemoveSession(session.AuthenticationToken);
        }
    }

    /// <summary>采样订阅下的受监视项，把变化放进 Pending。</summary>
    private void Sample(OpcUaSubscription sub, DateTime now)
    {
        if (!sub.PublishingEnabled) return;

        double interval = sub.PublishingIntervalMs > 0 ? sub.PublishingIntervalMs : 100;
        if ((now - sub.LastSampleAt).TotalMilliseconds < Math.Max(10, interval)) return;
        sub.LastSampleAt = now;

        OpcUaPendingNotification? pending = null;

        foreach (OpcUaMonitoredItem item in sub.Items)
        {
            if (item.MonitoringMode != 2) continue;   // 仅 Reporting

            OpcUaNode? node = _server.AddressSpace.TryGetNode(item.NodeId);
            if (node is null || node.NodeClass != OpcUaNodeClass.Variable || node.Value is null) continue;

            double itemInterval = item.SamplingIntervalMs > 0 ? item.SamplingIntervalMs : interval;
            if (itemInterval > interval
                && (now - item.LastSampledAt).TotalMilliseconds < itemInterval)
            {
                continue;
            }
            item.LastSampledAt = now;

            // 变化判定：首次必发；之后值变 或 源时间戳前进才发。
            bool changed = item.LastValue is null
                || item.LastTimestamp != node.Timestamp
                || !VariantEquals(item.LastValue.Value, node.Value);
            if (!changed) continue;

            var value = new OpcUaDataValue
            {
                Value = node.Value,
                StatusCode = OpcUaStatusCodes.Good,
                SourceTimestamp = node.Timestamp,
                ServerTimestamp = now,
            };

            item.LastValue = value;
            item.LastTimestamp = node.Timestamp;

            pending ??= new OpcUaPendingNotification();
            pending.Changes.Add((item.ClientHandle, value));
        }

        if (pending is not null)
        {
            // 有界：客户端不再发 Publish（或 Publish 挂起队列满）时，Pendings 不能无限长。
            // 丢最旧的一条——订阅语义允许漏通知，下一次变化会再带上来。
            if (sub.Pending.Count >= MaxPendingNotificationsPerSubscription)
            {
                sub.Pending.RemoveAt(0);
            }
            sub.Pending.Add(pending);
        }
    }

    /// <summary>单订阅待发变化上限（对应 Publish 的挂起数上限，量级一致）。</summary>
    private const int MaxPendingNotificationsPerSubscription = 256;

    private static bool VariantEquals(OpcUaVariant? a, OpcUaVariant? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Type != b.Type || a.IsArray != b.IsArray) return false;

        if (!a.IsArray)
        {
            if (a.Type == OpcUaBuiltInType.ByteString)
            {
                return (a.Scalar as byte[] ?? []).AsSpan().SequenceEqual(b.Scalar as byte[] ?? []);
            }
            return Equals(a.Scalar, b.Scalar);
        }

        Array? x = a.Array;
        Array? y = b.Array;
        if (x is null || y is null) return x is null && y is null;
        if (x.Length != y.Length) return false;
        for (int i = 0; i < x.Length; i++)
        {
            if (!Equals(x.GetValue(i), y.GetValue(i))) return false;
        }
        return true;
    }

    /// <summary>若有可发内容（变化或保活到期），取出一个挂起的 Publish 请求并应答。</summary>
    private void TryRespondToPendingPublishes(OpcUaServer.SessionState session, DateTime now)
    {
        if (session.PendingPublishes.Count == 0) return;

        // 找出最该发的订阅：优先有数据的；否则看保活是否到期。
        OpcUaSubscription? chosen = null;
        OpcUaPendingNotification? chosenPending = null;
        bool keepAlive = false;

        foreach (OpcUaSubscription sub in session.Subscriptions)
        {
            if (sub.Deleted) continue;

            if (sub.Pending.Count > 0)
            {
                chosen = sub;
                chosenPending = sub.Pending[0];
                keepAlive = false;
                break;
            }

            double interval = sub.PublishingIntervalMs > 0 ? sub.PublishingIntervalMs : 100;
            uint keepAliveCount = sub.MaxKeepAliveCount > 0 ? sub.MaxKeepAliveCount : 1;
            if ((now - sub.LastPublishAt).TotalMilliseconds >= interval * keepAliveCount)
            {
                chosen = sub;
                keepAlive = true;
                break;
            }
        }

        if (chosen is null) return;

        if (chosenPending is not null)
        {
            chosen.Pending.Remove(chosenPending);
        }

        OpcUaPendingPublish publish = session.PendingPublishes[0];
        session.PendingPublishes.RemoveAt(0);

        byte[] response = BuildPublishResponse(chosen, chosenPending, keepAlive, publish, now);
        UaConnection? connection = session.Connection;
        if (connection is null) return;

        // 不在采样线程上阻塞等待 I/O：交给连接自己的写序列（内部有写锁 + 顺序保证）。
        connection.EnqueueResponse(publish.TokenId, publish.RequestId, response);
    }

    /// <summary>构造 PublishResponse 字节。</summary>
    private static byte[] BuildPublishResponse(
        OpcUaSubscription sub,
        OpcUaPendingNotification? pending,
        bool keepAlive,
        OpcUaPendingPublish publish,
        DateTime now)
    {
        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 829));   // PublishResponse
        UaConnection.WriteResponseHeader(ref writer, publish.RequestHandle, OpcUaStatusCodes.Good);

        writer.WriteUInt32(sub.Id);                        // SubscriptionId

        // 先把本条消息（若有）记入 Recent，再写 AvailableSequenceNumbers —— 客户端应能
        // 立刻用这些序列号 Republish（含刚收到的这条）。
        OpcUaNotificationMessage? sent = null;
        if (!keepAlive && pending is not null)
        {
            sent = new OpcUaNotificationMessage
            {
                SequenceNumber = sub.NextSequenceNumber++,
                PublishTime = now,
                Changes = pending.Changes,
            };
            sub.Recent.Enqueue(sent);
            while (sub.Recent.Count > 16) sub.Recent.Dequeue();
        }
        sub.LastPublishAt = now;

        writer.WriteInt32(sub.Recent.Count);
        foreach (OpcUaNotificationMessage message in sub.Recent)
        {
            writer.WriteUInt32(message.SequenceNumber);
        }

        writer.WriteBoolean(false);                        // MoreNotifications

        // NotificationMessage
        if (sent is null)
        {
            // 保活：NotificationData 空，SequenceNumber 用上次的（或 0）
            uint seq = sub.Recent.Count > 0 ? sub.Recent.Last().SequenceNumber : sub.NextSequenceNumber - 1;
            writer.WriteUInt32(seq);
            writer.WriteDateTime(now);
            writer.WriteInt32(0);                          // NotificationData 空
        }
        else
        {
            writer.WriteUInt32(sent.SequenceNumber);
            writer.WriteDateTime(now);
            writer.WriteInt32(1);                          // NotificationData：1 个 DataChangeNotification

            var body = new ArrayBufferWriter<byte>(128);
            var bodyWriter = new OpcUaBinaryWriter(body);
            bodyWriter.WriteInt32(sent.Changes.Count);
            foreach ((uint clientHandle, OpcUaDataValue value) in sent.Changes)
            {
                bodyWriter.WriteUInt32(clientHandle);
                bodyWriter.WriteDataValue(value);
            }
            bodyWriter.WriteInt32(0);                      // DiagnosticInfos

            writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 811), body.WrittenSpan);
        }

        // Results（每个 ack 一个状态码）
        writer.WriteInt32(publish.Acks.Count);
        foreach ((uint _, uint _) in publish.Acks)
        {
            writer.WriteStatusCode(OpcUaStatusCodes.Good);
        }

        writer.WriteInt32(0);                              // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }
}
