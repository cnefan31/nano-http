# NanoHttp.Mcp

**基于 NanoHttp 的 MCP（Model Context Protocol）服务端库**。零反射、NativeAOT 友好。
同时支持 **stdio** 与 **Streamable HTTP** 两条标准传输，以及 **握手时代**
（`initialize`，`2024-11-05` … `2025-11-25`）与 **无状态信封时代**（`_meta` 每请求携带，`2026-07-28`）
两代协议。

写一个 MCP 服务端只需要：`new McpServer(...)` → `AddTool` / `AddResource` / `AddPrompt` →
`new McpStdioTransport(server).RunAsync()` 或 `new McpHttpTransport(server).Map(web)`。

---

## 安装与依赖

```bash
dotnet add package NanoHttp.Mcp --version 1.4.3
```

| 依赖 | 版本 | 用途 |
|---|---|---|
| `NanoHttp.Server` | 1.4.3（传递） | `McpHttpTransport` 需要 `NanoWebServer` 的 HTTP 端点 |
| `NanoHttp` | 1.4.3（传递） | 传输层 |
| .NET | net10.0 | 唯一 TFM |

包内附带 `LICENSE`、`NOTICE`、`SECURITY.md`、`CHANGELOG.md`、`docs/API.md`、`docs/MCP.md`、`docs/PERFORMANCE.md`。

---

## 30 秒上手

```csharp
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;

var server = new McpServer(new McpServerInfo("my-server", "1.0.0")
{
    Title = "我的 MCP 服务端",
    Description = "示例",
});

server.AddTool(new McpTool
{
    Name = "echo",
    Description = "回显 text 参数。",
    InputSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
    ReadOnlyHint = true,
    Handler = ctx => ValueTask.FromResult(McpToolResult.Text(ctx.GetString("text") ?? "")),
});

// 方式一：stdio（MCP 客户端把进程当子进程拉起）
await new McpStdioTransport(server).RunAsync();

// 方式二：Streamable HTTP（单端点 POST /mcp）
// var web = new NanoWebServer();
// new McpHttpTransport(server, new McpHttpOptions { Path = "/mcp" }).Map(web);
// web.Listen("127.0.0.1", 8092);
// await web.StartAsync();
```

---

## 能力矩阵

| MCP 方法 | 支持 | 说明 |
|---|---|---|
| `initialize` / `notifications/initialized` | ✅ | 握手时代；协商版本（`2024-11-05`…`2025-11-25`） |
| `server/discover` | ✅ | 2026-07-28；返回 `supportedVersions` / `capabilities` / `serverInfo` / `ttlMs` / `cacheScope` |
| `ping` | ✅ | 握手时代；返回 `{}` |
| `tools/list` · `tools/call` | ✅ | `title` / `annotations` / `outputSchema` / `structuredContent` / `isError`，支持分页 |
| `resources/list` · `resources/read` | ✅ | 文本与 base64 二进制；资源模板；支持分页 |
| `resources/templates/list` | ✅ | RFC 6570 子集：`{var}` / `{+var}` / `{#var}` |
| `resources/subscribe` · `unsubscribe` | ✅ | 握手时代；会话级记录 |
| `prompts/list` · `prompts/get` | ✅ | 必填参数校验、多消息、内容块 |
| `logging/setLevel` | ✅ | 握手时代；阈值控制 `notifications/message` |
| `notifications/progress` | ✅ | 仅当请求带 `_meta.progressToken` 时发送 |
| `subscriptions/listen` | ✅ | 2026-07-28 长连接订阅流（HTTP SSE），过滤器 + ack + 优雅结束 |
| 服务端主动通知 | ✅ | `tools/list_changed`、`prompts/list_changed`、`resources/list_changed`、`resources/updated` |
| 取消 | ✅ | 连接断开 / 取消令牌 → `OperationCanceledException`，不再回响应 |

**错误码按时代区分**：资源不存在在握手时代 `-32002`、2026-07-28 起 `-32602`；另有 `-32020`/`-32021`/`-32022`。

---

## `McpServer` API

