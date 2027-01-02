# NanoHttp

**面向 NativeAOT 的 .NET 10 服务端库家族**：自建 Socket 传输 + Kestrel 移植的 HTTP/1.1 解析，
零反射、零 ASP.NET Core 依赖。仓库包含四个 NuGet 包，各自有独立 README：

| 包 | 一句话 | 包内 README |
|---|---|---|
| **`NanoHttp`** | HTTP/1.1 协议核心：Socket + Pipelines 传输、Kestrel 移植解析、请求/响应模型、TLS、WebSocket 升级、限额、优雅停机 | [src/NanoHttp/README.md](src/NanoHttp/README.md) |
| **`NanoHttp.Server`** | HTTP 应用服务器：路由、中间件、静态文件、JWT/Token 鉴权、CORS、限流、SSRF、WebSocket Hub、每请求 DI、结构化日志、通用主机 | [src/NanoHttp.Server/README.md](src/NanoHttp.Server/README.md) |
| **`NanoHttp.Mcp`** | MCP（Model Context Protocol）服务端：JSON-RPC 2.0、tools / resources / prompts、stdio + Streamable HTTP、双时代协议 | [src/NanoHttp.Mcp/README.md](src/NanoHttp.Mcp/README.md) |
| **`NanoHttp.OpcUa`** | OPC UA 服务端：UA-TCP 二进制协议、点位注册与更新、外部读写 / 浏览 / 订阅 | [src/NanoHttp.OpcUa/README.md](src/NanoHttp.OpcUa/README.md) |

依赖关系：`NanoHttp.Server` → `NanoHttp`；`NanoHttp.Mcp` → `NanoHttp.Server` → `NanoHttp`；
`NanoHttp.OpcUa` → `NanoHttp`（只用传输钩子与 `ILogger` 抽象，不依赖 HTTP 层）。

---

## 安装

```bash
dotnet add package NanoHttp --version 1.6.0
dotnet add package NanoHttp.Server --version 1.6.0
dotnet add package NanoHttp.Mcp --version 1.6.0
dotnet add package NanoHttp.OpcUa --version 1.6.0
```

**发布状态**：四个包（`NanoHttp` · `NanoHttp.Server` · `NanoHttp.Mcp` · `NanoHttp.OpcUa`）
已发布到 nuget.org：**1.5.0**（tag `v1.5.0`）；1.6.0（issue #1 第 6/7 项）已就绪，待打 tag `v1.6.0`。
变更见 [CHANGELOG.md](CHANGELOG.md)，发布流程见 [docs/PUBLISHING.md](docs/PUBLISHING.md)。

**每个 NuGet 包只附带自己的 README**（`src/<包>/README.md` 打包到包根 `README.md`），
不是仓库根 README——包内文档自成一体：本库描述、详细用法、每个 API 的入参与返回、依赖项、
性能实测、边界说明。包内同时附带 `LICENSE`、`SECURITY.md`、`NOTICE`、`CHANGELOG.md`
与对应的 `docs/*.md`（见下表）。

| 包 | 包内附带文档 |
|---|---|
| `NanoHttp` | `README.md`、`docs/API.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.Server` | `README.md`、`docs/API.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.Mcp` | `README.md`、`docs/API.md`、`docs/MCP.md`、`docs/PERFORMANCE.md` |
| `NanoHttp.OpcUa` | `README.md`、`docs/OpcUa.md` |

---

## 结构

