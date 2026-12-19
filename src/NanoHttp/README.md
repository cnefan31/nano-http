# NanoHttp

**轻量 HTTP/1.1 协议核心库**，面向 NativeAOT。给需要自己控制 HTTP 传输层的场景用：
只提供「Socket → 解析 → `NanoRequest` / `NanoResponse` → 写回」这一层，不含路由、中间件、托管主机。
唯一的外部依赖是 `Microsoft.Extensions.Logging.Abstractions`（只用于 `ILogger`），
不依赖 ASP.NET Core、不依赖 `HttpListener`。

> 需要路由、静态文件、JWT、CORS、WebSocket、DI 这些上层能力，请装 **`NanoHttp.Server`**（它依赖本包）。
> 需要 MCP 服务端请装 **`NanoHttp.Mcp`**，需要 OPC UA 服务端请装 **`NanoHttp.OpcUa`**。

- 传输：自建 `Socket` + `System.IO.Pipelines` 读泵。
- 解析：移植自 **Kestrel v10**（MIT，文件保留 .NET Foundation 版权头，见 `NOTICE`），行为与 Kestrel 同源。
- 反射：**零**。`IsAotCompatible=true` + `IsTrimmable=true`，`dotnet publish -p:PublishAot=true` 零 IL 警告。

---

## 安装与依赖

```bash
dotnet add package NanoHttp --version 1.4.1
```

| 依赖 | 版本 | 用途 |
|---|---|---|
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.13 | 只用于 `ILogger`（`NanoHttpOptions.Logger`）；可传 null 不记日志 |
| .NET | net10.0 | 唯一 TFM |

没有传递依赖 ASP.NET Core，没有第三方 NuGet。包内附带 `LICENSE`、`NOTICE`、`SECURITY.md`、
`CHANGELOG.md`、`docs/API.md`、`docs/PERFORMANCE.md`。

---

## 30 秒上手

```csharp
using System.Net;
using NanoHttp;

await using var server = new NanoHttpServer();

server.Handler = (req, res) => res.WriteAsync($"hello {req.Path}");

server.Listen(IPAddress.Loopback, 8090);   // 可多次调用；port=0 由系统分配
await server.StartAsync();

Console.WriteLine(server.BoundEndpoints[0]);   // 127.0.0.1:8090（或实际分配端口）
```

TLS：

```csharp
using var cert = X509Certificate2.CreateFromPemFile("cert.pem", "key.pem");

await using var server = new NanoHttpServer();
server.Handler = (req, res) => res.WriteAsync("https");
server.Listen(IPAddress.Any, 8443, o => o.UseHttps(cert));
await server.StartAsync();
```

---

## 核心 API

### `NanoHttpServer`

| 成员 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `NanoHttpServer(NanoHttpOptions? options = null)` | 选项（可 null） | — | 构造，不绑定端口 |
| `Handler` | `NanoRequestHandler?`（`(NanoRequest, NanoResponse) => Task`） | — | 唯一的请求处理器（push 主 API） |
| `Listen(IPAddress address, int port)` | 地址、端口 | `NanoHttpServer` | 注册监听端点，可链式多次调用；`port=0` 系统分配 |
| `Listen(IPAddress address, int port, Action<NanoListenOptions>? configure)` | 同上 + TLS 配置 | `NanoHttpServer` | 传 `o => o.UseHttps(cert)` 启用 TLS |
| `ListenLocalhost(int port = 8090)` | 端口 | `NanoHttpServer` | 等价于 `Listen(IPAddress.Loopback, port)` |
| `ListenAny(int port = 8090)` | 端口 | `NanoHttpServer` | 等价于 `Listen(IPAddress.Any, port)` |
| `StartAsync(CancellationToken ct = default)` | 取消令牌 | `Task` | 启动 accept 循环 |
| `StopAsync(TimeSpan? drainTimeout = null, CancellationToken ct = default)` | 排空等待 | `Task` | 优雅停机：等待在途请求，超时强关 |
| `Stop()` | — | `void` | 同步版 `StopAsync()` |
| `DisposeAsync()` | — | `ValueTask` | 停机并释放 |
| `BoundEndpoints` | — | `IReadOnlyList<IPEndPoint>` | 实际绑定的端点（含动态端口） |
| `IsRunning` | — | `bool` | 是否在监听 |
| `ConnectionCount` | — | `int` | 当前活动连接数 |
| `Options` | — | `NanoHttpOptions` | 服务级选项 |

### `NanoRequest`

