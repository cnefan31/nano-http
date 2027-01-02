# NanoHttp.Server

**基于 NanoHttp 传输层的 HTTP/1.1 应用服务器**：路由、中间件管线、静态文件、JWT/Token 鉴权、
CORS、限流、SSRF 防护、WebSocket Hub、每请求 DI 作用域、`ILogger` 结构化访问日志、
通用主机（`IHostedService`）集成。面向 NativeAOT，零反射。

> 只需要 HTTP 传输层（不要路由/中间件）请直接用 **`NanoHttp`**。
> 需要 MCP 服务端请装 **`NanoHttp.Mcp`**，需要 OPC UA 服务端请装 **`NanoHttp.OpcUa`**。

---

## 安装与依赖

```bash
dotnet add package NanoHttp.Server --version 1.6.0
```

| 依赖 | 版本 | 用途 |
|---|---|---|
| `NanoHttp` | 1.6.0（传递） | TCP 传输、Kestrel 移植解析、请求/响应模型 |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.13 | `ILogger` 结构化日志 |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.13 | 每请求 DI 作用域 |
| `Microsoft.Extensions.Hosting.Abstractions` | 10.0.13 | `IHostedService` / 通用主机 |
| `Microsoft.Extensions.Options` | 10.0.13 | `NanoServerOptions` |

包内附带 `LICENSE`、`NOTICE`、`SECURITY.md`、`CHANGELOG.md`、`docs/API.md`、`docs/PERFORMANCE.md`。

---

## 30 秒上手

### 通用主机模式

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddNanoServer(o =>
{
    o.Host = "127.0.0.1";
    o.Port = 8090;
    o.JwtSecret = "至少 32 字节的密钥";
    o.EnableWebSocket = true;
    o.StaticFilePrefix = "/";
    o.StaticFileRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    o.AnonymousPaths.Add("/api/health");
}, server =>
{
    server.MapGet("/api/health", (req, res) => res.WriteAsync("ok"));
    server.MapGet("/api/me", (req, res) => res.WriteJsonAsync($$"""{"user":"{{req.GetToken()}}"}"""));
});

await builder.Build().RunAsync();
```

### 独立模式（不用通用主机）

```csharp
await using var server = new NanoWebServer();
server.Logger = loggerFactory.CreateLogger("NanoHttp");

server.EnableWebSocket = true;
server.UseJwtAuth("secret");
server.AllowAnonymous("/api/health");
server.UseCors();

server.MapGet("/api/health", (req, res) => res.WriteAsync("ok"));
server.MapPost("/api/echo", async (req, res) =>
    await res.WriteAsync(await req.ReadBodyAsStringAsync()));