```
nanohttp/
├─ src/NanoHttp/             核心传输与解析（namespace NanoHttp）
│  ├─ README.md              本包 README（打进 NuGet 包）
│  ├─ NanoHttpServer.cs      监听、accept、TLS、优雅停机
│  ├─ NanoHttpOptions.cs     选项；NanoHttpLimits 限额
│  ├─ NanoListenOptions.cs   TLS / SslServerAuthenticationOptions
│  ├─ Http/                  NanoRequest / NanoResponse / NanoHeaderCollection / ContentTypes
│  ├─ Internal/              NanoConnection / RequestBody 解码泵 / 解析回调 / Date 头缓存
│  └─ Parsing/               Kestrel 移植（MIT）：HttpParser、HttpUtilities、异常映射
├─ src/NanoHttp.Server/      NanoHttp.Server（namespace NanoHttp.Server）
│  ├─ README.md              本包 README（打进 NuGet 包）
│  ├─ NanoWebServer.cs       路由 / 中间件 / CORS / 鉴权 / 静态文件 / DI 作用域 / 访问日志
│  ├─ Routing/ Middleware/ Security/ WebSockets/ Logging/ Hosting/ Http/
├─ src/NanoHttp.Mcp/         NanoHttp.Mcp（namespace NanoHttp.Mcp）
│  ├─ README.md              本包 README（打进 NuGet 包）
│  ├─ McpServer.cs           JSON-RPC 分发 / 双时代协议 / tools·resources·prompts
│  ├─ Transport/             McpStdioTransport / McpHttpTransport（Streamable HTTP）
├─ src/NanoHttp.OpcUa/       NanoHttp.OpcUa（namespace NanoHttp.OpcUa）
│  ├─ README.md              本包 README（打进 NuGet 包）
│  ├─ OpcUaServer.cs         监听 / 通道 / 会话 / 点位更新
│  ├─ OpcUaAddressSpace.cs   节点表 / 点位注册 / 浏览
│  ├─ OpcUaSubscriptions.cs  订阅 / 受监视项 / 通知模型
│  ├─ Encoding/              OpcUaBinaryWriter · OpcUaBinaryReader（无反射）
│  ├─ Transport/             UA-TCP 帧头解析
│  ├─ Services/              ServiceDispatcher（Read/Write/Browse/Session/订阅）· 订阅引擎
├─ samples/NanoHttp.Sample/        示例 + 可视化测试台（通用主机模式 + 独立模式）
├─ samples/NanoHttp.Mcp.Sample/    MCP 示例（stdio / --http / --selftest）
├─ samples/NanoHttp.OpcUa.Sample/  OPC UA 示例（--port / --selftest）
├─ samples/NanoHttp.Launcher/     三协议主机：一个 DI 容器 + 一份数据 + HTTP/MCP/OPC UA + 可视化页面（--selftest）
├─ tests/NanoHttp.Tests/           解析器语料 + 真实 socket 端到端测试（137 项）
├─ tests/NanoHttp.Mcp.Tests/       MCP 协议与传输测试（37 项）
├─ tests/NanoHttp.OpcUa.Tests/     OPC UA 编码 / 地址空间 / 协议 / 生产化测试（146 项）
├─ tools/security-test.sh          27 项 HTTP 安全回归脚本
├─ tools/bench.sh                  分路径压测（多轮中位数）
├─ tools/bench-ab.sh               JIT vs NativeAOT 对照
├─ tools/bench-compare.sh          与 NanoServer 同机交替 A/B 压测
├─ tools/alloc-probe/              每请求分配字节数测量
├─ tools/soak.py                   长时稳定性压测（每秒采样内存/GC/线程/CPU）
├─ tools/mcp-security-test.sh      MCP 安全回归（22 项：Origin / 畸形 JSON / 限额 / 会话伪造）
├─ tools/opcua-security-test.sh    OPC UA 安全回归（8 项；--auth 10 项）
├─ tools/opcua-soak.py             OPC UA 长稳压测（读写 + 订阅 + RSS 采样）
├─ docs/DEPLOYMENT.md              生产部署指南（TLS 前置 / 鉴权 / 必改配置 / 检查清单）
├─ docs/API.md                     NanoHttp / NanoHttp.Server API 手册
├─ docs/MCP.md                     NanoHttp.Mcp 手册（协议矩阵 / 双时代 / 传输 / 错误码）
├─ docs/OpcUa.md                   NanoHttp.OpcUa 手册（服务矩阵 / 点位 API / 地址空间 / 生产化）
├─ docs/PERFORMANCE.md             HTTP 侧四轮性能实测与优化依据
├─ CHANGELOG.md                    版本变更记录
├─ SECURITY.md                     安全策略与上游跟踪 SOP
├─ docs/REVIEW-2026-12-15.md       代码审阅报告（1.2.0 按它修复）
└─ docs/PUBLISHING.md              NuGet 受信任发布（OIDC）配置与发布流程
```

---

## 快速开始

### 低层（`NanoHttp`）

```csharp
using NanoHttp;

await using var server = new NanoHttpServer();
server.Handler = (req, res) => res.WriteAsync("hello " + req.Path);
server.Listen(IPAddress.Loopback, 8090);
await server.StartAsync();
```

### 服务端（`NanoHttp.Server`，通用主机模式）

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

### MCP 服务端（`NanoHttp.Mcp`）

