namespace NanoHttp.Mcp.Transport;

/// <summary>Streamable HTTP 传输的配置。</summary>
public sealed class McpHttpOptions
{
    /// <summary>
    /// MCP 端点路径。默认 <c>/mcp</c>。路径必须同时支持 POST（必）与 GET（可选）。
    /// </summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>
    /// 允许的 <c>Origin</c> 值。DNS 重绑定防护：为 null 表示只接受无 Origin 或与本机回环同源的请求；
    /// 设为 <c>["*"]</c> 表示不做检查（不安全，仅内网/测试用）。
    /// </summary>
    public string[]? AllowedOrigins { get; set; }

    /// <summary>是否签发 <c>Mcp-Session-Id</c>（握手时代会话）。默认 false（无状态）。</summary>
    public bool EnableSessions { get; set; }

    /// <summary>签发会话后，后续请求缺少/带未知会话 ID 是否拒绝。默认 false（宽松兼容）。</summary>
    public bool RequireSessionId { get; set; }

    /// <summary>会话空闲过期时间。默认 30 分钟。</summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 会话表上限（默认 1024）。仅在 <see cref="EnableSessions"/> 为 true 时生效。
    /// 到达上限后先清过期，仍满则淘汰最久未用的会话——否则每次 initialize 都新增一条，
    /// 只发 initialize 不复用会话就能把内存堆起来。
    /// </summary>
    public int MaxSessions { get; set; } = 1024;

    /// <summary>单个请求体上限（字节）。默认 4 MB。</summary>
    public int MaxRequestBodyBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// 是否始终以 SSE（<c>text/event-stream</c>）回响应。默认 false：无通知时回
    /// <c>application/json</c>，有请求级通知（progress/log）或订阅流时回 SSE。
    /// </summary>
    public bool AlwaysSse { get; set; }

    /// <summary>服务端是否承载 <c>subscriptions/listen</c> 长连接流。默认 true。</summary>
    public bool EnableSubscriptions { get; set; } = true;

    /// <summary>是否处理 <c>DELETE</c>（客户端显式终止会话）。默认 true。</summary>
    public bool EnableDelete { get; set; } = true;
}
