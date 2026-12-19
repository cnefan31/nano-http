# NanoHttp

零依赖的 HTTP/1.1 服务器库，面向 NativeAOT。

- **`NanoHttp`**（核心）：TCP Socket 传输 + `System.IO.Pipelines` 读泵 + Kestrel 移植的 HTTP/1.1 解析器。
  不依赖 ASP.NET Core，不依赖 `HttpListener`。
- **`NanoHttp.Server`**（服务端）：对外功能与 NanoServer 对齐 —— 路由、中间件管线、静态文件、JWT/Token 鉴权、
  CORS、限流、SSRF 防护、WebSocket Hub、每请求 DI 作用域、`ILogger` 结构化日志、通用主机集成。
- **`NanoHttp.Mcp`**（MCP 服务端）：Model Context Protocol 服务端库 —— JSON-RPC 2.0 分发、
  tools / resources / prompts 注册、stdio 与 Streamable HTTP 传输、双时代协议
  （握手 `2024-11-05`…`2025-11-25` + 无状态信封 `2026-07-28`），零反射、NativeAOT。
- **`NanoHttp.OpcUa`**（OPC UA 服务端）：UA-TCP 二进制协议（SecurityPolicy None），
  点位注册 / 数据更新 / 外部读写与浏览（GetEndpoints · CreateSession · ActivateSession ·
  Read · Write · Browse · TranslateBrowsePathsToNodeIds），零反射、NativeAOT。

## 安装

```bash
dotnet add package NanoHttp.Server
dotnet add package NanoHttp
dotnet add package NanoHttp.Mcp
dotnet add package NanoHttp.OpcUa
```

`NanoHttp`、`NanoHttp.Server`、`NanoHttp.Mcp` 已发布到 nuget.org（当前已发布 1.3.0）；
`NanoHttp.OpcUa` 与上述三个包的 1.4.1 已就绪，待打 tag 发布（变更见 [CHANGELOG.md](CHANGELOG.md)）。

## 结构

```
nanohttp/
├─ src/NanoHttp/             核心传输与解析（namespace NanoHttp）
│  ├─ NanoHttpServer.cs      监听、accept、TLS、优雅停机
│  ├─ NanoHttpOptions.cs     选项；NanoHttpLimits 限额
│  ├─ NanoListenOptions.cs   TLS / SslServerAuthenticationOptions
│  ├─ Http/                  NanoRequest / NanoResponse / NanoHeaderCollection / ContentTypes
│  ├─ Internal/              NanoConnection / RequestBody 解码泵 / 解析回调 / Date 头缓存
│  └─ Parsing/               Kestrel 移植（MIT）：HttpParser、HttpUtilities、异常映射
├─ src/NanoHttp.Server/      NanoHttp.Server（namespace NanoHttp.Server）
│  ├─ NanoWebServer.cs       路由 / 中间件 / CORS / 鉴权 / 静态文件 / DI 作用域 / 访问日志
│  ├─ Routing/ Middleware/ Security/ WebSockets/ Logging/ Hosting/ Http/
├─ src/NanoHttp.Mcp/         NanoHttp.Mcp（namespace NanoHttp.Mcp）
│  ├─ McpServer.cs           JSON-RPC 分发 / 双时代协议 / tools·resources·prompts
│  ├─ Transport/             McpStdioTransport / McpHttpTransport（Streamable HTTP）
├─ src/NanoHttp.OpcUa/       NanoHttp.OpcUa（namespace NanoHttp.OpcUa）
│  ├─ OpcUaServer.cs         监听 / 通道 / 会话 / 点位更新
│  ├─ OpcUaAddressSpace.cs   节点表 / 点位注册 / 浏览
│  ├─ Encoding/              OpcUaBinaryWriter · OpcUaBinaryReader（无反射）
│  ├─ Transport/             UA-TCP 帧头与错误帧
│  ├─ Services/              ServiceDispatcher（Read/Write/Browse/Session/Discovery）
├─ samples/NanoHttp.Sample/  示例 + 可视化测试台（通用主机模式 + 独立模式）
├─ samples/NanoHttp.Mcp.Sample/  MCP 示例（stdio / --http / --selftest）
├─ samples/NanoHttp.OpcUa.Sample/ OPC UA 示例（--port / --selftest）
├─ tests/NanoHttp.Tests/     解析器语料 + 真实 socket 端到端测试
├─ tests/NanoHttp.Mcp.Tests/ MCP 协议与传输测试（22 项）
├─ tests/NanoHttp.OpcUa.Tests/ OPC UA 编码 / 地址空间 / 协议端到端测试（70 项）
├─ tools/security-test.sh    25 项安全回归脚本
├─ tools/bench.sh            分路径压测（多轮中位数）
├─ tools/bench-ab.sh         JIT vs NativeAOT 对照
├─ tools/bench-compare.sh    与 NanoServer 同机交替 A/B 压测
├─ tools/alloc-probe/        每请求分配字节数测量
├─ tools/soak.py             长时稳定性压测（每秒采样内存/GC/线程/CPU）
├─ docs/API.md               API 手册（含与 NanoServer 差异表）
├─ docs/MCP.md               NanoHttp.Mcp 手册（协议矩阵 / 双时代 / 传输 / 错误码）
├─ docs/OpcUa.md             NanoHttp.OpcUa 手册（服务矩阵 / 点位 API / 地址空间 / 选项）
├─ docs/PERFORMANCE.md       四轮性能实测与优化依据
├─ CHANGELOG.md              版本变更记录
├─ SECURITY.md               安全策略与上游跟踪 SOP
├─ docs/REVIEW-2026-12-15.md 代码审阅报告（1.2.0 按它修复）
└─ docs/PUBLISHING.md        NuGet 受信任发布（OIDC）配置与发布流程
```