```csharp
var mcp = new McpServer(new McpServerInfo("my-server", "1.0.0"));
mcp.AddTool(new McpTool
{
    Name = "echo",
    Description = "回显 text 参数。",
    InputSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
    Handler = ctx => ValueTask.FromResult(McpToolResult.Text(ctx.GetString("text") ?? "")),
});

await new McpStdioTransport(mcp).RunAsync();          // 或 McpHttpTransport.Map(web) 走 POST /mcp
```

### OPC UA 服务端（`NanoHttp.OpcUa`）

```csharp
await using var opc = new OpcUaServer(new OpcUaServerOptions { Port = 4840, ApplicationUri = "urn:myapp:opcua" });

OpcUaNode process = opc.AddressSpace.AddObject("Process");
OpcUaNodeId tempId = OpcUaNodeId.String(1, "Temperature");
opc.AddressSpace.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5,
    writable: false, parent: process.NodeId, id: tempId);
opc.AddressSpace.AddVariable("Pressure", OpcUaBuiltInType.Double, 101.3,
    writable: true, parent: process.NodeId, id: OpcUaNodeId.String(1, "Pressure"));

await opc.StartAsync();
opc.UpdateValue(tempId, 23.7);      // 业务侧更新，外部客户端立刻读到
```

四个包的完整用法、每个 API 的入参与返回、示例与边界见各自的 README。

---

## 各包性能摘要

测量环境：Apple M1 Pro（10 核）、macOS 15.7.9、.NET 10、NativeAOT、`hey`、回环。

| 包 | 关键指标 |
|---|---|
| `NanoHttp` / `NanoHttp.Server` | `/api/health` **90–101k req/s**（关访问日志）；JWT **85–95k**；DI **86–94k**；静态 **45–52k**；404 22–25k；延迟 P50 0.6–0.9 ms / P99 2.0–6.0 ms；每请求分配 仅 Host 头 **1 B**、4 头 + JSON **256 B**、20 头 **1,281 B** |
| `NanoHttp` / `NanoHttp.Server` | 对 NanoServer（HttpListener）同机交替 A/B：health **1.85–1.90x**、JWT **2.08–2.11x**、DI **2.07–2.10x**、静态 **1.74–1.93x** |
| `NanoHttp` / `NanoHttp.Server` | 10 分钟 soak（≈76 M 请求）：吞吐中位 **126.9k req/s**（波动 2.3%）、零错误、workingSet **30 MB 封顶**、gen2 每 40 s 一次、GC 暂停占 0.91% 墙钟 |
| `NanoHttp.Mcp` | AOT 产物 **122 KB**、零 IL 警告；`hey -z 10s -c 50` POST `/mcp` **94,512 req/s** 全 200；32 线程 × 500 次并发 `tools/call` 零错配 |
| `NanoHttp.OpcUa` | 单连接顺序 `Read` **20.9k req/s**（48 µs/req）；10 节点批量 **15.8k req/s = 157.7k values/s**；16 连接 **91.1k req/s**；建连 + 会话 + 激活 + 读 **0.33 ms** |

方法、原始数据与优化依据：
[docs/PERFORMANCE.md](docs/PERFORMANCE.md)（HTTP 侧四轮优化）、
[src/NanoHttp.Mcp/README.md](src/NanoHttp.Mcp/README.md)、
[src/NanoHttp.OpcUa/README.md](src/NanoHttp.OpcUa/README.md)。

---

## 测试与回归

```bash
export DOTNET_CLI_HOME=$PWD/../.dotnet-home        # 本机口径

dotnet build NanoHttp.slnx -c Release
dotnet test tests/NanoHttp.Tests         # 137 项：解析器语料 + 真实 socket 端到端
dotnet test tests/NanoHttp.Mcp.Tests     # 37 项：MCP 协议 / 传输 / 会话 / 错误码
dotnet test tests/NanoHttp.OpcUa.Tests   # 146 项：编码 / 地址空间 / 协议 / 订阅 / 并发

dotnet samples/NanoHttp.Mcp.Sample/bin/Release/net10.0/nanohttp-mcp-sample.dll --selftest    # 21/21
dotnet samples/NanoHttp.OpcUa.Sample/bin/Release/net10.0/nanohttp-opcua-sample.dll --selftest # 20/20

dotnet samples/NanoHttp.Launcher/bin/Release/net10.0/nanohttp-launcher.dll --selftest          # 28/28

# HTTP 安全回归（27 项）+ 协议级自测（14 项）
dotnet samples/NanoHttp.Sample/bin/Release/net10.0/nanohttp-sample.dll &
./tools/security-test.sh 127.0.0.1 8091
curl -sf --max-time 30 http://127.0.0.1:8091/api/protocol/selftest > /tmp/proto.json && python3 tools/proto-check.py /tmp/proto.json
```

