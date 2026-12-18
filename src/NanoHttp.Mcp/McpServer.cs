using System.Text.Json;
using System.Threading.Channels;
using NanoHttp.Mcp.Internal;

namespace NanoHttp.Mcp;

/// <summary>握手时代（2025-11-25 及更早）的会话状态：协商版本与日志级别。</summary>
public sealed class McpSessionState
{
    /// <summary>协商出的协议版本。</summary>
    public string? NegotiatedVersion { get; set; }

    /// <summary>客户端通过 <c>logging/setLevel</c> 设定的最低日志级别。</summary>
    public McpLogLevel LogLevel { get; set; } = McpLogLevel.Info;

    /// <summary>该会话已订阅的资源 URI 集合。</summary>
    public HashSet<string> ResourceSubscriptions { get; } = new(StringComparer.Ordinal);

    /// <summary>握手时代在 <c>initialize</c> 中声明的客户端信息。</summary>
    public McpClientInfo? ClientInfo { get; set; }

    /// <summary>握手时代在 <c>initialize</c> 中声明的客户端能力。</summary>
    public McpClientCapabilities? ClientCapabilities { get; set; }
}

/// <summary>一次 MCP 请求的传输层上下文。</summary>
public sealed class McpRequestOptions
{
    /// <summary><c>MCP-Protocol-Version</c> 头的值（HTTP 传输；其它传输为 null）。</summary>
    public string? ProtocolVersionHeader { get; init; }

    /// <summary><c>Mcp-Method</c> 头的值（HTTP 传输）；为 null 表示不校验头。</summary>
    public string? MethodHeader { get; init; }

    /// <summary><c>Mcp-Name</c> 头的值（HTTP 传输）。</summary>
    public string? NameHeader { get; init; }

    /// <summary>是否校验 2026-07-28 要求的三个请求头（HTTP 传输为 true）。</summary>
    public bool ValidateHeaders { get; init; }

    /// <summary>握手时代的会话状态（stdio 用单实例，HTTP 用 sessions 字典）。</summary>
    public McpSessionState? Session { get; init; }

    /// <summary>请求取消令牌。</summary>
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>MCP 处理结果（传输无关）。</summary>
public sealed class McpRawResponse
{
    /// <summary>无响应体（通知或响应类输入，HTTP 回 202）。</summary>
    public bool IsEmpty { get; init; }

    /// <summary>响应 JSON 文本。</summary>
    public string? Body { get; init; }

    /// <summary>建议的 HTTP 状态码（2026-07-28 的错误码映射）。</summary>
    public int HttpStatus { get; init; } = 200;

    /// <summary>在最终响应之前应发出的 JSON-RPC 通知（<c>notifications/progress</c> 等）。</summary>
    public IReadOnlyList<string> Notifications { get; init; } = [];

    /// <summary>
    /// 该请求是否为长连接订阅（<c>subscriptions/listen</c>）。非 null 时传输层接管：
    /// 先写 <see cref="McpSubscription.BuildAcknowledged"/>，再消费 <see cref="McpSubscription.ReadAllAsync"/>。
    /// </summary>
    public McpSubscription? Subscription { get; init; }

    /// <summary>是否是 <c>initialize</c> 请求（HTTP 传输据此分配会话）。</summary>
    public bool IsInitialize { get; init; }
}

/// <summary>
/// MCP 服务端核心：工具/资源/提示词注册与 JSON-RPC 2.0 分发。
/// 与传输解耦——stdio 与 Streamable HTTP 传输都调用 <see cref="HandleAsync"/>。
/// </summary>
public sealed class McpServer
{
    private readonly Dictionary<string, McpTool> _tools = new(StringComparer.Ordinal);
    private readonly List<McpTool> _toolOrder = new();
    private readonly Dictionary<string, (McpResource Resource, McpResourceHandler Handler)> _resources = new(StringComparer.Ordinal);
    private readonly List<McpResource> _resourceOrder = new();
    private readonly List<McpResourceTemplate> _templateOrder = new();
    private readonly Dictionary<string, McpPrompt> _prompts = new(StringComparer.Ordinal);
    private readonly List<McpPrompt> _promptOrder = new();

    private readonly object _subLock = new();
    private readonly List<Func<string, ValueTask>> _subscribers = new();

    /// <summary>构造服务端，必须提供服务端身份。</summary>
    public McpServer(McpServerInfo serverInfo)
    {
        Info = serverInfo ?? throw new ArgumentNullException(nameof(serverInfo));
    }

    /// <summary>服务端身份。</summary>
    public McpServerInfo Info { get; }

    /// <summary>给模型的整体说明（<c>instructions</c>）。</summary>
    public string? Instructions { get; set; }