## 快速开始

### 低层（NanoHttp）

```csharp
using NanoHttp;
using NanoHttp.Http;

await using var server = new NanoHttpServer();
server.Handler = (req, res) => res.WriteAsync("hello " + req.Path);
server.Listen(IPAddress.Loopback, 8090);
await server.StartAsync();
```

### 服务端（NanoHttp.Server）

```csharp
builder.Services.AddNanoServer(o =>
{
    o.Host = "127.0.0.1";
    o.Port = 8090;
    o.JwtSecret = "secret";
    o.EnableWebSocket = true;
    o.StaticFilePrefix = "/";
    o.StaticFileRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    o.AnonymousPaths.Add("/api/health");
}, server =>
{
    server.MapGet("/api/health", (req, res) => res.WriteAsync("ok"));
});
```

独立模式（不用通用主机）：

```csharp
await using var server = new NanoWebServer();
server.EnableWebSocket = true;
server.UseJwtAuth("secret");
server.AllowAnonymous("/api/health");
server.MapGet("/api/health", (req, res) => res.WriteAsync("ok"));
server.Listen("127.0.0.1", 8090);
await server.StartAsync();
```

## 示例与测试台

`samples/NanoHttp.Sample` 是一个完整能力测试台，浏览器打开 `http://127.0.0.1:8091/` 后：

- 10 个分区：鉴权、健康与运行时、任务、文件、实时流、Cookie/上游/静态文件、DI 与后台任务、日志、服务端推送、全量自测、协议级自测。
- **全量自测 48 项**：30 条 HTTP 端点用例（含 401/404/405/400 失败路径）+ 1 条 WebSocket 回声 + 14 条协议级（裸 socket）用例。
- **协议级自测 14 项**：`/api/protocol/selftest` 用裸 socket 回打本机端口，验证缺少/重复/非法 Host、
  HTTP/2.0 版本、非法/重复 Content-Length、Transfer-Encoding 非 chunked、obs-fold、TLS 握手打明文、
  超长请求行（414）、超大头总量（431）、HTTP/1.0 无 Host 放行、自定义方法 405。
- 后台任务（`/api/jobs`，`BackgroundService`）、服务端定时推送（`/ws` + `/api/push/*`）、
  DI 三种生命周期探测（`/api/di`）、日志配置自检（`/api/logs/info`）。

启动：

```bash
dotnet run --project samples/NanoHttp.Sample            # 通用主机模式
dotnet run --project samples/NanoHttp.Sample -- --standalone
```

命令行安全回归：`./tools/security-test.sh 127.0.0.1 8091 nanohttp-sample-secret`（25 项）。

## 支持的 HTTP/1.1 行为

| 项 | 状态 |
|---|---|
| keep-alive（HTTP/1.1 默认；1.0 需显式） | ✅ |
| Content-Length 请求体 | ✅ |
| Transfer-Encoding: chunked 请求体 | ✅ |
| 100-continue（Expect 头） | ✅ |
| pipelining（同连接按序处理） | ✅ |
| HEAD / 204 / 304 无响应体 | ✅ |
| 响应自动定长或 chunked（未知长度） | ✅ |
| HTTPS（SslStream，ALPN http/1.1） | ✅ |
| WebSocket 升级（RFC 6455，BCL WebSocket） | ✅ |
| 优雅停机（等 drainTimeout，再强关） | ✅ |
| 请求体未读完自动排空（防走私） | ✅ |
| 非法请求拒绝（400/408/413/414/431/505） | ✅ |

## 默认限额（`NanoHttpLimits`，对齐 Kestrel 文档 §6.3）

