using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using NanoHttp.OpcUa.Encoding;
using NanoHttp.OpcUa.Services;
using NanoHttp.OpcUa.Transport;

namespace NanoHttp.OpcUa;

/// <summary>
/// OPC UA 服务端（基于 UA-TCP 二进制协议，SecurityPolicy None / MessageSecurityMode None）。
/// <para>
/// 支持：GetEndpoints、FindServers、OpenSecureChannel、CreateSession、ActivateSession、
/// CloseSession、Read、Write、Browse、TranslateBrowsePathsToNodeIds、GetNamespaceArray 等
/// 客户端常用服务。点位通过 <see cref="AddressSpace"/> 注册与更新。
/// </para>
/// </summary>
public sealed class OpcUaServer : IAsyncDisposable
{
    private readonly OpcUaServerOptions _options;
    private readonly Dictionary<uint, ChannelState> _channels = new();
    private readonly Dictionary<OpcUaNodeId, SessionState> _sessions = new();
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _stopCts = new();
    private Socket? _listener;
    private Task? _acceptLoop;
    private uint _nextChannelId = 1;
    private uint _nextSessionId = 1;
    private uint _nextTokenId = 1;
    private long _connectionCount;
    private DateTime _startTime = DateTime.UtcNow;
    private OpcUaSubscriptionEngine? _subscriptionEngine;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, UaConnection> _activeConnections = new();

    /// <summary>用选项构造。</summary>
    public OpcUaServer(OpcUaServerOptions? options = null)
    {
        _options = options ?? new OpcUaServerOptions();
        AddressSpace = new OpcUaAddressSpace(_options.ApplicationUri);
    }

    /// <summary>地址空间（注册点位 / 更新数据）。</summary>
    public OpcUaAddressSpace AddressSpace { get; }

    /// <summary>服务端选项。</summary>
    public OpcUaServerOptions Options => _options;

    /// <summary>实际监听端点的端口（启动后可读）。</summary>
    public int BoundPort { get; private set; }

    /// <summary>日志器（未设置时不记录任何日志）。</summary>
    private ILogger? Logger => _options.Logger;

    /// <summary>当前活跃连接数。</summary>
    public long ConnectionCount => Interlocked.Read(ref _connectionCount);

    /// <summary>当前活跃会话数。</summary>
    public int SessionCount
    {
        get { lock (_stateLock) return _sessions.Count; }
    }

    /// <summary>启动监听（绑定地址与端口）。</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener is not null) throw new InvalidOperationException("服务已在运行。");

        var endPoint = new IPEndPoint(_options.ListenAddress, _options.Port);
        // 监听 socket 走 NanoHttp 的可替换工厂（与 Kestrel 的 CreateBoundListenSocket 同语义）：
        // 返回 null 时回退默认实现。
        Socket? custom = _options.Transport.CreateBoundListenSocket?.Invoke(endPoint);
        Socket socket = custom ?? CreateDefaultListenSocket(endPoint);
        socket.Listen(_options.Transport.Backlog);

        _listener = socket;
        BoundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _startTime = DateTime.UtcNow;
        if (Logger is { } logger)
        {
            OpcUaLogging.ServerStarted(logger, $"opc.tcp://{endPoint.Address}:{BoundPort}");
            if (_options.UserName is not null)
            {
                OpcUaLogging.UserNameOverPlaintext(logger);
            }
        }