    /// <summary>单页条目上限（0 表示不分页，一次返回全部）。</summary>
    public int PageSize { get; set; }

    /// <summary>
    /// 2026-07-28 起可缓存结果必须带 <c>ttlMs</c> 与 <c>cacheScope</c>。
    /// 默认为 0（立即过期，等价于不缓存）与 <c>"private"</c>。
    /// </summary>
    public int CacheTtlMs { get; set; }

    /// <summary>缓存作用域：<c>"public"</c> 或 <c>"private"</c>。</summary>
    public string CacheScope { get; set; } = "private";

    /// <summary>是否在 <c>server/discover</c> 与各 list 结果里加缓存提示（现代协议下默认加）。</summary>
    public bool EmitCacheHints { get; set; } = true;

    /// <summary>是否声明 <c>tools.listChanged</c> 能力。</summary>
    public bool ToolsListChanged { get; set; }

    /// <summary>是否声明 <c>resources.listChanged</c> 能力。</summary>
    public bool ResourcesListChanged { get; set; }

    /// <summary>是否声明 <c>resources.subscribe</c> 能力（握手时代）。</summary>
    public bool ResourcesSubscribe { get; set; }

    /// <summary>是否声明 <c>prompts.listChanged</c> 能力。</summary>
    public bool PromptsListChanged { get; set; }

    /// <summary>是否声明 <c>logging</c> 能力（握手时代）。</summary>
    public bool Logging { get; set; } = true;

    // ============ 注册 ============

    /// <summary>注册一个工具。</summary>
    public McpServer AddTool(McpTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentException.ThrowIfNullOrEmpty(tool.Name);
        if (!_tools.TryAdd(tool.Name, tool))
        {
            throw new ArgumentException($"工具名重复：{tool.Name}", nameof(tool));
        }
        _toolOrder.Add(tool);
        return this;
    }

    /// <summary>注册一个静态资源及读取处理器。</summary>
    public McpServer AddResource(McpResource resource, McpResourceHandler handler)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrEmpty(resource.Uri);
        if (!_resources.TryAdd(resource.Uri, (resource, handler)))
        {
            throw new ArgumentException($"资源 URI 重复：{resource.Uri}", nameof(resource));
        }
        _resourceOrder.Add(resource);
        return this;
    }

    /// <summary>注册一个资源模板（参数化 URI）。</summary>
    public McpServer AddResourceTemplate(McpResourceTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrEmpty(template.UriTemplate);
        _templateOrder.Add(template);
        return this;
    }

    /// <summary>注册一个提示词。</summary>
    public McpServer AddPrompt(McpPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrEmpty(prompt.Name);
        if (!_prompts.TryAdd(prompt.Name, prompt))
        {
            throw new ArgumentException($"提示词名重复：{prompt.Name}", nameof(prompt));
        }
        _promptOrder.Add(prompt);
        return this;
    }

    // ============ 服务端主动通知 ============