覆盖率（`coverlet.collector` + `--collect:"XPlat Code Coverage"`）：`NanoHttp.OpcUa` 行 **90.7%** /
分支 **76.1%**；`NanoHttp.Mcp` 行 **74.8%** / 分支 **66.6%**。

协议级安全回归：`./tools/security-test.sh`（HTTP 27 项）· `./tools/mcp-security-test.sh`（MCP 22 项）·
`./tools/opcua-security-test.sh`（OPC UA 8 项；加 `--auth` 跑生产加固配置 10 项）。
生产部署前置动作见 [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)。

**外部验证**：官方 python `mcp` SDK 1.26.0 与 2.3.0（stdio 与 Streamable HTTP 两条传输）、
**asyncua 2.2.0**（OPC UA：握手 / 浏览 / 读写 / 批量读 / TranslateBrowsePaths / 订阅 / 150 KB 分块）。
HTTP 侧另有 27 项断言的安全回归脚本与 48 项浏览器测试台自测。

---

## 示例与测试台

`samples/NanoHttp.Sample` 是完整能力测试台，浏览器打开 `http://127.0.0.1:8091/` 后：

- 10 个分区：鉴权、健康与运行时、任务、文件、实时流、Cookie/上游/静态文件、DI 与后台任务、
  日志、服务端推送、全量自测、协议级自测。
- **全量自测 48 项**：30 条 HTTP 端点用例（含 401/404/405/400 失败路径）+ 1 条 WebSocket 回声
  + 14 条协议级（裸 socket）用例。
- **协议级自测 14 项**：`/api/protocol/selftest` 用裸 socket 回打本机端口，验证缺少/重复/非法 Host、
  HTTP/2.0 版本、非法/重复 Content-Length、Transfer-Encoding 非 chunked、obs-fold、TLS 握手打明文、
  超长请求行（414）、超大头总量（431）、HTTP/1.0 无 Host 放行、自定义方法 405。
- 后台任务（`/api/jobs`，`BackgroundService`）、服务端定时推送（`/ws` + `/api/push/*`）、
  DI 三种生命周期探测（`/api/di`）、日志配置自检（`/api/logs/info`）。

```bash
dotnet run --project samples/NanoHttp.Sample                       # 通用主机模式（8091）
dotnet run --project samples/NanoHttp.Sample -- --standalone

dotnet run --project samples/NanoHttp.Mcp.Sample                    # stdio
dotnet run --project samples/NanoHttp.Mcp.Sample -- --http 8092     # Streamable HTTP
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --port 4840   # OPC UA
dotnet run --project samples/NanoHttp.Launcher                      # 三协议主机（HTTP 8095 含 /mcp 与可视化页面 + OPC UA 4841）
```

命令行安全回归：`./tools/security-test.sh 127.0.0.1 8091`（27 项）。

---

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
- `UseCors()` 默认回显同源并拒绝 `Origin: null`；`AccessLog.IncludeQueryString` 默认 false（避免 token 落日志）。
- OPC UA 侧：Read/Write/Browse/订阅强制会话校验、TokenId 校验、解码容错、限额与超时回收
  （详见 [src/NanoHttp.OpcUa/README.md](src/NanoHttp.OpcUa/README.md)「生产化保证」）。

---

## NativeAOT

四个包均 `IsAotCompatible=true` + `IsTrimmable=true`，全库无反射：

- HTTP：JSON 由使用方用 `JsonSerializerContext` 源生成（示例 `SampleJson.cs`）。
- MCP：全手写 `Utf8JsonWriter` / `JsonDocument`，无 `JsonSerializer` 反射路径。
- OPC UA：手写 UA-TCP 二进制编解码，无任何序列化框架。

```bash
dotnet publish -c Release -r osx-arm64 -p:PublishAot=true
```

三个示例工程的 AOT 发布均**零 IL 警告**（`NanoHttp.Sample`、`NanoHttp.Mcp.Sample`、`NanoHttp.OpcUa.Sample`）。
AOT vs JIT：`/api/health` 约 **+9%**。

---

## 许可

MIT。移植文件保留 .NET Foundation MIT 版权头，详见 `NOTICE`。
