namespace NanoHttp.OpcUa;

/// <summary>OPC UA 节点类（Part 6 §5.2.2.14）。</summary>
public enum OpcUaNodeClass
{
    /// <summary>Object。</summary>
    Object = 1,

    /// <summary>Variable。</summary>
    Variable = 2,
}

/// <summary>OPC UA 服务端配置。</summary>
public sealed class OpcUaServerOptions
{
    /// <summary>服务端应用名（<c>serverInfo</c> / ApplicationDescription.ApplicationName）。</summary>
    public string ApplicationName { get; set; } = "NanoHttp.OpcUa Server";

    /// <summary>应用 URI（ApplicationDescription.ApplicationUri）。</summary>
    public string ApplicationUri { get; set; } = "urn:nanohttp:opcua:server";

    /// <summary>产品 URI。</summary>
    public string ProductUri { get; set; } = "https://github.com/cnefan31/nano-http";

    /// <summary>监听地址（IP）。</summary>
    public System.Net.IPAddress ListenAddress { get; set; } = System.Net.IPAddress.Loopback;

    /// <summary>监听端口（1850 起为 OPC UA 常用；0 表示由系统分配）。</summary>
    public int Port { get; set; } = 4840;

    /// <summary>对外公布的端点 URL 主机名；null 表示用 <see cref="ListenAddress"/>。</summary>
    public string? AdvertisedHost { get; set; }

    /// <summary>对外公布的端点 URL 端口；null 表示用实际监听端口。</summary>
    public int? AdvertisedPort { get; set; }

    /// <summary>安全策略 URI（本库仅支持 None）。</summary>
    public string SecurityPolicyUri { get; set; } = "http://opcfoundation.org/UA/SecurityPolicy#None";

    /// <summary>是否允许匿名会话（默认允许）。</summary>
    public bool AllowAnonymous { get; set; } = true;

    /// <summary>用户名认证（null 表示不启用；启用后匿名仍按 <see cref="AllowAnonymous"/>）。</summary>
    public string? UserName { get; set; }

    /// <summary>密码（配合 <see cref="UserName"/>）。</summary>
    public string? Password { get; set; }

    /// <summary>会话超时（毫秒）。</summary>
    public uint SessionTimeoutMilliseconds { get; set; } = 3_600_000;

    /// <summary>安全通道令牌生命周期（毫秒）。超过后旧令牌失效（客户端应 Renew）。</summary>
    public uint SecureChannelLifetimeMilliseconds { get; set; } = 3_600_000;

    /// <summary>
    /// 通道续期后旧 TokenId（<c>PreviousTokenId</c>）的额外可用窗口（毫秒，默认 300 000）。
    /// 规范允许续期过渡期里旧令牌仍被接受，但不能永久接受——否则重放窗口无界。
    /// </summary>
    public uint PreviousTokenWindowMilliseconds { get; set; } = 300_000;

    /// <summary>单条消息最大字节数（超过则断开）。</summary>
    public int MaxMessageSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>最大并发连接数。</summary>
    public int MaxConcurrentConnections { get; set; } = 256;

    /// <summary>单个 Read/Write/Browse 请求里允许的最大操作数。</summary>
    public int MaxOperationsPerRequest { get; set; } = 1000;

    /// <summary>单个会话允许的订阅数上限。</summary>
    public int MaxSubscriptionsPerSession { get; set; } = 64;

    /// <summary>单个订阅允许的受监视项上限。</summary>
    public int MaxMonitoredItemsPerSubscription { get; set; } = 1000;

    /// <summary>单块最大载荷（ACK 里通告的对端接收缓冲上限）。</summary>
    public int MaxChunkSize { get; set; } = 65536;

    /// <summary>
    /// 单个会话允许挂起的 Publish 请求上限（默认 64）。超过后回 <c>BadTooManyPublishRequests</c>，
    /// 避免客户端不断发 Publish 而从不消费、把服务端内存撑爆。
    /// </summary>
    public int MaxPendingPublishRequests { get; set; } = 64;

    /// <summary>
    /// 单条连接允许的 Browse 续传点上限（默认 64）。超过后回 <c>BadNoContinuationPoints</c>。
    /// 续传点在连接关闭时整体回收（<see cref="UaConnection.ContinuationPoints"/> 随连接丢弃）。
    /// </summary>
    public int MaxContinuationPointsPerConnection { get; set; } = 64;

    /// <summary>是否记录调试日志。</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    /// <summary>
    /// 复用 NanoHttp 的传输层选项：<c>NoDelay</c>、<c>Backlog</c>、
    /// <c>CreateBoundListenSocket</c>（自定义监听 socket，如 SO_REUSEPORT）与 <c>Logger</c>。
    /// 监听 socket 的创建走与 <see cref="NanoHttp.NanoHttpServer"/> 同一套钩子语义。
    /// </summary>
    public NanoHttp.NanoHttpOptions Transport { get; } = new();
}
