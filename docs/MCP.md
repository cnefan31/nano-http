# NanoHttp.Mcp

基于 NanoHttp 的 **MCP（Model Context Protocol）服务端库**。零反射、NativeAOT 友好，
同时支持 **stdio** 与 **Streamable HTTP** 两条标准传输，以及 **握手时代**
（`initialize`，2024-11-05 ～ 2025-11-25）与 **无状态信封时代**（`_meta` 每请求携带，2026-07-28）
两代协议。

---

## 安装

```bash
dotnet add package NanoHttp.Mcp --version 1.3.0
```

依赖 `NanoHttp` 与 `NanoHttp.Server`（同版本）。

## 30 秒上手

```csharp
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;

var server = new McpServer(new McpServerInfo("my-server", "1.0.0"))
{
    Instructions = "这是我的 MCP 服务端。",
};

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

## 能力矩阵

| MCP 方法 | 支持 | 说明 |
|---|---|---|
| `initialize` / `notifications/initialized` | ✅ | 握手时代；协商版本（`2024-11-05`…`2025-11-25`） |
| `server/discover` | ✅ | 2026-07-28；返回 `supportedVersions` / `capabilities` / `serverInfo` / `ttlMs` / `cacheScope` |
| `ping` | ✅ | 握手时代；返回 `{}` |
| `tools/list` · `tools/call` | ✅ | 含 `title` / `annotations` / `outputSchema` / `structuredContent` / `isError`，支持分页 |
| `resources/list` · `resources/read` | ✅ | 文本与 base64 二进制；资源模板（RFC 6570 子集）；支持分页 |
| `resources/templates/list` | ✅ | `{var}` / `{+var}` / `{#var}` |
| `resources/subscribe` · `unsubscribe` | ✅ | 握手时代；会话级记录 |
| `prompts/list` · `prompts/get` | ✅ | 必填参数校验、多消息、内容块 |
| `logging/setLevel` | ✅ | 握手时代；阈值控制 `notifications/message` |
| `notifications/progress` | ✅ | 仅在请求带 `_meta.progressToken` 时发送 |
| `subscriptions/listen` | ✅ | 2026-07-28 长连接订阅流（HTTP SSE），过滤器 + ack + 优雅结束 |
| 服务端主动通知 | ✅ | `tools/list_changed`、`prompts/list_changed`、`resources/list_changed`、`resources/updated` |
| 取消 | ✅ | 连接断开 / 取消令牌 → `OperationCanceledException`，不再回响应 |

**不明确的边界**（有意不做）：

- 不做客户端侧能力（sampling / elicitation / roots 服务端发起）——2026-07-28 已改为 MRTR（`input_required`），
  本库暂未实现 `InputRequiredResult` 生成器，等有真实需求再加。
- 不做 OAuth 授权服务器（`McpHttpTransport` 只做 Origin 校验；鉴权交 NanoHttp.Server 的既有中间件）。
- 不做 JSON Schema 校验（`inputSchema` 只是原样透传；参数校验由工具自己用 `GetString/GetNumber` 判定，建议返回 `isError`）。
- 不做旧 HTTP+SSE 传输（2024-11-05 的 `/sse` + `/messages`）。

## 双时代协议

### 握手时代（`2024-11-05` ～ `2025-11-25`）

客户端先 `initialize` 协商版本 → 发 `notifications/initialized` → 再发请求。
本库把协商结果存在 `McpSessionState`：stdio 用单例，HTTP 用 `Mcp-Session-Id` 会话表
（`McpHttpOptions.EnableSessions = true` 时在 `initialize` 响应里签发）。

协商规则：客户端请求的版本在支持列表内就原样返回，否则回 `2025-11-25`。

### 无状态信封时代（`2026-07-28`）

每个请求都在 `params._meta` 里带：

```json
{
  "io.modelcontextprotocol/protocolVersion": "2026-07-28",
  "io.modelcontextprotocol/clientCapabilities": {},
  "io.modelcontextprotocol/clientInfo": { "name": "client", "version": "1.0" }
}
```

HTTP 上还必须带与请求体一致的三个头（不一致 → `400` + `-32020 HeaderMismatch`）：

| 头 | 值 |
|---|---|
| `MCP-Protocol-Version` | 与 `_meta` 里的版本一致 |
| `Mcp-Method` | JSON-RPC 的 `method` |
| `Mcp-Name` | `tools/call` / `prompts/get` 的 `params.name`，或 `resources/read` 的 `params.uri` |

现代协议下的结果都带 `resultType: "complete"` 与 `_meta["io.modelcontextprotocol/serverInfo"]`；
可缓存的结果（`server/discover`、`tools/list`、`prompts/list`、`resources/list`、
`resources/templates/list`、`resources/read`）额外带 `ttlMs` 与 `cacheScope`。

### 错误码

| 码 | 名 | 触发 |
|---:|---|---|
| `-32700` | ParseError | 请求体不是合法 JSON |
| `-32600` | InvalidRequest | 信封非法（非对象、`jsonrpc` 不是 `2.0`、`id` 为 null、批量请求） |
| `-32601` | MethodNotFound | 未知方法（现代协议 HTTP 上配 `404`） |
| `-32602` | InvalidParams | 参数非法、未知工具/提示词、**2026-07-28 起资源不存在** |
| `-32603` | InternalError | 处理器抛异常 |
| `-32002` | ResourceNotFound | 握手时代（≤ 2025-11-25）的资源不存在 |
| `-32020` | HeaderMismatch | 2026-07-28 的头与请求体不一致 |
| `-32022` | UnsupportedProtocolVersion | 版本不在支持列表；`data.supported` 列出支持的版本 |

## 传输

### stdio

```csharp
await new McpStdioTransport(server).RunAsync(cancellationToken);
```

- 换行分隔的单行 JSON；`stdout` 只写协议消息，日志写 `stderr`（`LogExceptions`）。
- 单条消息上限 `MaxMessageBytes`（默认 16 MB）。
- `subscriptions/listen` 的订阅流走后台任务，不阻塞读循环。
- 用自定义流构造（`McpStdioTransport(server, input, output, log)`）便于测试。

### Streamable HTTP

```csharp
var web = new NanoWebServer();
var transport = new McpHttpTransport(server, new McpHttpOptions
{
    Path = "/mcp",
    EnableSessions = false,          // 握手时代会话（默认关）
    EnableSubscriptions = true,      // 2026-07-28 subscriptions/listen（默认开）
    AllowedOrigins = null,           // null = 只接受同机 Origin / 无 Origin
});
transport.Map(web);
```

| 方法 | 行为 |
|---|---|
| `POST /mcp` | JSON-RPC 请求。回 `application/json`；若请求产生了 progress/log 通知（或 `AlwaysSse`），回 `text/event-stream` 并先写通知再写响应。通知类请求回 `202` 空体 |
| `GET /mcp` | 握手时代 SSE 通知流（`Accept: text/event-stream`），每 15 秒发 `: ping` 保活；未启用订阅则 `405` |
| `DELETE /mcp` | 显式结束会话（需 `Mcp-Session-Id`），成功 `204` |

安全默认值：

- **Origin 校验**：`Origin` 存在且不是同机（`localhost` / `127.0.0.1` / `::1`）或不在 `AllowedOrigins` → `403`。
- **默认 `127.0.0.1`**（见 `NanoWebServer` 默认绑定），不暴露公网。
- **会话 ID** 为 16 字节 CSPRNG 的 hex（32 字符），空闲 `SessionIdleTimeout`（默认 30 分钟）后回收；
  会话表上限 `MaxSessions`（默认 1024），满则先清过期、再淘汰最久未用。

## 示例

`samples/NanoHttp.Mcp.Sample`：

```bash
dotnet run                                  # stdio 传输
dotnet run -- --http 8092                   # Streamable HTTP
dotnet run -- --selftest                    # 进程内协议自测（21 项）
```

## AOT 与零反射

全库不使用反射：

- 所有协议 JSON 用 `Utf8JsonWriter` 手写、入参用 `JsonDocument` 读；
- 无 `JsonSerializer` 反射序列化、无动态类型、无 LINQ 表达式编译；
- `IsAotCompatible = true`、`IsTrimmable = true`；
- 示例 AOT 发布零 IL 警告（`IL2026` / `IL3050` 均无）。

## 实测验证（2026-12-19，本机 macOS arm64 / .NET 10）

| 验证项 | 结果 |
|---|---|
| `tests/NanoHttp.Mcp.Tests` | **34 / 34** 通过（HTTP 传输、会话、Origin、错误码、订阅流、分页、日志阈值、stdio） |
| `samples/NanoHttp.Mcp.Sample --selftest` | **21 / 21** 通过（进程内 stdio 自测） |
| 官方 python `mcp` 1.26.0（stdio） | `initialize` / `tools` / `resources` / `prompts` / `templates` 全通 |
| 官方 python `mcp` 1.26.0（Streamable HTTP） | 同上全通 |
| 官方 python `mcp` 2.3.0（stdio + HTTP，2026-07-28） | `server/discover` → `adopt` → `tools/list` / `tools/call` 全通 |
| AOT 发布（`-r osx-arm64`） | **零 IL 警告**；产物 122 KB 可执行文件，`--selftest` 21/21 |
| 并发正确性 | 32 线程 × 500 次 `tools/call`（2026-07-28 信封）：id 与响应零错配 |
| 端点吞吐（health 级） | `hey -z 10s -c 50 POST /mcp` → 94,512 req/s，945,167 全部 200 |

## 参考

- MCP 规范：<https://modelcontextprotocol.io/specification>
- `2025-11-25`（握手时代最后版）：<https://modelcontextprotocol.io/specification/2025-11-25>
- `2026-07-28`（无状态信封）：<https://modelcontextprotocol.io/specification/2026-07-28>
