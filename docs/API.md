# NanoHttp API 参考

## 1. 包与命名空间

| 项目 | 程序集 | 命名空间 | 职责 |
|---|---|---|---|
| `src/NanoHttp` | `NanoHttp.dll` | `NanoHttp` / `NanoHttp.Http` / `NanoHttp.Parsing` | 传输、解析、请求/响应模型 |
| `src/NanoHttp.Server` | `NanoHttp.Server.dll` | `NanoHttp.Server` 及子命名空间 | 路由/中间件/鉴权/静态文件/WS/DI/日志/宿主 |

## 2. NanoHttp 核心

### 2.1 NanoHttpServer

| 成员 | 说明 |
|---|---|
| `NanoHttpServer(NanoHttpOptions? options = null)` | 构造 |
| `NanoRequestHandler? Handler` | `(NanoRequest, NanoResponse) => Task` |
| `Listen(IPAddress, int)` / `Listen(IPAddress, int, Action<NanoListenOptions>)` | 注册监听端点（可多次，可 TLS）；`port=0` 由系统分配 |
| `ListenLocalhost(int)` / `ListenAny(int)` | 便捷方法 |
| `IReadOnlyList<IPEndPoint> BoundEndpoints` | 实际绑定的端点（含动态端口） |
| `StartAsync(CancellationToken)` | 启动 accept 循环 |
| `StopAsync(TimeSpan? drainTimeout, CancellationToken)` / `Stop()` | 优雅停机 |
| `IsRunning` / `ConnectionCount` / `Options` | 状态 |
| `DisposeAsync()` | 停止并释放 |

### 2.2 NanoRequest

`Method` `Target` `Path` `QueryString` `Scheme` `Host` `HttpVersion` `Headers`（`NanoHeaderCollection`）
`InputStream` `ContentLength64` `ContentType` `HasEntityBody` `RemoteEndPoint` `LocalEndPoint`
`RequestAborted` `IsWebSocketRequest` `ProtocolVersion`
`Query`（`IReadOnlyDictionary<string,string>`）`Cookies` `GetCookie(name)`
`AcceptWebSocketAsync(string? subProtocol, CancellationToken)`

### 2.3 NanoResponse

`StatusCode` `Headers` `ContentLength` `ContentType` `HasStarted` `IsCompleted` `Body`（`Stream`）
`WriteAsync` / `WriteJsonAsync` / `WriteNoContentAsync` / `WriteErrorAsync`
`SetHeader(name, value)` `CompleteAsync()` `AbortAsync()`

### 2.4 NanoHttpOptions / NanoHttpLimits / NanoListenOptions

`NanoHttpOptions`：`Limits` `Logger` `NoDelay`(true) `AcceptRetryDelayMilliseconds`(10) `ShutdownTimeout`(10s)
`Backlog`(512) `CreateBoundListenSocket`（`Func<IPEndPoint, Socket?>`，返回 null 回退默认；对齐 Kestrel 同名钩子）

`NanoHttpLimits` 默认值见 README 表格。

`NanoListenOptions.UseHttps(cert)` / `UseHttps(cert, o => { SslProtocols; ClientCertificateRequired; })`
ALPN 固定只宣告 `http/1.1`。

### 2.5 NanoHttp.Http

- `NanoHeaderCollection`：大小写不敏感，保持注册顺序；`Set` / `Add` / `GetValues` / `Remove` /
  `TryGetValue` / `EnumerateAll`；索引器同名多值以 `", "` 连接。
- `ContentTypes.Get(ext)`：跨平台 MIME 表。

## 3. NanoHttp.Server

### 3.1 NanoWebServer

| 分类 | 成员 |
|---|---|
| 路由 | `Map` `MapGet` `MapPost` `MapPut` `MapDelete` `MapPatch` `ClearRoutes` `Routes` `RouteCount` |
| 中间件 | `Use(MiddlewareDelegate)` `UseStaticFiles(prefix, root, maxAge[, logger])` / `UseStaticFiles(prefix, root, StaticFileOptions)` `UseCompression(Action<CompressionOptions>?)` |
| 鉴权 | `UseJwtAuth(secret[, cleanupInterval, clockSkew, logger])` `UseSimpleToken` `UseBearerToken` `AllowAnonymous(path)` `WhiteList` `Blacklist` |
| CORS | `UseCors(allowedOrigin = null)`（默认只回显同源；拒绝 `null`） |
| 限流 | `UseRateLimit(RateLimiter, keySelector?)` |
| WebSocket | `EnableWebSocket` `WebSockets`（`WebSocketHub`） |
| 日志 | `Logger` `AccessLog`（`AccessLogOptions`） |
| DI | `ServiceProvider`；处理器内 `req.Services()` / `req.GetService<T>()` / `req.RequireService<T>()` |
| 生命周期 | `Listen(host, port)` `Listen(port)` `Start()` `Start(host, port)` `StartAsync()` `Stop()` `StopAsync()` `IsRunning` `Prefix` |
| 异常 | `OnUnhandledException(Action<Exception, NanoRequest>)` |
| 辅助 | `GetLocalAddresses()` `UnixSeconds()` `UnixMilliseconds()` |