server.Listen("127.0.0.1", 8090);
await server.StartAsync();
```

---

## `NanoWebServer`

| 分类 | 成员 | 入参 → 返回 |
|---|---|---|
| 构造 | `NanoWebServer()` / `NanoWebServer(NanoHttpOptions options)` | — |
| 路由 | `Map(path, handler, method?)` | `string, RequestHandler, string?` → `NanoWebServer` |
| | `MapGet` / `MapPost` / `MapPut` / `MapDelete` / `MapPatch` | `(string, RequestHandler)` → `NanoWebServer` |
| | `ClearRoutes()` / `Routes` / `RouteCount` | — |
| 中间件 | `Use(MiddlewareDelegate)` | `(req, res) => Task<bool>`（false 表示已应答，停止管线） |
| | `UseStaticFiles(prefix, root, maxAgeSeconds = 0[, logger])` | → `NanoWebServer` |
| 鉴权 | `UseJwtAuth(secret[, cleanupInterval, clockSkew[, logger]])` | → `NanoWebServer`（HS256） |
| | `UseSimpleToken(token)` / `UseBearerToken(token)` | → `NanoWebServer` |
| | `AllowAnonymous(path)` | 白名单路径（可多次） |
| CORS | `UseCors(allowedOrigin = null)` | 默认只回显同源；拒绝 `null` |
| 限流 | `UseRateLimit(limiter, keySelector?)` | `RateLimiter`, `Func<NanoRequest,string>?` |
| WebSocket | `EnableWebSocket` / `WebSockets` | `bool` / `WebSocketHub` |
| 日志 | `Logger` / `AccessLog` | `ILogger` / `AccessLogOptions` |
| DI | `ServiceProvider`；处理器内 `req.Services()` / `req.GetService<T>()` / `req.RequireService<T>()` | |
| 生命周期 | `Listen(port)` / `Listen(host, port)` / `Start()` / `Start(host, port)` / `StartAsync()` / `Stop()` / `StopAsync()` | |
| 状态 | `IsRunning` / `Prefix` / `WhiteList` / `Blacklist` / `Http` / `HttpOptions` / `Options` | |
| 异常 | `OnUnhandledException(Action<Exception, NanoRequest>)` | 观察者 |
| 辅助 | `GetLocalAddresses()` / `UnixSeconds(addSeconds)` / `UnixMilliseconds(addMs)` | `static` |

`RequestHandler` = `(NanoRequest request, NanoResponse response) => Task`。

### 路由匹配

- 精确段匹配 + `*` 单段通配 + `{name}` 路径参数捕获（如 `MapGet("/api/items/{id}", ...)` → `req.RouteValues["id"]`）。
  字面量段越多越具体，同具体度后注册者优先；参数名大小写不敏感，双花括号必须独占一段（不支持 `pre-{id}`）。
- 未命中 → 404；命中路径但方法不符 → 405（带 `Allow` 头）。
- 路径写在解析层已解码并折叠点段，路由表不再二次解码；无参数路由匹配仍零分配。

### 中间件

`MiddlewareDelegate` = `(NanoRequest, NanoResponse) => Task<bool>`，返回 `false` 表示本层已写出响应。
`MiddlewarePipeline` 有 `Use` / `Clear` / `InvokeAsync(req, res, ct)`；内置 `AuthMiddleware.Jwt / SimpleToken / BearerToken`。

静态托管可通过 `StaticFileOptions` 启用精确 rewrite / redirect 与 SPA fallback：
`web.UseStaticFiles("/", wwwroot, new StaticFileOptions { Rewrites = [...], FallbackFile = "/index.html" })`。
`StaticFileRewriteRule` 支持 `RewriteTo`（内部重写，仍受路径容纳与隐藏文件校验）与 `RedirectTo`（仅允许站内绝对路径，防开放重定向）。
默认 `FallbackPredicate` 只认浏览器导航请求（`GET/HEAD` + `Sec-Fetch-Dest: document` + 最后一段无 '.'），避免把 API 404 兜底成 `index.html`；老客户端可自定义谓词。

`UseCompression(Action<CompressionOptions>?)`：可选 br / gzip 响应压缩，需注册在 `UseStaticFiles` 前。
协商 `Accept-Encoding`（br 优先、尊重 `q=0`），默认阈值 1024 字节，仅压缩文本 / JSON / JS / SVG / WASM / XML；
带 `Range` 请求与 204/304 自动跳过；压缩时去掉 `Content-Length`（改 chunked）、加 `Vary: Accept-Encoding`、
给 ETag 追加 `-br` / `-gzip` 后缀避免 304 验证器混淆。

---

## 请求 / 响应扩展（`NanoHttp.Server.Http`）

`RequestExtensions`：

| 扩展 | 返回 | 说明 |
|---|---|---|
| `ReadBodyAsString()` / `ReadBodyAsStringAsync(ct?)` | `string` / `Task<string>` | 读完整请求体（上限见 `NanoHttpLimits.MaxRequestBodySize`） |
| `GetQuery(key)` / `GetQuery<T>(key)` | `string?` / `T?` | 单值查询参数（含 `int`/`bool`/`Guid` 等转换） |
| `ParseQuery()` / `ParseForm()` | `Dictionary<string,string>` | 全量解析（form 仅 `application/x-www-form-urlencoded`） |
| `GetToken()` / `ExtractToken()` | `string?` | 从 `Authorization: Bearer` 或 `nano_token` cookie 取 token |
| `TryGetCookie(key, out value)` | `bool` | 取指定 cookie |
| `GetRouteValue<T>(name)` | `T?` | 强类型读取 `{name}` 路径参数（零反射，与 `GetQuery<T>` 同类型转换） |
| `SaveFileAsync(savePath, onProgress?, ct?)` | `Task<bool>` | 请求体流式落盘（带进度回调） |

`ResponseExtensions`：`WriteAsync(content, contentType?, statusCode?, ct?)`、
`WriteJsonAsync(json, statusCode?, ct?)`、`WriteNoContentAsync()`、
`WriteErrorAsync(statusCode, message, ct?)`、`SetHeader(name, value)`。

`ChunkWriter`：`WriteTextAsync(text, ct?)`、`WriteBytesAsync(bytes, ct?)`、
`WriteStreamAsync(stream, bufferSize?, ct?)` —— 未知长度正文走 chunked。

`SseWriter`：`StartSseAsync(ct?)`（设 `Content-Type: text/event-stream` / `Cache-Control: no-cache` /
`X-Accel-Buffering: no` 并立即刷头）、`WriteSseAsync(data?, event?, id?, retry?, ct?)` → `Task<bool>`
（多行走 `data:`，客户端断开返回 `false`）、`WriteSseCommentAsync(comment, ct?)`（心跳注释）；
配合 `req.LastEventId()`、`req.WaitForDisconnectAsync()`、`req.RegisterDisconnect(callback)` 感知客户端取消
（连接读泵在 EOF 时取消 `RequestAborted`）。

`MultipartRequestExtensions.ParseMultipart(options?)` → `NanoMultipartForm`：流式解析
`multipart/form-data`，逐个 `await foreach` 产出 `NanoMultipartPart`（`Name` / `FileName` / `ContentType` /
`InputStream` / `ReadAsStringAsync()` / `CopyToAsync()`），不把整个请求体读进内存；
`NanoMultipartOptions` 控制 `MaxPartSize`(64MB) / `MaxParts`(64) / `MaxTotalSize`(128MB) /
`MaxHeaderBytes`(16KB) / `MaxBoundaryLength`(70，RFC 2046 校验)，超限抛 `InvalidDataException`（可回 413）。

`FileTransfer`：`SendFileAsync(path, asAttachment?, request?, ct?)`（传 `request` 且带 `Range` 时回 206 分段 + `Content-Range` / `Accept-Ranges`，适合视频拖动）、
`SendStreamAsync(stream, contentType, isLive?, ct?)`。

`CookieExtensions`：`AppendCookie(key, value, CookieOptions?)`（`HttpOnly` / `Secure` / `SameSite` /
`MaxAge` / `Path` / `Domain`）、`DeleteCookie(key, path?, domain?)`、`ClearCookies()`。

---

## 安全

JWT 吊销存储通过 `ITokenRevocationStore` 抽象，默认实现是内存 `TokenBlacklist`（重启即丢）；
应用可通过 `web.UseJwtAuth(secret, myPersistentStore)` 注入 Redis / SQLite / 文件实现，
或在调用前设置 `web.RevocationStore`。接口方法为 `Add(tokenId, expireAtUnixSeconds)` /
`Contains(tokenId)` / `Remove(tokenId)` / `CleanExpired()`，第二参是绝对 Unix 秒时间戳（非 TTL）。

| 组件 | API | 说明 |
|---|---|---|
| `Jwt` | `Generate(payloadJson, secret)` / `Verify(token, secret, clockSkew?)` / `DecodePayload(token)` / `ReadLongClaim` / `ReadStringClaim` | HS256，`CryptographicOperations.FixedTimeEquals` 比较签名 |
| `TokenBlacklist` | `Add(tokenId, expireAtUnixSeconds)` / `Contains` / `Remove` / `CleanExpired()` / `StartAutoCleanup(interval)` | 吊销名单，支持自动清理（绝对过期时间） |
| `RateLimiter` | `new RateLimiter(capacity = 100, window?)` / `TryAcquire(key)` | 令牌桶，按 key 分桶 |
| `SsrfGuard` | `IsSafe(url, out verdict[, allowPrivateNetworks])` / `IsSafe(url, out verdict, out addresses, allowPrivateNetworks)` | 解析后按 IP 判定；`Verdict`：`Allowed` / `BadScheme` / `Loopback` / `Private` / `LinkLocal`（含云元数据 169.254.169.254）/ `Reserved` / `Unresolvable` |

实践要点（详见包内 `SECURITY.md`）：

- `UseCors()` 默认只回显同源，**拒绝** `Origin: null`；需要放通时显式传 `allowedOrigin`。
- `AccessLog.IncludeQueryString = false`（默认）：避免 token 落日志。
- 静态文件前缀校验（`GetFullPath` + 根目录前缀）+ 拒绝对点文件。
- 请求体未读完自动排空（`MaxDrainBytes` 上限），超限直接断开（防走私）。

---

## 日志

`NanoLogger` 是 `[LoggerMessage]` 源生成（零装箱），事件 ID 分段：`ServerLifecycle 1000`、
`RequestPipeline 2000`、`Exception 3000`、`Authentication 4000`、`StaticFiles 5000`、
`WebSocket 6000`、`Security 7000`。

`AccessLogOptions`：`Enabled`(true) `IncludeQueryString`(false) `SlowRequestThreshold`(0 = 全记)
`ExcludedPaths`（默认 `{"/api/health"}`）`SampleEvery`(1)。

> **同步写文件的访问日志是主要性能成本**（实测 -44% ~ -70% 吞吐）。
> 高 QPS 场景用 `SampleEvery` 抽样、`SlowRequestThreshold` 只记慢请求，或写入异步 provider。

---

## WebSocket

```csharp
server.EnableWebSocket = true;