| 成员 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `McpServer(McpServerInfo serverInfo)` | 名字 + 版本（+ `Title` / `Description`） | — | 构造 |
| `AddTool(McpTool tool)` | 工具定义 | `McpServer` | 注册工具（链式） |
| `AddResource(McpResource resource, McpResourceHandler handler)` | 资源 + 处理器 | `McpServer` | 静态 URI 资源 |
| `AddResourceTemplate(McpResourceTemplate template)` | URI 模板（带 `Handler`） | `McpServer` | `{var}` 模式 |
| `AddPrompt(McpPrompt prompt)` | 提示词 + 参数 + 处理器 | `McpServer` | |
| `HandleAsync(JsonElement root, McpRequestOptions options)` | 一条 JSON-RPC | `ValueTask<McpRawResponse>` | 传输无关的分发入口 |
| `NotifyAsync(McpNotificationKind kind, CancellationToken ct = default)` | | `ValueTask` | 广播列表变化通知 |
| `NotifyResourceUpdatedAsync(string uri, CancellationToken ct = default)` | | `ValueTask` | 资源更新通知 |
| `BroadcastAsync(string notificationJson)` | 原始 JSON | `ValueTask` | 广播任意通知 |
| `AddNotificationSink(Func<string, ValueTask>)` | | `IDisposable` | 自定义通知出口（订阅流等） |
| `RegisterSubscription(McpSubscription)` | | `void` | 注册 `subscriptions/listen` 流 |
| `AddProgressNotification(idRaw, progress, total?, message?)` | | `void` | 请求级进度通知 |
| `AddLogNotification(level, logger, data?)` | | `void` | 请求级日志通知 |
| `TakeNotifications()` | | `IReadOnlyList<string>` | 取走本次请求产生的通知 |

配置属性：`Instructions`、`PageSize`、`CacheTtlMs`、`CacheScope`（默认 `"private"`）、
`EmitCacheHints`（默认 true）、`ToolsListChanged`、`ResourcesListChanged`、`ResourcesSubscribe`、
`PromptsListChanged`、`Logging`（默认 true）。

### `McpTool` 与 `McpToolResult`

```csharp
new McpTool
{
    Name = "sum",                     // 必填
    Title = "求和",
    Description = "两数相加",
    InputSchemaJson = """{"type":"object","properties":{"a":{"type":"number"},"b":{"type":"number"}},"required":["a","b"]}""",
    OutputSchemaJson = null,          // 可选
    ReadOnlyHint = true, DestructiveHint = null, IdempotentHint = null, OpenWorldHint = null,
    Handler = ctx => ValueTask.FromResult(
        McpToolResult.Text($"{ctx.GetNumber("a") + ctx.GetNumber("b")}")),
}
```

`McpToolContext`：`Arguments`（`JsonElement`）、`CancellationToken`、`ProtocolVersion`、
`ClientInfo`、`ToolName`、`Progress`（`(progress, total?, message?, ct) => ValueTask`）、
`Log`；便捷读取 `GetString(name)` / `GetNumber(name)` / `GetBool(name)`。

`McpToolResult`：`Content`（`IReadOnlyList<McpContent>`）、`StructuredContentJson`、`IsError`；
工厂：`Text(text, isError?)`、`Structured(json, text?, isError?)`、`Error(message)`、`FromContent(params ...)`。

`McpContent` 工厂：`FromText`、`FromImage(base64, mime)`、`FromAudio(base64, mime)`、
`FromResourceLink(uri, name, description?, mimeType?)`、`FromEmbeddedTextResource(uri, text, mime?)`、
`FromEmbeddedBlobResource(uri, base64, mime?)`。

### `McpResource` / `McpResourceTemplate` / `McpPrompt`

