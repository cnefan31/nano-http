using System.Text;
using System.Text.Json;
using NanoHttp.Http;
using NanoHttp.Mcp.Internal;
using NanoHttp.Server;
using NanoHttp.Server.Http;

namespace NanoHttp.Mcp.Transport;

/// <summary>
/// MCP Streamable HTTP 传输：在 NanoHttp.Server 上暴露单个 MCP 端点，
/// 同时支持 POST（JSON-RPC 请求）与 GET（握手时代 SSE 流）。
/// <para>
/// 双时代兼容：握手时代（<c>initialize</c>，2025-11-25 及更早，可带 <c>Mcp-Session-Id</c> 会话）
/// 与无状态信封时代（2026-07-28，每请求自带 <c>_meta</c>，校验
/// <c>MCP-Protocol-Version</c> / <c>Mcp-Method</c> / <c>Mcp-Name</c> 三个头）。
/// </para>
/// </summary>
public sealed class McpHttpTransport
{
    private readonly McpServer _server;
    private readonly McpHttpOptions _options;
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionsLock = new();

    /// <summary>用服务端与选项构造。</summary>
    public McpHttpTransport(McpServer server, McpHttpOptions? options = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _options = options ?? new McpHttpOptions();
    }

    private sealed class SessionEntry
    {
        public required McpSessionState State { get; init; }
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>把 MCP 端点注册到 <see cref="NanoWebServer"/>。</summary>
    public void Map(NanoWebServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        string path = NormalizePath(_options.Path);

        server.MapPost(path, HandlePostAsync);
        server.MapGet(path, HandleGetAsync);
        if (_options.EnableDelete) server.MapDelete(path, HandleDeleteAsync);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/mcp";
        if (path[0] != '/') path = "/" + path;
        return path;
    }

    // ============ POST：JSON-RPC 请求 ============

    private async Task HandlePostAsync(NanoRequest request, NanoResponse response)
    {
        if (!ValidateOrigin(request))
        {
            await WriteForbiddenAsync(response).ConfigureAwait(false);
            return;
        }

        if (!HasAccept(request, "application/json") && !HasAccept(request, "text/event-stream"))
        {
            // 规范要求客户端 Accept 两个都列；宽松处理：Accept 完全缺失（curl 默认 */*）按接受处理。
            string? accept = request.Headers["Accept"];
            if (accept is not null && !accept.Contains('*', StringComparison.Ordinal))
            {
                await response.WriteAsync(
                    "Accept 头必须列出 application/json 与 text/event-stream",
                    ContentTypes.Plain, 406).ConfigureAwait(false);
                return;
            }
        }

        string body = await request.ReadBodyAsStringAsync(request.RequestAborted).ConfigureAwait(false);
        if (body.Length == 0)
        {
            await response.WriteJsonAsync(
                RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "请求体为空"), 400).ConfigureAwait(false);
            return;
        }