| 项 | 默认值 |
|---|---|
| MaxConcurrentConnections | 1024 |
| MaxRequestLineSize | 8 KB |
| MaxRequestHeadersTotalSize | 32 KB |
| MaxRequestHeaderCount | 100 |
| MaxRequestBodySize | 30 MB |
| RequestHeadersTimeout | 30 s |
| KeepAliveTimeout | 130 s |
| RequestBodyTimeout | 60 s |
| MinRequestBodyDataRateBytesPerSecond | 240 B/s（宽限 5 s） |
| MaxDrainBytes | 64 KB |
| AddServerHeader / ServerHeader | true / "NanoHttp" |

## 安全设计

- 解析层移植 Kestrel v10.0.0：请求线/头校验、CL/TE 冲突判定、obs-fold 拒绝、chunked 畸形拒绝均同源。
- Host 头必须唯一且语法合法（HTTP/1.1 缺失回 400；多个回 400）。
- Transfer-Encoding 最终编码必须是 chunked，否则 400；TE 与 CL 同时存在时以 TE 为准。
- `Expect: 100-continue` 只在首次读请求体时写出。
- 路径解码 + 点段折叠在解析层完成，静态文件再做 `GetFullPath` + 根目录前缀校验。
- 未读完的请求体自动排空（上限 `MaxDrainBytes`），超限直接关连接（防走私）。
- 响应头管理字段（Content-Length / Transfer-Encoding / Connection / Date / Server）由连接层统一写出。

## NativeAOT

`IsAotCompatible=true` + `IsTrimmable=true`；全库无反射。
示例使用 `JsonSerializerContext` 源生成 JSON（`SampleJson.cs`）。
`dotnet publish -c Release -r osx-arm64 -p:PublishAot=true` 零 IL 警告。

实测（osx-arm64，100 并发 / 5 万请求 / GET /api/health）：约 95k req/s。

## 性能

实测数据与对比见 [docs/PERFORMANCE.md](docs/PERFORMANCE.md)。
摘要（Apple M1 Pro、macOS、NativeAOT、2000 请求 / 并发 50 / 3 轮中位数）：

| 路径 | NanoHttp（默认日志） | NanoHttp（关访问日志） |
|---|---:|---:|
| `GET /api/health` | 66.7k req/s | 65.1k req/s |
| `GET /tiny.txt` | 18.7k | 39.8k |
| `GET /api/me`（JWT） | 20.2k | 66.9k |
| `GET /api/di`（DI 作用域） | 21.5k | 65.3k |
| `GET /404` | 12.3k | 21.8k |
| `health` 无 keepalive | 22.5k | 22.3k |

同机交替 A/B（20000 请求 / 并发 100，两套 AOT 产物交替压测，7 轮中位数）：

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 50.7k | **96.6k** | **1.90x** |
| `GET /tiny.txt` | 23.4k | **45.3k** | **1.93x** |
| `GET /api/me`（JWT） | 42.8k | **90.5k** | **2.11x** |
| `GET /api/di` | 43.6k | **91.6k** | **2.10x** |
| `GET` 404 | 18.6k | 21.7k | 1.17x |
| `health` 无 keepalive | 19.3k | 20.7k | 1.07x |

（上表为双方都关访问日志；都开默认日志时为 health 1.89x、static 1.09x、JWT 1.23x、DI 1.22x。）
优化前同口径为 health 1.59x。

每请求分配（GC 压力的直接指标，`tools/alloc-probe`）：仅 Host 头 2,854 → **1 B**，
4 个头 + JSON 正文 3,278 → **256 B**，20 个头 8,813 → **1,281 B**（累计 -99% ~ -92%）。
同机对照最新 .NET 10 Kestrel：吞吐已持平或略高（health 83–92k vs 68–72k，静态 44.4k vs 43.9k），
每请求分配仍差 288 B（Kestrel 用惰性头值视图，其 `Headers[name]` 为 `StringValues`）。
优化项与否决项见 [docs/PERFORMANCE.md](docs/PERFORMANCE.md) 第 7、8、9 节。

长时稳定性（10 分钟 soak，100 并发，约 76 M 请求）：吞吐中位 126.9k req/s、波动 2.3%、
p99 2.2 ms、零错误；workingSet 30 MB 封顶无增长、GC 堆每 2 分钟段中位一致（6.5 MB）、
gen2 每 40 秒一次、GC 暂停占 0.91% 墙钟、CPU 中位 368%（约 3.7 / 10 核）。详见
[docs/PERFORMANCE.md](docs/PERFORMANCE.md) 第 4 节。

## 许可

移植文件保留 .NET Foundation MIT 版权头，详见 `NOTICE`。
