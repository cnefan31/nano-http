using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NanoHttp.Server.Hosting;
using NanoHttp.Http;
using NanoHttp.Server.Http;
using NanoHttp.Server.Logging;
using NanoHttp.Server.Middleware;
using NanoHttp.Server.Routing;
using NanoHttp.Server.Security;
using NanoHttp.Server.WebSockets;

namespace NanoHttp.Server;

/// <summary>
/// 轻量 Web 服务器（NanoHttp.Server 层）。底层为 <see cref="NanoHttp.NanoHttpServer"/>
/// 的 TCP/Socket 传输与 Kestrel 移植解析器，不依赖 HttpListener。
/// <para>
/// 请求处理顺序：CORS → 中间件管线（按注册顺序）→ WebSocket 升级 → 路由匹配 → 处理器。
/// </para>
/// </summary>
public sealed class NanoWebServer : IAsyncDisposable
{
    private readonly NanoHttpServer _http;
    private readonly RouteTable _routes = new();
    private volatile bool _serverStopping;
    private readonly MiddlewarePipeline _pipeline = new();
    private readonly HashSet<string> _whiteList = new(StringComparer.OrdinalIgnoreCase);
    private Action<Exception, NanoRequest>? _exceptionObserver;
    private IServiceProvider? _serviceProvider;

    /// <summary>构造函数。</summary>
    public NanoWebServer() : this(new NanoHttpOptions()) { }

    /// <summary>用给定选项构造。</summary>
    public NanoWebServer(NanoHttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _http = new NanoHttpServer(options);
        _http.Handler = HandleRequestAsync;
        WebSockets = new WebSocketHub(new WebSocketOptions());
    }

    /// <summary>底层 HTTP 服务器（负责 Listen / TLS / 停机）。</summary>
    public NanoHttpServer Http => _http;

    /// <summary>监听端点的选项（限额、日志、TLS 等）。</summary>
    public NanoHttpOptions HttpOptions => _http.Options;

    /// <summary>WebSocket 连接管理。启用后与 HTTP 共用同一端口。</summary>
    public WebSocketHub WebSockets { get; }

    /// <summary>默认内存 JWT 吊销名单。配合 <see cref="AuthMiddleware.Jwt"/> 使用。</summary>
    public TokenBlacklist Blacklist { get; } = new();

    /// <summary>
    /// 自定义 JWT 撤销存储（如 Redis / SQLite 持久实现）。为 null 时使用 <see cref="Blacklist"/>。
    /// 应在调用 UseJwtAuth 之前设置，或直接通过 UseJwtAuth 的 store 重载传入。
    /// </summary>
    public ITokenRevocationStore? RevocationStore { get; set; }

    /// <summary>免鉴权路径集合（仅对精确路径生效）。</summary>
    public IReadOnlySet<string> WhiteList => _whiteList;

    /// <summary>是否正在监听。</summary>
    public bool IsRunning => _http.IsRunning;

    /// <summary>实际监听前缀，如 http://127.0.0.1:8090/。未启动时为 null。</summary>
    public string? Prefix { get; private set; }

    /// <summary>已注册路由数。</summary>
    public int RouteCount => _routes.Count;

    /// <summary>是否启用 WebSocket。</summary>
    public bool EnableWebSocket { get; set; }

    /// <summary>宿主配置。由通用主机集成层写入，直接自建服务时可忽略。</summary>
    public NanoServerOptions Options { get; } = new();

    /// <summary>库内部日志器。默认 <see cref="NullLogger.Instance"/>。</summary>
    public ILogger Logger
    {
        get => _logger;
        set
        {
            _logger = value ?? NullLogger.Instance;
            HttpOptions.Logger = _logger;
            WebSockets.Logger = _logger;
        }
    }
    private ILogger _logger = NullLogger.Instance;

    /// <summary>访问日志配置。</summary>
    public AccessLogOptions AccessLog { get; } = new();

    /// <summary>依赖注入根容器。设置后每个请求会创建独立作用域。</summary>
    public IServiceProvider? ServiceProvider
    {
        get => _serviceProvider;
        set => _serviceProvider = value;
    }