### 3.2 请求/响应扩展（`NanoHttp.Server.Http`）

与 NanoServer 上的 HttpListener 扩展一一对应：

| NanoServer（HttpListener） | NanoHttp.Server（NanoRequest/NanoResponse） |
|---|---|
| `request.ReadBodyAsString[Async]()` | 同名 |
| `request.GetQuery(key)` / `GetQuery<T>(key)` | 同名 |
| `request.ParseQuery()` / `ParseForm()` | 同名（`ParseForm` 仅 urlencoded；multipart 用 `ParseMultipart()`） |
| `request.RouteValues` / `GetRouteValue<T>(name)` | `IReadOnlyDictionary<string,string>` 路径参数捕获 + 零反射强类型转换 |
| `web.UseJwtAuth(secret, ITokenRevocationStore store, ...)` | 注入可持久化 JWT 撤销存储（默认内存 `TokenBlacklist`） |
| `request.ParseMultipart(options?)` | `NanoMultipartForm`，流式 multipart/form-data |
| `request.LastEventId()` / `WaitForDisconnectAsync()` / `RegisterDisconnect()` | SSE 断连感知 |
| `response.StartSseAsync()` / `WriteSseAsync()` / `WriteSseCommentAsync()` | SSE 写出，断连返回 `false` |
| `request.GetToken()` / `ExtractToken()` / `TryGetCookie()` | 同名（cookie 名 `nano_token`） |
| `response.WriteAsync/WriteJsonAsync/WriteNoContent/WriteErrorAsync/SetHeader` | 同名，`WriteNoContent` 变为 `WriteNoContentAsync` |
| `response.SendFileAsync/SendStreamAsync/SendFileAsync(Range)` | 同名 |
| `request.SaveFileAsync` | 同名 |
| `response.AppendCookie/DeleteCookie/ClearCookies` | 同名 |
| `response.WriteTextAsync/WriteBytesAsync/WriteStreamAsync`（ChunkWriter） | 同名 |

### 3.3 Hosting（`NanoHttp.Server.Hosting`）

- `AddNanoServer(services, Action<NanoServerOptions>?, Action<NanoWebServer>?)`
- `NanoServerHost : IHostedService, IAsyncDisposable`
- `NanoServerOptions`：`Host` `Port` `ListenHost` `ListenPort` `EnableWebSocket` `WebSocketMaxConnections`
  `EnableWebSocketHeartbeat` `WebSocketHeartbeatTimeout` `JwtSecret` `JwtClockSkew`
  `BlacklistCleanupInterval` `StaticFilePrefix` `StaticFileRoot` `StaticFileMaxAgeSeconds`
  `StaticFilesBeforeAuth` `CorsAllowedOrigin` `EnableCors` `AnonymousPaths`

### 3.4 安全

- `Jwt.Generate/Verify/DecodePayload`（HS256，`FixedTimeEquals`）
- `TokenBlacklist`（`Add(token, absoluteUnixSeconds)` 语义为绝对过期时间）
- `RateLimiter(capacity, window)`
- `SsrfGuard.Check(url)`（解析后按 IP 判定）

## 4. 与 NanoServer 的差异

| 项 | NanoServer | NanoHttp.Server |
|---|---|---|
| 传输 | `HttpListener` | 自建 Socket + `System.IO.Pipelines` |
| 解析 | 平台实现 | Kestrel v10 移植 `HttpParser` + 手写 body 解码泵 |
| TLS | 需系统配置/证书绑定（Windows 需 netsh） | `Listen(..., o => o.UseHttps(cert))` 跨平台 |
| HTTP/1.0 | 平台决定 | 支持（显式 keep-alive） |
| 请求体 | `HttpListenerRequest.InputStream` | `NanoRequest.InputStream`（`Stream`） |
| 路径 | `Url.AbsolutePath`（未解码/已解码混合） | `Path` 已在解析层解码 + 点段折叠 |
| Host 校验 | 平台 | 强制：缺失/重复/非法一律 400 |
| 传输编码 | 平台 | 强制：末编码须 chunked；TE+CL 时 CL 移到 `X-Content-Length` |
| 路径解码 | 上层做 | 解析层做（`PathDecoder`） |


---

## 相关包

- **`NanoHttp.Mcp`**：基于本库的 MCP（Model Context Protocol）服务端。见 [docs/MCP.md](MCP.md)。
