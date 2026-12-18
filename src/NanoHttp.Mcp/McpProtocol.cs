namespace NanoHttp.Mcp;

/// <summary>
/// MCP 协议版本常量与元数据键名。
/// <para>
/// 本库同时支持两代协议：
/// <b>握手时代</b>（<c>initialize</c> / <c>notifications/initialized</c>，2025-11-25 及更早）
/// 与 <b>无状态信封时代</b>（每个请求自带 <c>_meta</c>，2026-07-28 起）。
/// </para>
/// </summary>
public static class McpProtocol
{
    /// <summary>2024-11-05（初版）。</summary>
    public const string V2024_11_05 = "2024-11-05";

    /// <summary>2025-03-26。</summary>
    public const string V2025_03_26 = "2025-03-26";

    /// <summary>2025-06-18。</summary>
    public const string V2025_06_18 = "2025-06-18";

    /// <summary>2025-11-25（握手时代最后一个版本）。</summary>
    public const string V2025_11_25 = "2025-11-25";

    /// <summary>2026-07-28（无状态信封时代首个版本）。</summary>
    public const string V2026_07_28 = "2026-07-28";

    /// <summary>最新握手时代版本。</summary>
    public const string LatestHandshake = V2025_11_25;

    /// <summary>最新无状态信封版本。</summary>
    public const string LatestModern = V2026_07_28;

    /// <summary>握手时代版本（从旧到新）。</summary>
    public static readonly IReadOnlyList<string> HandshakeVersions =
        [V2024_11_05, V2025_03_26, V2025_06_18, V2025_11_25];

    /// <summary>无状态信封版本（从旧到新）。</summary>
    public static readonly IReadOnlyList<string> ModernVersions = [V2026_07_28];

    /// <summary>全部支持的版本（从旧到新）。</summary>
    public static readonly IReadOnlyList<string> SupportedVersions =
        [V2024_11_05, V2025_03_26, V2025_06_18, V2025_11_25, V2026_07_28];

    /// <summary>是否是无状态信封（2026-07-28 及以后）版本。</summary>
    public static bool IsModern(string? version) =>
        version is not null && ModernVersions.Contains(version, StringComparer.Ordinal);

    /// <summary>是否是握手时代版本。</summary>
    public static bool IsHandshake(string? version) =>
        version is not null && HandshakeVersions.Contains(version, StringComparer.Ordinal);

    /// <summary>是否是本库支持的版本。</summary>
    public static bool IsSupported(string? version) =>
        version is not null && SupportedVersions.Contains(version, StringComparer.Ordinal);

    /// <summary>无状态信封 <c>_meta</c> 字段：协议版本。</summary>
    public const string MetaProtocolVersion = "io.modelcontextprotocol/protocolVersion";

    /// <summary>无状态信封 <c>_meta</c> 字段：客户端能力。</summary>
    public const string MetaClientCapabilities = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>无状态信封 <c>_meta</c> 字段：客户端信息。</summary>
    public const string MetaClientInfo = "io.modelcontextprotocol/clientInfo";

    /// <summary>无状态信封 <c>_meta</c> 字段：服务端信息（结果内）。</summary>
    public const string MetaServerInfo = "io.modelcontextprotocol/serverInfo";

    /// <summary>无状态信封 <c>_meta</c> 字段：订阅 ID。</summary>
    public const string MetaSubscriptionId = "io.modelcontextprotocol/subscriptionId";

    /// <summary>无状态信封 <c>_meta</c> 字段：日志级别。</summary>
    public const string MetaLogLevel = "io.modelcontextprotocol/logLevel";

    /// <summary>HTTP 头：协商后的协议版本。</summary>
    public const string HeaderProtocolVersion = "MCP-Protocol-Version";

    /// <summary>HTTP 头：JSON-RPC 方法名镜像。</summary>
    public const string HeaderMethod = "Mcp-Method";

    /// <summary>HTTP 头：<c>tools/call</c> / <c>prompts/get</c> 的 name 或 <c>resources/read</c> 的 uri 镜像。</summary>
    public const string HeaderName = "Mcp-Name";

    /// <summary>HTTP 头：会话 ID。</summary>
    public const string HeaderSessionId = "Mcp-Session-Id";

    /// <summary>工具结果中带 <c>Mcp-Param-*</c> 注释的前缀。</summary>
    public const string HeaderParamPrefix = "Mcp-Param-";

    /// <summary>结果类型：一般完成结果（2026-07-28 起所有结果必带）。</summary>
    public const string ResultTypeComplete = "complete";

    /// <summary>结果类型：需要客户端补充输入（多轮请求 MRTR）。</summary>
    public const string ResultTypeInputRequired = "input_required";
}

/// <summary>JSON-RPC 2.0 与 MCP 定义的错误码。</summary>
public static class McpErrorCodes
{
    /// <summary>JSON 解析失败。</summary>
    public const int ParseError = -32700;

    /// <summary>JSON-RPC 请求非法。</summary>
    public const int InvalidRequest = -32600;

    /// <summary>方法不存在。</summary>
    public const int MethodNotFound = -32601;

    /// <summary>参数非法（含资源/提示不存在）。</summary>
    public const int InvalidParams = -32602;

    /// <summary>服务端内部错误。</summary>
    public const int InternalError = -32603;

    /// <summary>HTTP 头与请求体不一致（2026-07-28）。</summary>
    public const int HeaderMismatch = -32020;

    /// <summary>缺少必需的客户端能力（2026-07-28）。</summary>
    public const int MissingRequiredClientCapability = -32021;

    /// <summary>协议版本不受支持（2026-07-28）。</summary>
    public const int UnsupportedProtocolVersion = -32022;

    /// <summary>资源不存在（2025-11-25 及更早；2026-07-28 起改用 <see cref="InvalidParams"/>）。</summary>
    public const int ResourceNotFound = -32002;
}