| 类型 | 关键字段 |
|---|---|
| `McpResource` | `Uri`、`Name`（必填）、`Title`、`Description`、`MimeType`、`Size` |
| `McpResourceHandler` | `(string uri, CancellationToken) => ValueTask<McpResourceContent>` |
| `McpResourceContent` | `Uri`、`MimeType`、`Text` / `BlobBase64`；工厂 `FromText` / `FromBytes` / `FromBase64` |
| `McpResourceTemplate` | `UriTemplate`、`Name`、`Title`、`Description`、`MimeType`、`Handler` |
| `McpPrompt` | `Name`、`Title`、`Description`、`Arguments`、`Handler` |
| `McpPromptArgument` | `Name`、`Title`、`Description`、`Required` |
| `McpPromptMessage` | `Role`（默认 `"user"`）、`Content`；工厂 `Text(role, text)` |
| `McpPromptResult` | `Description`、`Messages`；工厂 `FromUserText(text, description?)` |
| `McpArgumentExtensions.ToStringDictionary(JsonElement)` | 把参数对象摊平为 `Dictionary<string,string>` |

### 日志级别与通知

- `McpLogLevel`：`Debug` / `Info` / `Notice` / `Warning` / `Error` / `Critical` / `Alert` / `Emergency`；
  `McpLogLevels.ToProtocol(level)` / `TryParse(name)` / `ShouldSend(level, threshold)`。
- `McpNotificationKind` + `McpNotifications.Build(kind, subscriptionIdRaw?, uri?)`、
  `Acknowledged(...)`、`GracefulEnd(idRaw, subscriptionIdRaw)`。

---

## 传输

### `McpStdioTransport`

```csharp
new McpStdioTransport(server)                              // 用 Console stdin/stdout
new McpStdioTransport(server, input, output, logWriter)     // 自定义流（测试用）
await transport.RunAsync(cancellationToken);
```

换行分隔的 JSON 消息；日志与诊断走 `stderr`（`logWriter`），不污染协议流。
`MaxMessageBytes` 默认 16 MB；`LogExceptions` 默认 true。

### `McpHttpTransport`（Streamable HTTP）

```csharp
var transport = new McpHttpTransport(server, new McpHttpOptions
{
    Path = "/mcp",
    EnableSessions = true,            // 握手时代会话（Mcp-Session-Id）
    RequireSessionId = false,
    SessionIdleTimeout = TimeSpan.FromMinutes(30),
    MaxSessions = 1024,               // 会话表上限（EnableSessions 时）：满则先清过期，再淘汰最久未用
    MaxRequestBodyBytes = 4 * 1024 * 1024,
    AlwaysSse = false,                // 无通知回 application/json，有通知/订阅流回 SSE
    EnableSubscriptions = true,       // subscriptions/listen 长连接流
    EnableDelete = true,              // DELETE 结束会话
    AllowedOrigins = null,            // null = 只接受无 Origin 或同源回环；["*"] 关闭检查（不安全）
});
transport.Map(web);   // 挂到 NanoWebServer
```

| 方法 | 行为 |
|---|---|
| `POST /mcp` | JSON-RPC 请求；有通知或 `AlwaysSse` 时回 `text/event-stream`（带 `X-Accel-Buffering: no`） |
| `GET /mcp` | SSE 通知流（`subscriptions/listen` 长连接也走这里） |
| `DELETE /mcp` | 客户端显式结束会话（`EnableDelete`） |

2026-07-28 需要三个请求头：`MCP-Protocol-Version`、`Mcp-Method`、`Mcp-Name`（由传输校验，
体现在 `McpRequestOptions.ValidateHeaders`）。`Mcp-Session-Id` 用 CSPRNG 16 字节 hex 签发；
会话表有上限（`MaxSessions`，默认 1024，满则淘汰最久未用）——否则反复 `initialize` 就能堆内存。

---

## `McpSessionState` / `McpRequestOptions` / `McpRawResponse`

- `McpSessionState`：`NegotiatedVersion`、`LogLevel`、`ResourceSubscriptions`、`ClientInfo`、`ClientCapabilities`。
  stdio 用单例，HTTP 用会话表（`EnableSessions`）。
- `McpRequestOptions`（传输层 → 分发的上下文）：`ProtocolVersionHeader`、`MethodHeader`、`NameHeader`、
  `ValidateHeaders`、`Session`、`CancellationToken`。