    /// <summary>
    /// 注册一个原始通知接收器（stdio 传输用）：收到的是不带订阅 ID 的 JSON-RPC 通知文本。
    /// </summary>
    public IDisposable AddNotificationSink(Func<string, ValueTask> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_subLock) _subscribers.Add(sink);
        return new SinkRegistration(this, sink);
    }

    /// <summary>内部的 <c>subscriptions/listen</c> 订阅表。</summary>
    private readonly List<McpSubscription> _subscriptions = new();

    /// <summary>广播一条原始 JSON-RPC 通知给所有 <see cref="AddNotificationSink"/> 接收器。</summary>
    public async ValueTask BroadcastAsync(string notificationJson)
    {
        Func<string, ValueTask>[] snapshot;
        lock (_subLock) snapshot = _subscribers.ToArray();
        foreach (Func<string, ValueTask> sink in snapshot)
        {
            try
            {
                await sink(notificationJson).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // 接收端已断开：下次广播自然收敛。
            }
        }
    }

    /// <summary>广播一种列表变化通知（无 uri 的三种之一）。</summary>
    public async ValueTask NotifyAsync(McpNotificationKind kind, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await DispatchAsync(kind, null).ConfigureAwait(false);
    }

    /// <summary>广播某个资源已更新的通知。</summary>
    public ValueTask NotifyResourceUpdatedAsync(string uri, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(uri);
        return DispatchAsync(McpNotificationKind.ResourceUpdated, uri);
    }

    private async ValueTask DispatchAsync(McpNotificationKind kind, string? uri)
    {
        // 1) 传输层接收器（stdio）
        await BroadcastAsync(McpNotifications.Build(kind, null, uri)).ConfigureAwait(false);

        // 2) subscriptions/listen 订阅流（按过滤器逐个写，带各自的 subscriptionId）
        McpSubscription[] subs;
        lock (_subLock) subs = _subscriptions.ToArray();
        foreach (McpSubscription sub in subs)
        {
            if (!sub.Filter.Accepts(kind, uri)) continue;
            try
            {
                await sub.EnqueueAsync(McpNotifications.Build(kind, sub.SubscriptionIdRaw, uri)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ChannelClosedException)
            {
                // 订阅已关闭。
            }
        }
    }

    /// <summary>注册一条订阅流（由 <c>subscriptions/listen</c> 处理器调用）。</summary>
    public void RegisterSubscription(McpSubscription subscription)
    {
        lock (_subLock) _subscriptions.Add(subscription);
        subscription.Attach(() => { lock (_subLock) _subscriptions.Remove(subscription); });
    }

    private sealed class SinkRegistration : IDisposable
    {
        private readonly McpServer _server;
        private Func<string, ValueTask>? _sink;

        public SinkRegistration(McpServer server, Func<string, ValueTask> sink)
        {
            _server = server;
            _sink = sink;
        }

        public void Dispose()
        {
            Func<string, ValueTask>? sink = Interlocked.Exchange(ref _sink, null);
            if (sink is null) return;
            lock (_server._subLock) _server._subscribers.Remove(sink);
        }
    }

    // ============ 分发 ============

    /// <summary>
    /// 处理一条 JSON-RPC 消息。<paramref name="root"/> 是已解析的 JSON 根。
    /// 传输层负责把 <see cref="McpRawResponse.Body"/> 写回；调用方应自行处理
    /// <see cref="McpRawResponse.Subscription"/>（长连接流）。
    /// </summary>
    public async ValueTask<McpRawResponse> HandleAsync(JsonElement root, McpRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        RpcEnvelope envelope = RpcParser.Parse(root);

        switch (envelope.Kind)
        {
            case RpcKind.Invalid:
                return new McpRawResponse
                {
                    Body = RpcWriter.Error(envelope.IdRaw, envelope.ErrorCode, envelope.ErrorMessage ?? "非法请求"),
                    HttpStatus = 400,
                };

            case RpcKind.Response:
                // MCP 服务端不主动发请求（2026-07-28：客户端不应发响应）。
                // 接受并忽略，避免客户端阻塞。
                return new McpRawResponse { IsEmpty = true, HttpStatus = 202 };

            case RpcKind.Notification:
                return HandleNotification(envelope, options);

            default:
                return await HandleRequestAsync(envelope, root, options).ConfigureAwait(false);
        }
    }

    private McpRawResponse HandleNotification(RpcEnvelope envelope, McpRequestOptions options)
    {
        // 握手时代的 notifications/initialized 与 notifications/cancelled 都只需接受。
        // 其它未知通知按 JSON-RPC 约定静默丢弃。
        if (envelope.Method == "notifications/initialized")
        {
            if (options.Session is not null)
            {
                options.Session.NegotiatedVersion ??= McpProtocol.LatestHandshake;
            }
        }
        return new McpRawResponse { IsEmpty = true, HttpStatus = 202 };
    }

    private async ValueTask<McpRawResponse> HandleRequestAsync(
        RpcEnvelope envelope, JsonElement root, McpRequestOptions options)
    {
        JsonElement parameters = envelope.Params;
        string method = envelope.Method!;

        bool modern = DetectModern(parameters, options);

        // ---- 2026-07-28 无状态信封校验阶梯 ----
        string? metaVersion = null;
        McpClientInfo? clientInfo = null;
        McpClientCapabilities? clientCapabilities = null;
        McpLogLevel? requestLogLevel = null;

        if (modern)
        {
            if (parameters.ValueKind != JsonValueKind.Object
                || !parameters.TryGetProperty("_meta", out JsonElement meta)
                || meta.ValueKind != JsonValueKind.Object)
            {
                return Error(envelope.IdRaw, McpErrorCodes.InvalidParams,
                    "params._meta 必须是对象，携带 io.modelcontextprotocol/protocolVersion 与 io.modelcontextprotocol/clientCapabilities",
                    httpStatus: 400);
            }

            if (!meta.TryGetProperty(McpProtocol.MetaProtocolVersion, out JsonElement versionElement)
                || !meta.TryGetProperty(McpProtocol.MetaClientCapabilities, out JsonElement capsElement))
            {
                return Error(envelope.IdRaw, McpErrorCodes.InvalidParams,
                    $"params._meta 缺少必填键：{McpProtocol.MetaProtocolVersion} / {McpProtocol.MetaClientCapabilities}",
                    httpStatus: 400);
            }

            metaVersion = versionElement.ValueKind == JsonValueKind.String ? versionElement.GetString() : null;

            // 头校验（HTTP 传输）。
            if (options.ValidateHeaders)
            {
                if (options.ProtocolVersionHeader is null || options.ProtocolVersionHeader != metaVersion)
                {
                    return Error(envelope.IdRaw, McpErrorCodes.HeaderMismatch,
                        "MCP-Protocol-Version 头与请求信封中的协议版本不一致", httpStatus: 400);
                }
                if (options.MethodHeader != method)
                {
                    return Error(envelope.IdRaw, McpErrorCodes.HeaderMismatch,
                        "Mcp-Method 头与请求体的 method 不一致", httpStatus: 400);
                }
                string? nameKey = method switch
                {
                    "tools/call" or "prompts/get" => "name",
                    "resources/read" => "uri",
                    _ => null,
                };
                if (nameKey is not null
                    && parameters.TryGetProperty(nameKey, out JsonElement bodyValue)
                    && bodyValue.ValueKind == JsonValueKind.String
                    && !string.Equals(options.NameHeader, bodyValue.GetString(), StringComparison.Ordinal))
                {
                    return Error(envelope.IdRaw, McpErrorCodes.HeaderMismatch,
                        $"Mcp-Name 头与请求体的 {nameKey} 参数不一致", httpStatus: 400);
                }
            }

            if (metaVersion is null)
            {
                return Error(envelope.IdRaw, McpErrorCodes.InvalidParams,
                    "协议版本信封值必须是字符串", httpStatus: 400);
            }

            if (!McpProtocol.IsModern(metaVersion))
            {
                return UnsupportedVersion(envelope.IdRaw, metaVersion);
            }

            clientInfo = ReadClientInfo(meta);
            clientCapabilities = ReadClientCapabilities(capsElement);

            if (meta.TryGetProperty(McpProtocol.MetaLogLevel, out JsonElement logLevelElement)
                && logLevelElement.ValueKind == JsonValueKind.String)
            {
                requestLogLevel = McpLogLevels.TryParse(logLevelElement.GetString());
            }
        }
        else
        {
            // 握手时代：HTTP 上若带了协议版本头，先按版本校验。
            if (options.ValidateHeaders && options.ProtocolVersionHeader is string headerVersion
                && !McpProtocol.IsSupported(headerVersion))
            {
                return UnsupportedVersion(envelope.IdRaw, headerVersion);
            }

            if (options.Session?.NegotiatedVersion is string negotiated)
            {
                metaVersion = negotiated;
            }
            else
            {
                metaVersion = options.ProtocolVersionHeader;
            }

            clientInfo = options.Session?.ClientInfo;
            clientCapabilities = options.Session?.ClientCapabilities;
        }

        McpLogLevel logThreshold = requestLogLevel
            ?? options.Session?.LogLevel
            ?? McpLogLevel.Info;

        // progressToken：2026-07-28 在 params._meta 里；握手时代在 params._meta.progressToken。
        string? progressToken = null;
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("_meta", out JsonElement metaForToken)
            && metaForToken.ValueKind == JsonValueKind.Object
            && metaForToken.TryGetProperty("progressToken", out JsonElement token)
            && token.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            progressToken = token.GetRawText();
        }

        var scope = new CallScope
        {
            ProtocolVersion = metaVersion,
            ClientInfo = clientInfo,
            ClientCapabilities = clientCapabilities,
            LogThreshold = logThreshold,
            CancellationToken = options.CancellationToken,
            Modern = modern,
            ProgressTokenRaw = progressToken,
        };

        // ---- 方法分发 ----
        switch (method)
        {
            case "initialize":
                if (modern)
                {
                    return MethodNotFound(envelope.IdRaw, method, modern: true);
                }
                return WriteInitializeResult(envelope.IdRaw, parameters, options, scope);

            case "server/discover":
                return WriteDiscoverResult(envelope.IdRaw, scope);

            case "ping":
                if (modern) return MethodNotFound(envelope.IdRaw, method, modern: true);
                return new McpRawResponse { Body = WriteResult(envelope.IdRaw, scope, static w => { }) };

            case "logging/setLevel":
            {
                if (modern) return MethodNotFound(envelope.IdRaw, method, modern: true);
                string? levelName = TryGetString(parameters, "level");
                McpLogLevel? parsed = McpLogLevels.TryParse(levelName);
                if (parsed is null)
                {
                    return Error(envelope.IdRaw, McpErrorCodes.InvalidParams, $"未知日志级别：{levelName}");
                }
                if (options.Session is not null) options.Session.LogLevel = parsed.Value;
                return new McpRawResponse { Body = WriteResult(envelope.IdRaw, scope, static w => { }) };
            }

            case "tools/list":
                return WriteToolsList(envelope.IdRaw, parameters, scope);

            case "tools/call":
                return await CallToolAsync(envelope.IdRaw, parameters, scope).ConfigureAwait(false);

            case "resources/list":
                return WriteResourcesList(envelope.IdRaw, parameters, scope);

            case "resources/templates/list":
                return WriteResourceTemplatesList(envelope.IdRaw, parameters, scope);

            case "resources/read":
                return await ReadResourceAsync(envelope.IdRaw, parameters, scope).ConfigureAwait(false);

            case "resources/subscribe":
            case "resources/unsubscribe":
            {
                if (modern) return MethodNotFound(envelope.IdRaw, method, modern: true);
                string? uri = TryGetString(parameters, "uri");
                if (string.IsNullOrEmpty(uri))
                {
                    return Error(envelope.IdRaw, McpErrorCodes.InvalidParams, "缺少 uri 参数");
                }
                if (options.Session is not null)
                {
                    if (method == "resources/subscribe") options.Session.ResourceSubscriptions.Add(uri);
                    else options.Session.ResourceSubscriptions.Remove(uri);
                }
                return new McpRawResponse { Body = WriteResult(envelope.IdRaw, scope, static w => { }) };
            }

            case "prompts/list":
                return WritePromptsList(envelope.IdRaw, parameters, scope);

            case "prompts/get":
                return await GetPromptAsync(envelope.IdRaw, parameters, scope).ConfigureAwait(false);

            case "subscriptions/listen":
                return Subscribe(envelope.IdRaw, parameters, scope);

            default:
                return MethodNotFound(envelope.IdRaw, method, modern);
        }
    }

    private bool DetectModern(JsonElement parameters, McpRequestOptions options)
    {
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("_meta", out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty(McpProtocol.MetaProtocolVersion, out _))
        {
            return true;
        }
        if (options.ProtocolVersionHeader is string header && McpProtocol.IsModern(header))
        {
            return true;
        }
        return false;
    }

    // ============ 各方法实现 ============

    private McpRawResponse WriteInitializeResult(
        string? idRaw, JsonElement parameters, McpRequestOptions options, CallScope scope)
    {
        string? requested = TryGetString(parameters, "protocolVersion");
        string negotiated = requested is not null && McpProtocol.IsSupported(requested)
            ? requested
            : McpProtocol.LatestHandshake;

        if (options.Session is not null)
        {
            options.Session.NegotiatedVersion = negotiated;
            if (parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("clientInfo", out JsonElement info)
                && info.ValueKind == JsonValueKind.Object)
            {
                options.Session.ClientInfo = new McpClientInfo(
                    info.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
                    info.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null,
                    info.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null);
            }
            if (parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("capabilities", out JsonElement caps))
            {
                options.Session.ClientCapabilities = ReadClientCapabilities(caps);
            }
        }
        scope.ProtocolVersion = negotiated;

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WriteString("protocolVersion", negotiated);
            w.WritePropertyName("capabilities");
            WriteCapabilities(w, modern: false);
            w.WritePropertyName("serverInfo");
            Info.WriteTo(w);
            if (Instructions is not null) w.WriteString("instructions", Instructions);
        });

        return new McpRawResponse { Body = body, IsInitialize = true };
    }

    private McpRawResponse WriteDiscoverResult(string? idRaw, CallScope scope)
    {
        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("supportedVersions");
            w.WriteStartArray();
            foreach (string version in McpProtocol.SupportedVersions) w.WriteStringValue(version);
            w.WriteEndArray();
            w.WritePropertyName("capabilities");
            WriteCapabilities(w, modern: true);
            if (Instructions is not null) w.WriteString("instructions", Instructions);
        });
        return new McpRawResponse { Body = body };
    }

    private void WriteCapabilities(Utf8JsonWriter w, bool modern)
    {
        w.WriteStartObject();
        if (_toolOrder.Count > 0)
        {
            w.WritePropertyName("tools");
            w.WriteStartObject();
            if (ToolsListChanged) w.WriteBoolean("listChanged", true);
            w.WriteEndObject();
        }
        if (_resourceOrder.Count > 0 || _templateOrder.Count > 0)
        {
            w.WritePropertyName("resources");
            w.WriteStartObject();
            if (!modern && ResourcesSubscribe) w.WriteBoolean("subscribe", true);
            if (ResourcesListChanged) w.WriteBoolean("listChanged", true);
            w.WriteEndObject();
        }
        if (_promptOrder.Count > 0)
        {
            w.WritePropertyName("prompts");
            w.WriteStartObject();
            if (PromptsListChanged) w.WriteBoolean("listChanged", true);
            w.WriteEndObject();
        }
        if (!modern && Logging)
        {
            w.WritePropertyName("logging");
            w.WriteStartObject();
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private McpRawResponse WriteToolsList(string? idRaw, JsonElement parameters, CallScope scope)
    {
        (int start, int count, bool hasMore) = Page(_toolOrder.Count, parameters);

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("tools");
            w.WriteStartArray();
            for (int i = start; i < start + count && i < _toolOrder.Count; i++)
            {
                _toolOrder[i].WriteDefinition(w);
            }
            w.WriteEndArray();
            if (hasMore) w.WriteString("nextCursor", (start + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }, cacheable: true);

        return new McpRawResponse { Body = body };
    }

    private async ValueTask<McpRawResponse> CallToolAsync(string? idRaw, JsonElement parameters, CallScope scope)
    {
        string? name = TryGetString(parameters, "name");
        if (string.IsNullOrEmpty(name) || !_tools.TryGetValue(name, out McpTool? tool))
        {
            return Error(idRaw, McpErrorCodes.InvalidParams, $"未知工具：{name}");
        }

        JsonElement arguments = parameters.TryGetProperty("arguments", out JsonElement args) ? args : default;

        var context = new McpToolContext
        {
            Arguments = arguments,
            CancellationToken = scope.CancellationToken,
            ProtocolVersion = scope.ProtocolVersion,
            ClientInfo = scope.ClientInfo,
            ToolName = name,
            Progress = (progress, total, message, ct) =>
            {
                scope.AddProgressNotification(idRaw, progress, total, message);
                return ValueTask.CompletedTask;
            },
            Log = (level, logger, data, ct) =>
            {
                scope.AddLogNotification(level, logger, data);
                return ValueTask.CompletedTask;
            },
        };

        McpToolResult result;
        try
        {
            result = await tool.Handler(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 客户端取消：不再回响应。
            return new McpRawResponse { IsEmpty = true, HttpStatus = 202 };
        }
        catch (Exception ex)
        {
            return Error(idRaw, McpErrorCodes.InternalError, $"工具执行异常：{ex.Message}");
        }

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("content");
            w.WriteStartArray();
            foreach (McpContent content in result.Content) content.WriteTo(w);
            w.WriteEndArray();
            if (result.StructuredContentJson is not null)
            {
                w.WritePropertyName("structuredContent");
                w.WriteRawValue(result.StructuredContentJson, skipInputValidation: false);
            }
            w.WriteBoolean("isError", result.IsError);
        });

        return new McpRawResponse { Body = body, Notifications = scope.TakeNotifications() };
    }

    private McpRawResponse WriteResourcesList(string? idRaw, JsonElement parameters, CallScope scope)
    {
        (int start, int count, bool hasMore) = Page(_resourceOrder.Count, parameters);

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("resources");
            w.WriteStartArray();
            for (int i = start; i < start + count && i < _resourceOrder.Count; i++)
            {
                _resourceOrder[i].WriteDefinition(w);
            }
            w.WriteEndArray();
            if (hasMore) w.WriteString("nextCursor", (start + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }, cacheable: true);

        return new McpRawResponse { Body = body };
    }

    private McpRawResponse WriteResourceTemplatesList(string? idRaw, JsonElement parameters, CallScope scope)
    {
        (int start, int count, bool hasMore) = Page(_templateOrder.Count, parameters);

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("resourceTemplates");
            w.WriteStartArray();
            for (int i = start; i < start + count && i < _templateOrder.Count; i++)
            {
                _templateOrder[i].WriteDefinition(w);
            }
            w.WriteEndArray();
            if (hasMore) w.WriteString("nextCursor", (start + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }, cacheable: true);

        return new McpRawResponse { Body = body };
    }

    private async ValueTask<McpRawResponse> ReadResourceAsync(string? idRaw, JsonElement parameters, CallScope scope)
    {
        string? uri = TryGetString(parameters, "uri");
        if (string.IsNullOrEmpty(uri))
        {
            return Error(idRaw, McpErrorCodes.InvalidParams, "缺少 uri 参数");
        }

        McpResourceHandler? handler = null;
        if (_resources.TryGetValue(uri, out (McpResource Resource, McpResourceHandler Handler) entry))
        {
            handler = entry.Handler;
        }
        else
        {
            foreach (McpResourceTemplate template in _templateOrder)
            {
                if (UriTemplateMatcher.Match(template.UriTemplate, uri))
                {
                    handler = template.Handler;
                    break;
                }
            }
        }

        if (handler is null)
        {
            // 2026-07-28 起资源不存在改用 -32602；更早版本用 -32002。
            int code = scope.Modern ? McpErrorCodes.InvalidParams : McpErrorCodes.ResourceNotFound;
            return Error(idRaw, code, $"资源不存在：{uri}");
        }

        McpResourceContent content;
        try
        {
            content = await handler(uri, scope.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new McpRawResponse { IsEmpty = true, HttpStatus = 202 };
        }
        catch (Exception ex)
        {
            return Error(idRaw, McpErrorCodes.InternalError, $"资源读取异常：{ex.Message}");
        }

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("contents");
            w.WriteStartArray();
            content.WriteTo(w);
            w.WriteEndArray();
        }, cacheable: true);

        return new McpRawResponse { Body = body };
    }

    private McpRawResponse WritePromptsList(string? idRaw, JsonElement parameters, CallScope scope)
    {
        (int start, int count, bool hasMore) = Page(_promptOrder.Count, parameters);

        string body = WriteResult(idRaw, scope, w =>
        {
            w.WritePropertyName("prompts");
            w.WriteStartArray();
            for (int i = start; i < start + count && i < _promptOrder.Count; i++)
            {
                _promptOrder[i].WriteDefinition(w);
            }
            w.WriteEndArray();
            if (hasMore) w.WriteString("nextCursor", (start + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }, cacheable: true);

        return new McpRawResponse { Body = body };
    }

    private async ValueTask<McpRawResponse> GetPromptAsync(string? idRaw, JsonElement parameters, CallScope scope)
    {
        string? name = TryGetString(parameters, "name");
        if (string.IsNullOrEmpty(name) || !_prompts.TryGetValue(name, out McpPrompt? prompt))
        {
            return Error(idRaw, McpErrorCodes.InvalidParams, $"未知提示词：{name}");
        }

        Dictionary<string, string> arguments = parameters.TryGetProperty("arguments", out JsonElement args)
            ? args.ToStringDictionary()
            : new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (McpPromptArgument argument in prompt.Arguments)
        {
            if (argument.Required && !arguments.ContainsKey(argument.Name))
            {
                return Error(idRaw, McpErrorCodes.InvalidParams, $"缺少必填参数：{argument.Name}");
            }
        }

        McpPromptResult result;
        try
        {
            result = await prompt.Handler(arguments, scope.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new McpRawResponse { IsEmpty = true, HttpStatus = 202 };
        }
        catch (Exception ex)
        {
            return Error(idRaw, McpErrorCodes.InternalError, $"提示词处理异常：{ex.Message}");
        }

        string body = WriteResult(idRaw, scope, w =>
        {
            if (result.Description is not null) w.WriteString("description", result.Description);
            w.WritePropertyName("messages");
            w.WriteStartArray();
            foreach (McpPromptMessage message in result.Messages) message.WriteTo(w);
            w.WriteEndArray();
        });

        return new McpRawResponse { Body = body };
    }

    /// <summary>解析 <c>subscriptions/listen</c> 的 <c>params.notifications</c> 过滤器。</summary>
    private static McpSubscriptionFilter ReadSubscriptionFilter(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("notifications", out JsonElement filter)
            || filter.ValueKind != JsonValueKind.Object)
        {
            return new McpSubscriptionFilter();
        }

        var uris = new List<string>();
        if (filter.TryGetProperty("resourceSubscriptions", out JsonElement subs) && subs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in subs.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string uri) uris.Add(uri);
            }
        }

        return new McpSubscriptionFilter
        {
            ToolsListChanged = filter.TryGetProperty("toolsListChanged", out JsonElement t) && t.ValueKind == JsonValueKind.True,
            PromptsListChanged = filter.TryGetProperty("promptsListChanged", out JsonElement p) && p.ValueKind == JsonValueKind.True,
            ResourcesListChanged = filter.TryGetProperty("resourcesListChanged", out JsonElement r) && r.ValueKind == JsonValueKind.True,
            ResourceSubscriptions = uris,
        };
    }

    /// <summary>
    /// <c>subscriptions/listen</c>（2026-07-28）：建立长连接订阅流。
    /// 传输层拿到 <see cref="McpRawResponse.Subscription"/> 后写 ack 并持续消费。
    /// </summary>
    private McpRawResponse Subscribe(string? idRaw, JsonElement parameters, CallScope scope)
    {
        McpSubscriptionFilter filter = ReadSubscriptionFilter(parameters);
        var subscription = new McpSubscription(idRaw ?? "null", filter);
        RegisterSubscription(subscription);
        return new McpRawResponse { Subscription = subscription };
    }

    // ============ 结果/错误写出 ============

    private string WriteResult(string? idRaw, CallScope scope, Action<Utf8JsonWriter> writeBody, bool cacheable = false) =>
        RpcWriter.Result(idRaw ?? "null", w =>
        {
            w.WriteStartObject();
            if (scope.Modern)
            {
                w.WriteString("resultType", McpProtocol.ResultTypeComplete);
                w.WritePropertyName("_meta");
                w.WriteStartObject();
                w.WritePropertyName(McpProtocol.MetaServerInfo);
                Info.WriteTo(w);
                w.WriteEndObject();
            }
            writeBody(w);
            if (scope.Modern && cacheable && EmitCacheHints)
            {
                w.WriteNumber("ttlMs", Math.Max(0, CacheTtlMs));
                w.WriteString("cacheScope", CacheScope);
            }
            w.WriteEndObject();
        });

    private McpRawResponse Error(string? idRaw, int code, string message, int httpStatus = 200)
    {
        return new McpRawResponse
        {
            Body = RpcWriter.Error(idRaw, code, message),
            HttpStatus = httpStatus,
        };
    }

    private McpRawResponse MethodNotFound(string? idRaw, string method, bool modern)
    {
        // 2026-07-28：HTTP 上未实现方法回 404 + -32601；其它传输回 200/-32601。
        return new McpRawResponse
        {
            Body = RpcWriter.Error(idRaw, McpErrorCodes.MethodNotFound, $"未知方法：{method}"),
            HttpStatus = modern ? 404 : 200,
        };
    }

    private McpRawResponse UnsupportedVersion(string? idRaw, string requested)
    {
        return new McpRawResponse
        {
            HttpStatus = 400,
            Body = RpcWriter.Error(idRaw, McpErrorCodes.UnsupportedProtocolVersion,
                "不支持的协议版本", w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("supported");
                    w.WriteStartArray();
                    foreach (string version in McpProtocol.SupportedVersions) w.WriteStringValue(version);
                    w.WriteEndArray();
                    w.WriteString("requested", requested);
                    w.WriteEndObject();
                }),
        };
    }

    // ============ 分页 ============

    private (int Start, int Count, bool HasMore) Page(int total, JsonElement parameters)
    {
        if (PageSize <= 0) return (0, total, false);

        int start = 0;
        string? cursor = TryGetString(parameters, "cursor");
        if (!string.IsNullOrEmpty(cursor) && int.TryParse(cursor, out int parsed) && parsed >= 0)
        {
            start = parsed;
        }
        int count = Math.Min(PageSize, Math.Max(0, total - start));
        return (start, count, start + count < total);
    }

    // ============ 参数辅助 ============

    private static string? TryGetString(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static McpClientInfo? ReadClientInfo(JsonElement meta)
    {
        if (!meta.TryGetProperty(McpProtocol.MetaClientInfo, out JsonElement info)
            || info.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        string? name = info.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        string? version = info.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? title = info.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        return new McpClientInfo(name, version, title);
    }

    private static McpClientCapabilities ReadClientCapabilities(JsonElement caps)
    {
        bool roots = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("roots", out _);
        bool sampling = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("sampling", out _);
        bool elicitation = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("elicitation", out JsonElement e)
            && e.ValueKind == JsonValueKind.Object;
        return new McpClientCapabilities
        {
            Roots = roots,
            Sampling = sampling,
            Elicitation = elicitation,
            RawJson = caps.ValueKind == JsonValueKind.Undefined ? null : caps.GetRawText(),
        };
    }

    /// <summary>一次调用的临时作用域：收集进度与日志通知。</summary>
    private sealed class CallScope
    {
        private readonly List<string> _notifications = new();

        public string? ProtocolVersion { get; set; }
        public McpClientInfo? ClientInfo { get; init; }
        public McpClientCapabilities? ClientCapabilities { get; init; }
        public McpLogLevel LogThreshold { get; init; } = McpLogLevel.Info;
        public CancellationToken CancellationToken { get; init; }
        public bool Modern { get; init; }

        /// <summary>请求的 progressToken 原文；null 表示客户端没给，progress 通知按规范不应发送。</summary>
        public string? ProgressTokenRaw { get; init; }

        public void AddProgressNotification(string? idRaw, double progress, double? total, string? message)
        {
            if (ProgressTokenRaw is null) return;      // 没有 token 就没有 progress 通知
            _notifications.Add(NotificationEnvelope.Progress(ProgressTokenRaw, progress, total, message));
        }

        public void AddLogNotification(McpLogLevel level, string logger, JsonElement? data)
        {
            if (!McpLogLevels.ShouldSend(level, LogThreshold)) return;
            _notifications.Add(NotificationEnvelope.Log(level, logger, data));
        }

        public IReadOnlyList<string> TakeNotifications()
        {
            if (_notifications.Count == 0) return [];
            string[] copy = _notifications.ToArray();
            _notifications.Clear();
            return copy;
        }
    }
}