    // ---------------- 路由 ----------------

    /// <summary>注册路由。<paramref name="method"/> 为 null 表示接受任意方法。</summary>
    public NanoWebServer Map(string path, RequestHandler handler, string? method = null)
    {
        _routes.Add(path, handler, method);
        return this;
    }

    public NanoWebServer MapGet(string path, RequestHandler handler) => Map(path, handler, "GET");
    public NanoWebServer MapPost(string path, RequestHandler handler) => Map(path, handler, "POST");
    public NanoWebServer MapPut(string path, RequestHandler handler) => Map(path, handler, "PUT");
    public NanoWebServer MapDelete(string path, RequestHandler handler) => Map(path, handler, "DELETE");
    public NanoWebServer MapPatch(string path, RequestHandler handler) => Map(path, handler, "PATCH");

    /// <summary>清空全部路由。</summary>
    public NanoWebServer ClearRoutes()
    {
        _routes.Clear();
        return this;
    }

    /// <summary>列出已注册路由。</summary>
    public IReadOnlyList<RouteEntry> Routes => _routes.Entries();

    // ---------------- 中间件 ----------------

    /// <summary>添加中间件。返回 true 放行，false 终结请求。</summary>
    public NanoWebServer Use(MiddlewareDelegate middleware)
    {
        _pipeline.Use(middleware);
        return this;
    }

    /// <summary>托管静态文件。</summary>
    public NanoWebServer UseStaticFiles(string urlPrefix, string rootFolder, int maxAgeSeconds = 0)
        => UseStaticFiles(urlPrefix, rootFolder, maxAgeSeconds, NullLogger.Instance);

    /// <summary>托管静态文件，并指定日志器。</summary>
    public NanoWebServer UseStaticFiles(string urlPrefix, string rootFolder, int maxAgeSeconds, ILogger logger)
    {
        var mw = new StaticFilesMiddleware(urlPrefix, rootFolder, maxAgeSeconds) { Logger = logger };
        return Use(mw.InvokeAsync);
    }

    /// <summary>托管静态文件并启用 rewrite / redirect / SPA fallback。</summary>
    public NanoWebServer UseStaticFiles(string urlPrefix, string rootFolder, StaticFileOptions options)
        => UseStaticFiles(urlPrefix, rootFolder, 0, options, NullLogger.Instance);

    /// <summary>托管静态文件，同时指定缓存秒数、扩展选项与日志器。</summary>
    public NanoWebServer UseStaticFiles(string urlPrefix, string rootFolder, int maxAgeSeconds,
        StaticFileOptions options, ILogger? logger = null)
    {
        var mw = new StaticFilesMiddleware(urlPrefix, rootFolder, maxAgeSeconds, options)
        {
            Logger = logger ?? NullLogger.Instance,
        };
        return Use(mw.InvokeAsync);
    }

    /// <summary>
    /// 启用可选响应压缩（br / gzip）。应注册在 UseStaticFiles 与业务路由之前；
    /// 与 Range / ETag / 304 的交互见 <see cref="ResponseCompressionMiddleware"/>。
    /// </summary>
    public NanoWebServer UseCompression(Action<CompressionOptions>? configure = null)
    {
        var options = new CompressionOptions();
        configure?.Invoke(options);
        return Use((req, res) => ResponseCompressionMiddleware.InvokeAsync(req, res, options));
    }

    /// <summary>把路径加入免鉴权白名单。</summary>
    public NanoWebServer AllowAnonymous(string path)
    {
        _whiteList.Add(RouteTable.NormalizePath(path));
        return this;
    }

    /// <summary>启用 JWT 鉴权。</summary>
    public NanoWebServer UseJwtAuth(string secret, TimeSpan? cleanupInterval = null, TimeSpan? clockSkew = null)
        => UseJwtAuth(secret, cleanupInterval, clockSkew, NullLogger.Instance);