| 成员 | 类型 | 说明 |
|---|---|---|
| `Method` | `string` | 请求方法（原样保留，未知方法也会到达 Handler） |
| `Target` | `string` | 原始 request-target（未解码） |
| `Path` | `string` | 已解码 + 点段折叠的路径 |
| `QueryString` | `string` | 不含 `?` 的查询串 |
| `Query` | `IReadOnlyDictionary<string,string>` | 惰性解析的查询参数（重复键取第一个） |
| `Scheme` | `string` | `http` / `https` |
| `Host` | `string` | Host 头（HTTP/1.1 缺失或重复在解析层就 400） |
| `HttpVersion` | `HttpVersion` | `Http10` / `Http11` |
| `ProtocolVersion` | `string` | `"HTTP/1.1"` 等 |
| `Headers` | `NanoHeaderCollection` | 大小写不敏感，保持顺序 |
| `InputStream` | `Stream` | 请求体流（无体时为 `Stream.Null`） |
| `ContentLength64` | `long` | `Content-Length`，未知为 `-1` |
| `ContentType` | `string?` | 等价 `Headers["Content-Type"]` |
| `HasEntityBody` | `bool` | 是否有请求体 |
| `RemoteEndPoint` / `LocalEndPoint` | `IPEndPoint?` | 连接两端 |
| `RequestAborted` | `CancellationToken` | 连接中断或超时即取消 |
| `IsWebSocketRequest` | `bool` | 是否 `Upgrade: websocket` 请求 |
| `Cookies` / `GetCookie(name)` | `IReadOnlyDictionary<string,string>` / `string?` | 解析 Cookie 头 |
| `AcceptWebSocketAsync(string? subProtocol = null, CancellationToken ct = default)` | | `Task<WebSocket>`，完成 RFC 6455 升级 |

### `NanoResponse`

| 成员 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `StatusCode` | `int`（默认 200） | — | 响应状态码 |
| `Headers` | `NanoHeaderCollection` | — | 自行管理字段 |
| `ContentLength` | `long?` | — | 显式定长；为 null 且体未定长则自动 chunked |
| `ContentType` | `string?` | — | 写 `Content-Type` 头 |
| `WriteAsync(string content, string? contentType = null, int? statusCode = null, CancellationToken ct = default)` | | `Task` | 一次写完（含头） |
| `WriteJsonAsync(string json, int? statusCode = null, CancellationToken ct = default)` | | `Task` | 写 JSON 正文 |
| `WriteNoContentAsync()` | | `Task` | 204 |
| `WriteErrorAsync(int statusCode, string message, CancellationToken ct = default)` | | `Task` | 写纯文本错误 |
| `SetHeader(string name, string value)` | | `void` | 设置响应头 |
| `Body` | | `Stream` | 流式写响应体（chunked） |
| `CompleteAsync(CancellationToken ct = default)` | | `ValueTask` | 结束响应 |
| `AbortAsync()` | | `ValueTask` | 直接断连（不写响应） |
| `HasStarted` / `IsCompleted` | | `bool` | 状态 |

### `NanoHttpOptions` / `NanoHttpLimits` / `NanoListenOptions`

`NanoHttpOptions`：`Limits` `Logger` `NoDelay`(true) `AcceptRetryDelayMilliseconds`(10)
`Backlog`(512) `CreateBoundListenSocket`（`Func<IPEndPoint, Socket?>`，返回 null 回退默认；对齐 Kestrel）
`ShutdownTimeout`(10 s)。

`NanoHttpLimits`（默认值对齐 Kestrel 文档 §6.3）：

| 限额 | 默认值 | 超限行为 |
|---|---:|---|
| `MaxConcurrentConnections` | 1024 | 新连接直接关闭 |
| `MaxRequestLineSize` | 8 KB | 414 |
| `MaxRequestHeadersTotalSize` | 32 KB | 431 |
| `MaxRequestHeaderCount` | 100 | 431 |
| `MaxRequestBodySize` | 30 MB | 413 |
| `RequestHeadersTimeout` | 30 s | 408 |
| `KeepAliveTimeout` | 130 s | 静默关闭 |
| `RequestBodyTimeout` | 60 s | 408 + 断开 |
| `MinRequestBodyDataRateBytesPerSecond` | 240 B/s（宽限 5 s） | 408 |
| `ReadBufferSize` | 4096 | — |
| `MaxDrainBytes` | 64 KB | 超限直接断开（防走私） |
| `AddServerHeader` / `ServerHeader` | true / `"NanoHttp"` | — |