        _subscriptionEngine = new OpcUaSubscriptionEngine(this);
        _subscriptionEngine.Start();
        _acceptLoop = AcceptLoopAsync(socket, _stopCts.Token);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>默认监听 socket：设 NoDelay（IPv6 通配时开双栈）并 Bind，与 NanoHttp 的实现一致。</summary>
    private Socket CreateDefaultListenSocket(IPEndPoint endPoint)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (_options.Transport.NoDelay) socket.NoDelay = true;
        if (endPoint.AddressFamily == AddressFamily.InterNetworkV6 && endPoint.Address.Equals(IPAddress.IPv6Any))
        {
            socket.DualMode = true;
        }
        socket.Bind(endPoint);
        return socket;
    }

    /// <summary>停止监听并关闭所有连接。</summary>
    public async Task StopAsync()
    {
        if (_listener is null) return;
        _stopCts.Cancel();
        try { _listener.Close(); } catch (SocketException) { } catch (ObjectDisposedException) { }
        _listener = null;

        if (_subscriptionEngine is not null)
        {
            await _subscriptionEngine.StopAsync().ConfigureAwait(false);
            _subscriptionEngine = null;
        }

        // 关闭所有活跃连接，避免停机后连接悬挂。
        foreach (UaConnection connection in _activeConnections.Values)
        {
            connection.Abort();
            _activeConnections.TryRemove(connection.ConnectionId, out _);
        }

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _acceptLoop = null;
        }

        if (Logger is { } logger) OpcUaLogging.ServerStopped(logger);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopCts.Dispose();
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested) break;
                if (Logger is { } acceptLogger) OpcUaLogging.AcceptFailed(acceptLogger, ex.Message);
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (ConnectionCount >= _options.MaxConcurrentConnections)
            {
                if (Logger is { } rejectLogger) OpcUaLogging.ConnectionRejected(rejectLogger, "超过最大并发连接数");
                try { accepted.Close(); } catch (ObjectDisposedException) { }
                continue;
            }

            if (_options.Transport.NoDelay)
            {
                try { accepted.NoDelay = true; } catch (SocketException) { }
            }
            _ = Task.Run(() => RunConnectionAsync(accepted, ct), CancellationToken.None);
        }
    }

    private async Task RunConnectionAsync(Socket socket, CancellationToken ct)
    {
        Interlocked.Increment(ref _connectionCount);
        using var stream = new NetworkStream(socket, ownsSocket: true);
        var connection = new UaConnection(this, stream, ct);
        _activeConnections[connection.ConnectionId] = connection;
        try
        {
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (Logger is { } errorLogger) OpcUaLogging.ConnectionError(errorLogger, ex);
        }
        finally
        {
            _activeConnections.TryRemove(connection.ConnectionId, out _);
            Interlocked.Decrement(ref _connectionCount);
            connection.Cleanup();
        }
    }

    /// <summary>当前所有会话的快照（订阅引擎遍历用）。</summary>
    internal IReadOnlyList<SessionState> GetSessions()
    {
        lock (_stateLock) return _sessions.Values.ToList();
    }

    /// <summary>订阅引擎。</summary>
    internal OpcUaSubscriptionEngine? SubscriptionEngine => _subscriptionEngine;

    // ============ 通道 / 会话状态 ============

    internal sealed class ChannelState
    {
        public uint ChannelId { get; init; }
        public uint TokenId { get; set; }

        /// <summary>上一个 TokenId（Renew 后仍在 <see cref="PreviousTokenValidUntil"/> 之前接受）。</summary>
        public uint PreviousTokenId { get; set; }

        /// <summary>旧 TokenId 的失效时刻（UTC）；未 Renew 时为 <see cref="DateTime.MinValue"/>。</summary>
        public DateTime PreviousTokenValidUntil { get; set; }
        public DateTime CreatedAt { get; set; }
        public uint RevisedLifetimeMs { get; set; }
        public string EndpointUrl { get; set; } = string.Empty;
    }

    internal sealed class SessionState
    {
        public required OpcUaNodeId SessionId { get; init; }
        public required OpcUaNodeId AuthenticationToken { get; init; }
        public string? UserName { get; set; }
        public bool Activated { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>本会话的订阅（随会话销毁）。</summary>
        public List<OpcUaSubscription> Subscriptions { get; } = new();

        /// <summary>挂起等待响应的 Publish 请求（FIFO）。</summary>
        public List<OpcUaPendingPublish> PendingPublishes { get; } = new();

        /// <summary>本会话绑定的连接（延迟响应 Publish 时写出）。</summary>
        public UaConnection? Connection { get; set; }
    }

    internal ChannelState CreateChannel(string endpointUrl)
    {
        lock (_stateLock)
        {
            uint channelId = _nextChannelId++;
            uint tokenId = _nextTokenId++;
            uint lifetime = _options.SecureChannelLifetimeMilliseconds;
            var channel = new ChannelState
            {
                ChannelId = channelId,
                TokenId = tokenId,
                CreatedAt = DateTime.UtcNow,
                RevisedLifetimeMs = lifetime,
                EndpointUrl = endpointUrl,
            };
            _channels[channelId] = channel;
            return channel;
        }
    }

    internal ChannelState? RenewChannel(uint channelId)
    {
        lock (_stateLock)
        {
            if (!_channels.TryGetValue(channelId, out ChannelState? channel)) return null;
            channel.PreviousTokenId = channel.TokenId;
            channel.PreviousTokenValidUntil = DateTime.UtcNow.AddMilliseconds(
                Math.Min(_options.PreviousTokenWindowMilliseconds, _options.SecureChannelLifetimeMilliseconds));
            channel.TokenId = _nextTokenId++;
            channel.CreatedAt = DateTime.UtcNow;
            channel.RevisedLifetimeMs = _options.SecureChannelLifetimeMilliseconds;
            return channel;
        }
    }

    internal ChannelState? GetChannel(uint channelId)
    {
        lock (_stateLock) return _channels.TryGetValue(channelId, out ChannelState? channel) ? channel : null;
    }

    internal void RemoveChannel(uint channelId)
    {
        lock (_stateLock) _channels.Remove(channelId);
    }

    /// <summary>创建会话；会话表已满（<see cref="OpcUaServerOptions.MaxSessions"/>）时返回 null。</summary>
    internal SessionState? CreateSession(string? userName)
    {
        lock (_stateLock)
        {
            if (_options.MaxSessions > 0 && _sessions.Count >= _options.MaxSessions) return null;

            uint id = _nextSessionId++;
            var session = new SessionState
            {
                SessionId = OpcUaNodeId.Numeric(0, 1000 + id),
                AuthenticationToken = OpcUaNodeId.Numeric(AppNameSpaceIndexPlaceholder, 2000 + id),
                UserName = userName,
            };
            _sessions[session.AuthenticationToken] = session;
            return session;
        }
    }

    private const ushort AppNameSpaceIndexPlaceholder = OpcUaAddressSpace.AppNamespaceIndex;

    internal SessionState? GetSession(OpcUaNodeId authenticationToken)
    {
        lock (_stateLock)
        {
            if (!_sessions.TryGetValue(authenticationToken, out SessionState? session)) return null;
            session.UpdatedAt = DateTime.UtcNow;
            return session;
        }
    }

    internal void RemoveSession(OpcUaNodeId authenticationToken)
    {
        lock (_stateLock) _sessions.Remove(authenticationToken);
    }

    internal bool ValidateUser(string? userName, string? password)
    {
        if (string.IsNullOrEmpty(userName))
        {
            return _options.AllowAnonymous;
        }
        if (_options.UserName is null) return false;
        return string.Equals(userName, _options.UserName, StringComparison.Ordinal)
            && string.Equals(password ?? string.Empty, _options.Password ?? string.Empty, StringComparison.Ordinal);
    }

    internal DateTime StartTime => _startTime;

    // ============ 点位数据读写 ============

    /// <summary>
    /// 更新一个点位（按 <paramref name="nodeId"/> 或 BrowseName 定位）。
    /// 返回 false 表示节点不存在或不是变量。
    /// </summary>
    public bool UpdateValue(OpcUaNodeId nodeId, object? value, DateTime? timestamp = null)
    {
        OpcUaNode? node = AddressSpace.TryGetNode(nodeId);
        if (node is null || node.NodeClass != OpcUaNodeClass.Variable) return false;
        OpcUaVariant variant = OpcUaVariant.Box(node.DataType, value);
        return UpdateValue(nodeId, variant, timestamp);
    }

    /// <summary>更新一个点位（直接给 Variant）。</summary>
    public bool UpdateValue(OpcUaNodeId nodeId, OpcUaVariant value, DateTime? timestamp = null)
    {
        OpcUaNode? node = AddressSpace.TryGetNode(nodeId);
        if (node is null || node.NodeClass != OpcUaNodeClass.Variable) return false;
        AddressSpace.SetValueInternal(node, value, timestamp ?? DateTime.UtcNow);
        return true;
    }

    /// <summary>
    /// 外部 OPC UA 客户端通过 <c>Write</c> 服务成功写入某个点位时触发。
    /// 参数是点位 NodeId 与新值。<b>在连接线程上同步调用</b>，处理器要快（不要阻塞 I/O）。
    /// <para>
    /// 用途：把外部写入桥回应用自己的状态层（点位值/数据库/其他协议的视图）。
    /// 服务端自己调 <c>UpdateValue(...)</c> 不会触发本事件（避免回环）。
    /// </para>
    /// </summary>
    public event Action<OpcUaNodeId, OpcUaVariant>? ValueWrittenByClient;

    /// <summary>
    /// 触发 <see cref="ValueWrittenByClient"/>。由 <c>Write</c> 服务在写入成功后调用；
    /// 宿主若有自己的写路径（自定义服务、方法调用等），也可在写入后显式调用它以保持桥接一致。
    /// </summary>
    public void RaiseValueWrittenByClient(OpcUaNodeId nodeId, OpcUaVariant value)
        => ValueWrittenByClient?.Invoke(nodeId, value);

    /// <summary>按 NamespaceArray 查找节点（按 BrowseName，在给定父下）。</summary>
    public OpcUaNode? FindByBrowseName(OpcUaNodeId parent, string browseName)
    {
        foreach (OpcUaNode node in AddressSpace.GetChildren(parent))
        {
            if (string.Equals(node.BrowseName.Name, browseName, StringComparison.Ordinal)) return node;
        }
        return null;
    }

    /// <summary>更新 <c>ServerStatus.CurrentTime</c> 属性（每次读时调用）。</summary>
    internal void RefreshCurrentTime()
    {
        OpcUaNode? node = AddressSpace.TryGetNode(OpcUaStandardNodes.ServerStatusCurrentTime);
        if (node is not null)
        {
            AddressSpace.SetValueInternal(node, OpcUaVariant.FromDateTime(DateTime.UtcNow), DateTime.UtcNow);
        }
    }

    /// <summary>起始时间（StartTime 属性）。</summary>
    internal void RefreshStartTime()
    {
        OpcUaNode? node = AddressSpace.TryGetNode(OpcUaStandardNodes.ServerStatusStartTime);
        if (node is not null)
        {
            AddressSpace.SetValueInternal(node, OpcUaVariant.FromDateTime(_startTime), _startTime);
        }
    }

    // ============ 端点描述 ============

    internal string BuildEndpointUrl()
    {
        string host = _options.AdvertisedHost ?? (_options.ListenAddress.Equals(IPAddress.Loopback)
            ? "127.0.0.1"
            : _options.ListenAddress.ToString());
        int port = _options.AdvertisedPort ?? BoundPort;
        return $"opc.tcp://{host}:{port}";
    }
}