    /// <summary>启用 JWT 鉴权，并指定日志器。</summary>
    public NanoWebServer UseJwtAuth(string secret, TimeSpan? cleanupInterval, TimeSpan? clockSkew, ILogger logger)
        => UseJwtAuthCore(secret, RevocationStore ?? Blacklist, cleanupInterval, clockSkew, logger);

    /// <summary>启用 JWT 鉴权并注入自定义（可持久化的）令牌撤销存储。</summary>
    public NanoWebServer UseJwtAuth(string secret, ITokenRevocationStore revocationStore,
        TimeSpan? cleanupInterval = null, TimeSpan? clockSkew = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(revocationStore);
        RevocationStore = revocationStore;
        return UseJwtAuthCore(secret, revocationStore, cleanupInterval, clockSkew, logger ?? NullLogger.Instance);
    }

    private NanoWebServer UseJwtAuthCore(string secret, ITokenRevocationStore store,
        TimeSpan? cleanupInterval, TimeSpan? clockSkew, ILogger logger)
    {
        Use(AuthMiddleware.Jwt(secret, _whiteList, store, clockSkew, logger));
        if (cleanupInterval is { } interval && interval > TimeSpan.Zero)
        {
            if (store is TokenBlacklist bl)
            {
                bl.StartAutoCleanup(interval);
            }
            else
            {
                // 自定义存储：定期调用 CleanExpired（应用也可自管清理周期）
                _ = Task.Run(async () =>
                {
                    while (!_serverStopping)
                    {
                        try { await Task.Delay(interval).ConfigureAwait(false); }
                        catch { break; }
                        try { store.CleanExpired(); } catch { /* 清理失败不中断服务 */ }
                    }
                });
            }
        }
        return this;
    }

    /// <summary>启用简单 Token 鉴权（比对 Authorization 头原值）。</summary>
    public NanoWebServer UseSimpleToken(string token)
    {
        Use(AuthMiddleware.SimpleToken(token, _whiteList));
        return this;
    }

    /// <summary>启用 Bearer Token 鉴权（会剥离 Bearer 前缀）。</summary>
    public NanoWebServer UseBearerToken(string token)
    {
        Use(AuthMiddleware.BearerToken(token, _whiteList));
        return this;
    }

    /// <summary>启用 CORS。为 null 时仅回显同源请求。</summary>
    public NanoWebServer UseCors(string? allowedOrigin = null)
    {
        Use((request, response) => HandleCorsAsync(request, response, allowedOrigin));
        return this;
    }

    private Task<bool> HandleCorsAsync(NanoRequest request, NanoResponse response, string? allowedOrigin)
    {
        string? origin = request.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
        {
            return Task.FromResult(true);
        }

        bool hasExplicitAllowList = !string.IsNullOrEmpty(allowedOrigin);

        if (!hasExplicitAllowList)
        {
            // 同源判定：Origin 必须等于本服务的 scheme://Host。
            string host = request.Headers["Host"] ?? request.Host;
            string? self = string.IsNullOrEmpty(host) ? null : $"{request.Scheme}://{host}";
            if (self is null || !string.Equals(origin, self, StringComparison.OrdinalIgnoreCase))
            {
                NanoLogger.CorsRejected(_logger, origin);
                return Task.FromResult(true);
            }
        }
        else if (!string.Equals(allowedOrigin, origin, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(true);
        }

        // "null" Origin（sandbox iframe / file://）不可信，永不放行。
        if (string.Equals(origin, "null", StringComparison.Ordinal))
        {
            return Task.FromResult(true);
        }

        response.Headers["Access-Control-Allow-Origin"] = origin;
        response.Headers["Access-Control-Allow-Credentials"] = "true";
        response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, PATCH, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization, X-Requested-With";
        response.Headers["Access-Control-Max-Age"] = "86400";

        if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 204;
            response.ContentLength = 0;
            return CompleteAndStopAsync(response);
        }

        return Task.FromResult(true);
    }