- `McpRawResponse`：`IsEmpty`（通知/响应类输入 → HTTP 202）、`Body`、`HttpStatus`、`Notifications`、
  `Subscription`、`IsInitialize`。

---

## 双时代协议

### 握手时代（`2024-11-05` … `2025-11-25`）

客户端 `initialize` 协商版本 → `notifications/initialized` → 发请求。协商结果存在
`McpSessionState`（stdio 单例；HTTP 用 `Mcp-Session-Id` 会话表）。
`ping` / `logging/setLevel` / `resources/subscribe` 只在此时代有效。

### 无状态信封时代（`2026-07-28`）

每个请求的 `params._meta` 带 `io.modelcontextprotocol/protocolVersion` 与 `clientCapabilities`；
HTTP 还要 `MCP-Protocol-Version` / `Mcp-Method` / `Mcp-Name` 三头；`server/discover` 必实现；
结果带 `resultType`，可缓存结果带 `ttlMs` + `cacheScope`；`GET` 流与 `resources/subscribe`
被 `subscriptions/listen` 取代。

---

## 性能与外部验证

- AOT 发布（`-r osx-arm64`）**零 IL 警告**，产物 **122 KB**，`--selftest` 21/21。
- **32 线程 × 500 次并发 `tools/call` 零错配**（请求/响应配对正确）。
- `hey -z 10s -c 50` POST `/mcp`：**94,512 req/s**，全部 200。
- 官方 python `mcp` SDK **1.26.0** 实测：stdio 与 Streamable HTTP 的
  `initialize` / `tools` / `resources` / `prompts` / `templates` 全通。
- 官方 python `mcp` SDK **2.3.0** 实测：`server/discover` → 2026-07-28 无状态信封 →
  `tools/call` 全通（stdio 与 HTTP 两条传输）。

> 本包没有独立 HTTP 层的性能报告：HTTP 传输跑在 `NanoHttp.Server` 上，其吞吐/分配/延迟数据见
> `docs/PERFORMANCE.md`（随包附带）。MCP 层的开销只有 JSON-RPC 编解码（全手写 `Utf8JsonWriter`，无反射）。

---

## 示例与测试

```bash
dotnet run --project samples/NanoHttp.Mcp.Sample              # stdio（默认）
dotnet run --project samples/NanoHttp.Mcp.Sample -- --http 8092   # Streamable HTTP：POST /mcp
dotnet run --project samples/NanoHttp.Mcp.Sample -- --selftest    # 21 项自测
dotnet test tests/NanoHttp.Mcp.Tests                          # 37 项
```

覆盖率（`coverlet.collector` + `--collect:"XPlat Code Coverage"`）：行 **74.8%** / 分支 **66.6%**。
协议级安全回归：`./tools/mcp-security-test.sh 127.0.0.1 8092`（22 项：Origin 校验、Accept 协商、
畸形 JSON-RPC、4 MB 请求体上限、会话伪造、信封时代头校验、路径穿越）。

---

## 边界（有意不做）

- 不做客户端侧能力（sampling / elicitation / roots 服务端发起）——2026-07-28 已改 MRTR
  （`input_required`），本库暂未实现 `InputRequiredResult` 生成器。
- 不做 OAuth 授权服务器（`McpHttpTransport` 只做 Origin 校验；鉴权交 `NanoHttp.Server` 中间件）。
- 不做 JSON Schema 校验（`inputSchema` 原样透传；参数自检建议返回 `isError`）。
- 不做旧 HTTP+SSE 传输（2024-11-05 的 `/sse` + `/messages`）。

## 相关包

| 包 | 说明 |
|---|---|
| `NanoHttp` | 核心传输与解析 |
| `NanoHttp.Server` | 路由 / 中间件 / 静态文件 / JWT / CORS / WebSocket / DI（HTTP 传输的宿主） |
| `NanoHttp.OpcUa` | OPC UA 服务端：UA-TCP 二进制协议、点位注册与更新、外部读写与订阅 |

## 许可

MIT。