        if (Encoding.UTF8.GetByteCount(body) > _options.MaxRequestBodyBytes)
        {
            await response.WriteJsonAsync(
                RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "请求体超过上限"), 413).ConfigureAwait(false);
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            await response.WriteJsonAsync(
                RpcWriter.Error(null, McpErrorCodes.ParseError, $"JSON 解析失败：{ex.Message}"), 400)
                .ConfigureAwait(false);
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                await response.WriteJsonAsync(
                    RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "MCP 不支持 JSON-RPC 批量请求"), 400)
                    .ConfigureAwait(false);
                return;
            }

            McpSessionState? session = null;
            string? sessionId = request.Headers[McpProtocol.HeaderSessionId];
            if (!string.IsNullOrEmpty(sessionId))
            {
                session = ResolveSession(sessionId);
                if (session is null)
                {
                    await response.WriteJsonAsync(
                        RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "会话不存在或已过期"), 404)
                        .ConfigureAwait(false);
                    return;
                }
            }
            else if (_options.RequireSessionId)
            {
                await response.WriteJsonAsync(
                    RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "缺少 Mcp-Session-Id 头"), 400)
                    .ConfigureAwait(false);
                return;
            }
            else if (_options.EnableSessions)
            {
                // 无会话 ID：用一个未注册的状态承接本次请求；若它是 initialize，稍后签发 ID。
                session = new McpSessionState();
            }

            var options = new McpRequestOptions
            {
                ValidateHeaders = true,
                ProtocolVersionHeader = request.Headers[McpProtocol.HeaderProtocolVersion],
                MethodHeader = request.Headers[McpProtocol.HeaderMethod],
                NameHeader = request.Headers[McpProtocol.HeaderName],
                Session = session,
                CancellationToken = request.RequestAborted,
            };

            McpRawResponse result;
            try
            {
                result = await _server.HandleAsync(document.RootElement, options).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await response.WriteNoContentAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                await response.WriteJsonAsync(
                    RpcWriter.Error(null, McpErrorCodes.InternalError, $"服务端异常：{ex.Message}"), 500)
                    .ConfigureAwait(false);
                return;
            }

            // 握手：initialize 成功且启用了会话时签发 Mcp-Session-Id，并把协商状态存入会话表。
            if (result.IsInitialize && _options.EnableSessions && session is not null && string.IsNullOrEmpty(sessionId))
            {
                string newId = RegisterSession(session);
                response.Headers[McpProtocol.HeaderSessionId] = newId;
            }
            else if (!string.IsNullOrEmpty(sessionId))
            {
                TouchSession(sessionId);
            }

            await WriteResponseAsync(response, result).ConfigureAwait(false);
        }
    }

    // ============ GET：握手时代的 SSE 流（可选） ============

    private async Task HandleGetAsync(NanoRequest request, NanoResponse response)
    {
        if (!ValidateOrigin(request))
        {
            await WriteForbiddenAsync(response).ConfigureAwait(false);
            return;
        }

        // 2026-07-28 移除了 GET 流；为兼容老客户端仍可开一个只发通知的 SSE 流，
        // 但对不带协议版本头的老客户端明确回 405（按 2025-06-18 规范允许）。
        if (!HasAccept(request, "text/event-stream"))
        {
            await response.WriteAsync(
                "GET 需要 Accept: text/event-stream", ContentTypes.Plain, 406).ConfigureAwait(false);
            return;
        }

        if (!_options.EnableSubscriptions)
        {
            await response.WriteAsync("本服务未启用订阅流", ContentTypes.Plain, 405).ConfigureAwait(false);
            return;
        }

        response.ContentType = ContentTypes.EventStream;
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        CancellationToken ct = request.RequestAborted;
        var queue = System.Threading.Channels.Channel.CreateBounded<string>(
            new System.Threading.Channels.BoundedChannelOptions(64)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            });

        using IDisposable sink = _server.AddNotificationSink(json =>
        {
            queue.Writer.TryWrite(json);
            return ValueTask.CompletedTask;
        });

        try
        {
            // 立即写出响应头（开始 chunked），之后持续等通知；每 15 秒发一行 SSE 注释保活。
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                string? message = null;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    message = await queue.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 静默期：发一行 SSE 注释保活。
                    await response.WriteTextAsync(": ping\n\n", ct).ConfigureAwait(false);
                    continue;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                await response.WriteTextAsync($"event: message\ndata: {message}\n\n", ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // 客户端断开。
        }
    }

    // ============ DELETE：显式结束会话 ============

    private async Task HandleDeleteAsync(NanoRequest request, NanoResponse response)
    {
        string? sessionId = request.Headers[McpProtocol.HeaderSessionId];
        if (string.IsNullOrEmpty(sessionId))
        {
            await response.WriteAsync("缺少 Mcp-Session-Id 头", ContentTypes.Plain, 400).ConfigureAwait(false);
            return;
        }

        bool removed;
        lock (_sessionsLock) removed = _sessions.Remove(sessionId);
        if (!removed)
        {
            await response.WriteAsync("会话不存在", ContentTypes.Plain, 404).ConfigureAwait(false);
            return;
        }
        await response.WriteNoContentAsync().ConfigureAwait(false);
    }

    // ============ 响应写出 ============

    private async Task WriteResponseAsync(NanoResponse response, McpRawResponse result)
    {
        if (result.Subscription is McpSubscription subscription)
        {
            await WriteSubscriptionAsync(response, subscription).ConfigureAwait(false);
            return;
        }

        if (result.IsEmpty)
        {
            await response.WriteAsync(string.Empty, ContentTypes.Json, result.HttpStatus).ConfigureAwait(false);
            return;
        }

        if (result.Body is null)
        {
            await response.WriteNoContentAsync().ConfigureAwait(false);
            return;
        }

        bool wantsSse = _options.AlwaysSse || result.Notifications.Count > 0;
        if (!wantsSse)
        {
            response.ContentType = ContentTypes.Json;
            await response.WriteAsync(result.Body, ContentTypes.Json, result.HttpStatus).ConfigureAwait(false);
            return;
        }

        // SSE：先写请求级通知，再写最终响应，随后关闭流（2025-06-18 §Sending Messages）。
        response.StatusCode = result.HttpStatus;
        response.ContentType = ContentTypes.EventStream;
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        foreach (string notification in result.Notifications)
        {
            await response.WriteTextAsync($"event: message\ndata: {notification}\n\n").ConfigureAwait(false);
        }
        await response.WriteTextAsync($"event: message\ndata: {result.Body}\n\n").ConfigureAwait(false);
        await response.CompleteAsync().ConfigureAwait(false);
    }

    private async Task WriteSubscriptionAsync(NanoResponse response, McpSubscription subscription)
    {
        try
        {
            response.ContentType = ContentTypes.EventStream;
            response.Headers["Cache-Control"] = "no-cache";
            response.Headers["X-Accel-Buffering"] = "no";

            await response.WriteTextAsync($"event: message\ndata: {subscription.BuildAcknowledged()}\n\n").ConfigureAwait(false);

            await foreach (string message in subscription.ReadAllAsync().ConfigureAwait(false))
            {
                await response.WriteTextAsync($"event: message\ndata: {message}\n\n").ConfigureAwait(false);
            }
            await response.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // 客户端断开：视为取消。
        }
        finally
        {
            subscription.Dispose();
        }
    }

    private static async Task WriteForbiddenAsync(NanoResponse response)
    {
        await response.WriteAsync("Origin 不被允许", ContentTypes.Plain, 403).ConfigureAwait(false);
    }

    // ============ Origin / Accept 校验 ============

    private bool ValidateOrigin(NanoRequest request)
    {
        string? origin = request.Headers["Origin"];
        if (origin is null) return true; // 非浏览器客户端

        if (_options.AllowedOrigins is { Length: > 0 } allowed)
        {
            if (allowed.Contains("*", StringComparer.Ordinal)) return true;
            if (allowed.Contains(origin, StringComparer.OrdinalIgnoreCase)) return true;
        }

        // 默认：只接受「同为本机」的 Origin（http://localhost:port / http://127.0.0.1:port）。
        return OriginIsLocal(origin);
    }

    private static bool OriginIsLocal(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri)) return false;
        return uri.Host is "localhost" or "127.0.0.1" or "::1";
    }

    private static bool HasAccept(NanoRequest request, string token)
    {
        string? accept = request.Headers["Accept"];
        if (accept is null) return true;
        return accept.Contains(token, StringComparison.OrdinalIgnoreCase)
            || accept.Contains("*/*", StringComparison.Ordinal);
    }

    // ============ 会话管理 ============

    private string RegisterSession(McpSessionState state)
    {
        string id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_sessionsLock)
        {
            PruneExpiredSessions();

            if (_options.MaxSessions > 0 && _sessions.Count >= _options.MaxSessions)
            {
                // 淘汰最久未用的一条（会话状态本就只在内存里，客户端会重新 initialize）。
                string? oldestKey = null;
                DateTimeOffset oldestSeen = DateTimeOffset.MaxValue;
                foreach (KeyValuePair<string, SessionEntry> pair in _sessions)
                {
                    if (pair.Value.LastSeen < oldestSeen)
                    {
                        oldestSeen = pair.Value.LastSeen;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey is not null) _sessions.Remove(oldestKey);
            }

            _sessions[id] = new SessionEntry { State = state };
        }
        return id;
    }

    private McpSessionState? ResolveSession(string sessionId)
    {
        lock (_sessionsLock)
        {
            PruneExpiredSessions();
            if (_sessions.TryGetValue(sessionId, out SessionEntry? entry))
            {
                entry.LastSeen = DateTimeOffset.UtcNow;
                return entry.State;
            }
        }
        return null;
    }

    private void TouchSession(string sessionId)
    {
        lock (_sessionsLock)
        {
            if (_sessions.TryGetValue(sessionId, out SessionEntry? entry)) entry.LastSeen = DateTimeOffset.UtcNow;
        }
    }

    private void PruneExpiredSessions()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - _options.SessionIdleTimeout;
        List<string>? expired = null;
        foreach (KeyValuePair<string, SessionEntry> pair in _sessions)
        {
            if (pair.Value.LastSeen < cutoff) (expired ??= new List<string>()).Add(pair.Key);
        }
        if (expired is null) return;
        foreach (string id in expired) _sessions.Remove(id);
    }

    /// <summary>当前活跃会话数（健康检查/观测用）。</summary>
    public int SessionCount
    {
        get { lock (_sessionsLock) return _sessions.Count; }
    }
}