    private static async Task<bool> CompleteAndStopAsync(NanoResponse response)
    {
        await response.CompleteAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>启用请求限流。key 由调用方给出（通常取客户端 IP）。</summary>
    public NanoWebServer UseRateLimit(RateLimiter limiter, Func<NanoRequest, string>? keySelector = null)
    {
        ArgumentNullException.ThrowIfNull(limiter);
        keySelector ??= req => req.RemoteEndPoint?.Address.ToString() ?? "unknown";

        return Use(async (request, response) =>
        {
            string key = keySelector(request);
            if (limiter.TryAcquire(key)) return true;

            NanoLogger.RateLimited(_logger, key);
            await response.WriteErrorAsync(429, "Too Many Requests").ConfigureAwait(false);
            return false;
        });
    }

    /// <summary>设置处理器异常的观察者。</summary>
    public NanoWebServer OnUnhandledException(Action<Exception, NanoRequest> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _exceptionObserver = observer;
        return this;
    }

    // ---------------- 生命周期 ----------------

    /// <summary>监听 127.0.0.1 指定端口（只注册端点，不启动）。</summary>
    public NanoWebServer Listen(int port = 8090)
    {
        string hostPart = string.IsNullOrWhiteSpace(Options.Host) ? "127.0.0.1" : Options.Host!;
        return Listen(hostPart, port);
    }

    /// <summary>监听指定主机与端口。<paramref name="host"/> 支持 IP 字面量、localhost 与 "+"（所有网卡）。</summary>
    public NanoWebServer Listen(string host, int port = 8090)
    {
        System.Net.IPAddress address;
        if (host is "+" or "*" or "0.0.0.0") address = System.Net.IPAddress.Any;
        else if (host is "::" or "[::]") address = System.Net.IPAddress.IPv6Any;
        else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) address = System.Net.IPAddress.Loopback;
        else if (!System.Net.IPAddress.TryParse(host, out address!))
        {
            throw new ArgumentException($"无法解析主机：{host}", nameof(host));
        }

        _http.Listen(address, port);
        Prefix = $"http://{host}:{port}/";
        return this;
    }

    /// <summary>启动服务（同步包装）。</summary>
    public void Start(int port = 8090)
    {
        if (!IsListeningConfigured) Listen(port);
        StartAsync().GetAwaiter().GetResult();
    }

    /// <summary>启动服务并监听指定主机。</summary>
    public void Start(string host, int port = 8090)
    {
        Listen(host, port);
        StartAsync().GetAwaiter().GetResult();
    }

    /// <summary>启动服务（异步）。需先 <c>Listen</c> 指定端点。</summary>
    public async Task StartAsync()
    {
        if (IsRunning) throw new InvalidOperationException("服务已在运行。");
        if (!IsListeningConfigured) Listen(Options.Port);

        Prefix = BuildPrefix();
        await _http.StartAsync().ConfigureAwait(false);

        bool isAot = !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
        NanoLogger.ServerStarted(_logger, Prefix ?? "(unknown)", isAot ? "NativeAOT" : "JIT");
    }

    private bool IsListeningConfigured => _http.BoundEndpoints.Count > 0;

    private string BuildPrefix()
    {
        IReadOnlyList<System.Net.IPEndPoint> endpoints = _http.BoundEndpoints;
        if (endpoints.Count == 0) return "(unbound)";
        System.Net.IPEndPoint ep = endpoints[0];
        string host = ep.Address.Equals(System.Net.IPAddress.Any) ? "0.0.0.0" : ep.Address.ToString();
        return $"http://{host}:{ep.Port}/";
    }

    /// <summary>停止服务。</summary>
    public async Task StopAsync()
    {
        _serverStopping = true;
        await _http.StopAsync().ConfigureAwait(false);
        await WebSockets.CloseAllAsync("Server stopped").ConfigureAwait(false);
        Blacklist.StopAutoCleanup();
        NanoLogger.ServerStopped(_logger, Prefix ?? "(unknown)");
    }

    /// <summary>同步停止。</summary>
    public void Stop() => StopAsync().GetAwaiter().GetResult();

    // ---------------- 请求处理 ----------------