server.WebSockets.OnMessage = async (clientId, message, reply) =>
    await reply($"echo: {message}");
server.WebSockets.OnConnectionChanged = (clientId, connected) => Task.CompletedTask;

server.MapGet("/ws", (req, res) => server.WebSockets.AcceptAsync(req, res));
```

`WebSocketHub`：`AcceptAsync(req, res)`、`SendAsync(clientId, message)`、`BroadcastAsync(message)`、
`CloseClientAsync(clientId, reason?)`、`CloseAllAsync(reason?)`、`OnlineClients()`、`DisposeAsync()`。

`WebSocketOptions`：`MaxConnections`(1000) `EnableHeartbeat`(false) `HeartbeatTimeout`(30 s)
`HeartbeatInterval`(5 s) `PingText`("ping") `ReceiveBufferSize`(4096) `MaxMessageBytes`(4 MB)。
心跳默认关闭（零后台开销）；开启后定期巡检并断掉静默连接；单条消息超限即断开。

---

## 通用主机集成（`NanoHttp.Server.Hosting`）

```csharp
builder.Services.AddNanoServer(
    o => { o.Host = "127.0.0.1"; o.Port = 8090; o.JwtSecret = "…"; },
    server => { server.MapGet("/api/health", (req, res) => res.WriteAsync("ok")); });