`NanoListenOptions.UseHttps(cert)` / `UseHttps(cert, o => { SslProtocols; ClientCertificateRequired; })`；
ALPN 固定只宣告 `http/1.1`。

### `NanoHeaderCollection` 与 `ContentTypes`

- `NanoHeaderCollection`：大小写不敏感，保持注册顺序；`Set` / `Add` / `GetValues` / `Remove` /
  `TryGetValue` / `Contains` / `Clear` / `EnumerateAll` / `GetEnumeratorFast`；索引器对同名多值以 `", "` 连接。
- `ContentTypes`：`Json` / `Xml` / `Plain` / `Html` / `FormUrlEncoded` / `MultipartFormData` /
  `OctetStream` / `EventStream` 常量，`Get(ext)` 查跨平台 MIME 表。

---

## 支持的 HTTP/1.1 行为

| 项 | 状态 |
|---|---|
| keep-alive（1.1 默认；1.0 需显式） | ✅ |
| Content-Length 请求体 | ✅ |
| Transfer-Encoding: chunked 请求体 | ✅ |
| 100-continue（`Expect` 头） | ✅ |
| pipelining（同连接按序处理） | ✅ |
| HEAD / 204 / 304 无响应体 | ✅ |
| 响应自动定长或 chunked（未知长度） | ✅ |
| HTTPS（`SslStream`，ALPN `http/1.1`） | ✅ |
| WebSocket 升级（RFC 6455） | ✅ |
| 优雅停机（等 drainTimeout 再强关） | ✅ |
| 未读完请求体自动排空（防走私） | ✅ |
| 非法请求拒绝（400/408/413/414/431/505） | ✅ |

**解析安全**（同源 Kestrel v10.0.0）：请求线/头校验、CL/TE 冲突判定、obs-fold 拒绝、
chunked 畸形拒绝；Host 必须唯一且合法；TE 最终编码必须 chunked；路径解码与点段折叠在解析层完成。

---

## 性能

测试环境：Apple M1 Pro（10 核）、macOS 15.7.9、.NET 10、NativeAOT、`hey`、回环。
完整方法与各轮数据见 `docs/PERFORMANCE.md`（随包附带）。

**吞吐**（`./tools/bench.sh 5000 100 5`，关访问日志）：`GET /api/health` **90k req/s**、
静态 47k、JWT 85k、DI 86k、404 25k、无 keepalive 25k。

**每请求分配**（`tools/alloc-probe`，第四轮优化后）：

| 场景 | 优化前 | 现在 |
|---|---:|---:|
| 仅 `Host` 头 | 2,854 B | **1 B** |
| 4 个头 + JSON 正文 | 3,278 B | **256 B** |
| 20 个头 | 8,813 B | **1,281 B** |

**长时稳定性**（10 分钟 soak、100 并发、约 76 M 请求）：吞吐中位 **126.9k req/s**（波动 2.3%）、
p99 2.2 ms、零错误；workingSet **30 MB 封顶**无增长、gen2 每 40 秒一次、GC 暂停占 0.91% 墙钟。

**JIT vs AOT**：AOT 高约 +9%（72.4k vs 66.3k `/api/health`）。**延迟**：P50 0.6 ms / P99 2.0 ms。

---

## NativeAOT

```bash
dotnet publish -c Release -r osx-arm64 -p:PublishAot=true
```

`IsAotCompatible=true` + `IsTrimmable=true`，全库无反射、无 `System.Text.Json` 依赖，
发布零 IL 警告。JSON 序列化由使用方用 `JsonSerializerContext` 源生成完成。

---

## 边界（有意不做）

- 不做 HTTP/2、HTTP/3、`CONNECT` 隧道。
- 不做路由、静态文件、鉴权、CORS、限流、DI —— 这些在 `NanoHttp.Server`。
- 不做访问日志缓冲（`ILogger` provider 的责任）。
- 静态文件未做 sendfile / 元数据缓存（元数据缓存会引出 ETag 陈旧问题）。

## 相关包

| 包 | 说明 |
|---|---|
| `NanoHttp.Server` | 路由 / 中间件 / 静态文件 / JWT / CORS / 限流 / SSRF / WebSocket / DI / 通用主机 |
| `NanoHttp.Mcp` | MCP（Model Context Protocol）服务端：JSON-RPC 2.0、tools/resources/prompts、stdio + Streamable HTTP |
| `NanoHttp.OpcUa` | OPC UA 服务端：UA-TCP 二进制协议、点位注册与更新、外部读写与订阅 |

## 许可

MIT。移植自 .NET Foundation 的文件保留原版权头，详见 `NOTICE`。