    private async Task HandleRequestAsync(NanoRequest request, NanoResponse response)
    {
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        IDisposable? scope = null;
        IServiceProvider? previous = RequestScope.Current;
        int status = response.StatusCode;
        string path = request.Path;

        try
        {
            if (_serviceProvider is not null)
            {
                IServiceScope requestScope = _serviceProvider.CreateScope();
                scope = requestScope;
                RequestScope.Current = requestScope.ServiceProvider;
            }
            else
            {
                RequestScope.Current = null;
            }

            if (!await _pipeline.InvokeAsync(request, response, request.RequestAborted).ConfigureAwait(false))
            {
                return;
            }

            if (request.IsWebSocketRequest)
            {
                if (!EnableWebSocket)
                {
                    response.StatusCode = 400;
                    await response.WriteErrorAsync(400, "WebSocket disabled").ConfigureAwait(false);
                    return;
                }
                await WebSockets.AcceptAsync(request, response).ConfigureAwait(false);
                return;
            }

            RouteMatch match = _routes.Match(request.Path, request.Method);

            // HEAD 未显式注册时回退到 GET 路由（RFC 9110 §9.3.2）；响应体由连接层自动抑制。
            if (!match.IsMatched && string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                match = _routes.Match(request.Path, "GET");
            }

            if (match.IsMatched)
            {
                request.SetRouteValues(match.Entry!.ParameterNames, match.CapturedValues);
                await match.Entry.Handler(request, response).ConfigureAwait(false);
                return;
            }

            if (match.Kind == RouteMatchKind.MethodNotAllowed)
            {
                string allow = string.Join(", ", match.AllowedMethods);
                response.Headers["Allow"] = allow;
                NanoLogger.MethodNotAllowed(_logger, request.Method, path, allow);
                await response.WriteAsync($"Method Not Allowed. Allowed: {allow}", ContentTypes.Plain, 405).ConfigureAwait(false);
                return;
            }

            NanoLogger.RouteNotFound(_logger, request.Method, path);
            await response.WriteAsync("Not Found", ContentTypes.Plain, 404).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NanoLogger.UnhandledException(_logger, ex, request.Method, path);

            if (_exceptionObserver is not null)
            {
                try { _exceptionObserver(ex, request); }
                catch (Exception observeEx) when (observeEx is not OutOfMemoryException) { }
            }

            if (!response.HasStarted)
            {
                response.StatusCode = 500;
                try
                {
                    await response.WriteErrorAsync(500, "Internal Server Error").ConfigureAwait(false);
                }
                catch (Exception writeEx) when (writeEx is IOException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
            else
            {
                await response.AbortAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            RequestScope.Current = previous;
            scope?.Dispose();

            WriteAccessLog(request, response, path, startedAt);
        }
    }

    private void WriteAccessLog(NanoRequest request, NanoResponse response, string path, long startedAt)
    {
        if (!AccessLog.Enabled) return;
        if (AccessLog.ExcludedPaths.Contains(path)) return;

        double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

        if (AccessLog.SlowRequestThreshold > TimeSpan.Zero
            && elapsedMs < AccessLog.SlowRequestThreshold.TotalMilliseconds)
        {
            return;
        }

        if (!AccessLog.ShouldSample()) return;

        if (AccessLog.IncludeQueryString && !string.IsNullOrEmpty(request.QueryString))
        {
            path += request.QueryString;
        }

        NanoLogger.RequestCompleted(_logger, request.Method, path, response.StatusCode, Math.Round(elapsedMs, 2));
    }

    /// <summary>枚举本机可用 IPv4 地址（调试时提示访问入口）。</summary>
    public static List<string> GetLocalAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        result.Add(addr.Address.ToString());
                    }
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
        }
        return result;
    }

    /// <summary>Unix 秒时间戳。</summary>
    public static long UnixSeconds(long addSeconds = 0)
        => DateTimeOffset.UtcNow.ToUnixTimeSeconds() + addSeconds;

    /// <summary>Unix 毫秒时间戳。</summary>
    public static long UnixMilliseconds(long addMilliseconds = 0)
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + addMilliseconds;

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await WebSockets.DisposeAsync().ConfigureAwait(false);
        Blacklist.Dispose();
    }
}