```

`NanoServerOptions`：`Host` `Port` `ListenHost` `ListenPort` `EnableWebSocket` `WebSocketMaxConnections`
`EnableWebSocketHeartbeat` `WebSocketHeartbeatTimeout` `JwtSecret` `JwtClockSkew`
`BlacklistCleanupInterval` `StaticFilePrefix` `StaticFileRoot` `StaticFileMaxAgeSeconds`
`StaticFilesBeforeAuth` `CorsAllowedOrigin` `EnableCors` `AnonymousPaths`。

`NanoServerHost : IHostedService, IAsyncDisposable` 负责 `StartAsync` / `StopAsync`。

---

## 性能

环境：Apple M1 Pro（10 核）、macOS 15.7.9、.NET 10、NativeAOT、`hey`、回环。
完整方法与各轮数据见 `docs/PERFORMANCE.md`（随包附带）。

**关闭访问日志时（应用层本身口径）**：

| 路径 | NanoHttp.Server |
|---|---:|
| `GET /api/health` | **90–101k req/s** |
| `GET /api/me`（JWT） | **85–95k** |
| `GET /api/di`（DI 作用域） | **86–94k** |
| `GET /tiny.txt`（静态） | **45–52k** |
| `GET` 404 | 22–25k |
| 无 keepalive | 20–25k |

**同机交替 A/B 对 NanoServer（HttpListener）**：health **1.85–1.90x**、JWT **2.08–2.11x**、
DI **2.07–2.10x**、静态 **1.74–1.93x**、404 1.16x、无 keepalive 1.05x。

**延迟**：P50 0.6–0.9 ms、P99 2.0–6.0 ms。
**每请求分配**：仅 `Host` 头 1 B、4 头 + JSON 256 B、20 头 1,281 B（对齐 Kestrel 的 288 B 以内）。
**长时稳定性**（10 分钟 / 76 M 请求）：126.9k req/s 波动 2.3%、workingSet 30 MB 封顶、
gen2 每 40 s 一次、GC 暂停 0.91% 墙钟、零错误。

**JIT vs AOT**：AOT 约 +9%。

---

## NativeAOT

```bash
dotnet publish -c Release -r osx-arm64 -p:PublishAot=true
```

`IsAotCompatible=true`；全库无反射；JSON 由使用方用 `JsonSerializerContext` 源生成。
示例 `samples/NanoHttp.Sample` 即 AOT 发布 + 浏览器测试台（48 项自测）。

---

## 边界

- 不做 HTTP/2、HTTP/3。
- 不做会话存储（JWT 无状态；吊销靠 `TokenBlacklist` 内存表，进程重启即丢）。
- 不做 sendfile，也不做静态文件元数据缓存（会引出 ETag 陈旧问题）；`FileTransfer` 只做 Range 分段，不做条件请求。
- 不做模板引擎、表单 multipart 上传解析（`ParseForm` 只支持 urlencoded）。

## 相关包

| 包 | 说明 |
|---|---|
| `NanoHttp` | 核心传输与解析（本包的依赖） |
| `NanoHttp.Mcp` | MCP 服务端：JSON-RPC 2.0、tools/resources/prompts、stdio + Streamable HTTP |
| `NanoHttp.OpcUa` | OPC UA 服务端：UA-TCP 二进制协议、点位注册与更新、外部读写与订阅 |

## 许可

MIT。
