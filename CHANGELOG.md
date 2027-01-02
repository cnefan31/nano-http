# 变更记录

## 1.6.0（2027-01-02）

继续落地 [issue #1](https://github.com/cnefan31/nano-http/issues/1) 第 6、7 项中适合核心库的部分；
OpenAPI / 模型绑定契约生成不做（需独立 Roslyn 源生成器包，核心库无 DTO 元数据层）。

### 新增

- **6【低】静态托管 rewrite / redirect / SPA fallback**：`StaticFileOptions` +
  `UseStaticFiles(prefix, root, StaticFileOptions)` 重载。
  `StaticFileRewriteRule` 支持精确路径 `RewriteTo`（内部重写，仍走路径容纳校验、隐藏文件拒绝）
  与 `RedirectTo`（仅允许站内绝对路径，挡 `//evil` 与 `http://evil` 开放重定向）。
  `FallbackFile` 配合 `FallbackPredicate` 做 SPA 兜底，不改写 `request.Path`；
  默认谓词只认浏览器导航请求（`GET/HEAD` + `Sec-Fetch-Dest: document` + 末段无 '.'），
  绝不会把 API 的 `fetch()`（`Sec-Fetch-Dest: empty`）或 curl 误兜底成 `index.html`。
- **7【低】JWT 撤销持久化抽象**：新增 `ITokenRevocationStore` 接口，
  `TokenBlacklist` 实现它（默认内存行为不变）；`UseJwtAuth(secret, store, ...)` 与
  `NanoWebServer.RevocationStore` 允许注入 Redis / SQLite / 文件等持久后端，
  自定义 store 也支持可选 `CleanExpired` 定时清理，停机时自动停止。
- **7 补充**：`req.GetRouteValue<T>(name)` 零反射强类型读取 `{name}` 路径参数，
  与 `GetQuery<T>` 共用同一转换辅助（string/int/long/double/decimal/bool/DateTime/Guid/枚举）。

### 测试与验证

- `tests/NanoHttp.Tests` **127 → 137**：`StaticFileOptionsTests`(8)、
  `TokenRevocationStoreTests`(2，含文件持久化跨服务重启)、`GetRouteValue<T>` 端到端。
- 三套测试 137 / 37 / 146，三个 selftest 21 / 20 / 28，`security-test.sh` 27 / 27，
  协议自测 14 / 14，NativeAOT 发布零 IL 警告。

## 1.5.0（2027-01-02）

落地 [issue #1](https://github.com/cnefan31/nano-http/issues/1) 建议顺序的前四项（1 → 2 → 3 → 4），
保持零反射、NativeAOT 友好与 1.x 兼容性；剩余四项（HTTP/2、SPA rewrite、持久化/契约生态）未动。

### 新增

- **1【高】路由路径参数捕获**：`MapGet("/api/items/{id}", ...)` 支持整段 `{name}`，
  按出现顺序暴露 `req.RouteValues`（只读、键忽略大小写）。字面量段优先于参数段；
  `*` 与 `{name}` 共存时按字面量段数降序匹配；非法段（`pre-{id}` / `{}` / `{a/b}`）注册期抛 `ArgumentException`。
  无参数路由匹配路径仍零分配，带参数路由只在命中后截取段值。
- **2【高】`multipart/form-data` 流式解析**：`req.ParseMultipart(options?)` → `NanoMultipartForm`，
  `await foreach` 逐个产出 `NanoMultipartPart`（`Name` / `FileName` / `ContentType` / `InputStream` /
  `ReadAsStringAsync` / `CopyToAsync`）。边界按 RFC 2046 校验（≤70 bchars），流式跨块搜索合法分隔符
  （`
--boundary` 后必须 `
` 或 `--`，含相似内容不误切），限额 `MaxPartSize` / `MaxParts` /
  `MaxTotalSize` / `MaxHeaderBytes`，超限抛 `InvalidDataException`（业务可回 413）。
- **3【中】SSE 断连感知与帮助类**：连接读泵在 EOF/异常时取消 `RequestAborted`，
  让长时推送处理器立即感知客户端断开；新增 `SseWriter.StartSseAsync` / `WriteSseAsync`（断连返回 `false`，
  支持 `id`/`event`/`retry`/多行 `data`）/ `WriteSseCommentAsync`，
  以及 `req.LastEventId()` / `WaitForDisconnectAsync()` / `RegisterDisconnect(callback)`。
- **4【中】可选响应压缩中间件**：`web.UseCompression(options?)` 协商 br / gzip（br 优先、尊重 `q=0`），
  默认 1024 字节阈值，仅压缩文本 / JSON / JS / SVG / WASM / XML；与 `Range`/206、204/304 的交互明确：
  `Range` 请求跳过压缩，压缩时移除 `Content-Length`（改 chunked）、追加 `Vary: Accept-Encoding`、
  给 ETag 追加 `-br`/`-gzip` 避免 304 验证器混淆。
- 为支持 Server 层设置响应体包装，新增 `NanoHttp.csproj` 的 `InternalsVisibleTo("NanoHttp.Server")`；
  默认热路径（无 `BodyOverride`）保持原有 `WriteStringBodyAsync` 合并写出，性能无回退。

### 测试与验证

- `tests/NanoHttp.Tests` **88 → 127**：新增 `RouteTableTests`(12)、`RouteValuesE2ETests`(3)、
  `MultipartTests`(9)、`SseTests`(3)、`CompressionTests`(12)。
- 三套测试 127 / 37 / 146，三个 selftest 21 / 20 / 28，`security-test.sh` 27 / 27，协议自测 14 / 14，
  NativeAOT 发布零 IL 警告。
- AOT 产物快检：`/api/health` `-c 1` 16,787 req/s、`-c 100` 137,191 req/s（较 1.4.5 无回退）。

## 1.4.5（2026-12-26）

### 新增

- **NuGet 包独立图标**（`PackageIcon`）：四个包原先都没配图标，NuGet 页面显示默认「盒子」占位图（与 LiteDB 默认图标撞脸）。
  现在新增 `assets/icons/` 下 4 张原创 512×512 PNG（深海军蓝圆角底 + 顶部字标 `NH` / `SV` / `MCP` / `UA` +
  底部数据包流向节点链，四色区分：靛蓝 / 青 / 紫 / 绿，单张约 21–32 KB）：
  - `NanoHttp` → `nanohttp.png`（`NH`，靛蓝）
  - `NanoHttp.Server` → `nanohttp-server.png`（`SV`，青）
  - `NanoHttp.Mcp` → `nanohttp-mcp.png`（`MCP`，紫）
  - `NanoHttp.OpcUa` → `nanohttp-opcua.png`（`UA`，绿）
- CI / release 的「包内 README 检查」同时校验各 nupkg 内的 `icon.png` 与 `assets/icons/` 源文件逐字节一致。

### 变更

- 四包版本 1.4.4 → 1.4.5（已发布版本在 NuGet 上不可覆盖，包图标随新版本发布生效）。

## 1.4.4（2026-12-26）

**Kestrel 上游安全补丁手工 backport**（按 `SECURITY.md` SOP 核对上游 `v10.0.0` → `v10.0.16`，上游 v10 最新已发至 v10.0.16）。

### 上游核对结果

- 本库直接移植的 13 个解析器源文件（`HttpParser.cs`、`HttpUtilities*`、`HttpCharacters` 等）在 v10.0.0 与
  v10.0.16 之间 **逐文件 diff 为 0 行**，无需改动。
- Kestrel HTTP/1 服务端层共 6 处改动：2 项需要 backport（见下），其余属 HTTP/2 / HTTP/3 / IIS / SignalR / Blazor /
  WebUtilities / Minimal API / Identity 专属（本库不含这些组件，攻击面不存在）或本库已免疫（如 `AbortAsync` 直接关 socket，
  不会触发 **CVE-2026-88092** 的 abort 后重解析未读字节问题）。逐条对照已写入 `SECURITY.md`。

### 已 backport 的安全改动

- **拒绝请求 target 中的字面量 `#`**（对齐上游 PR #70578，首入 tag `v10.0.16`）：
  origin-form 与 absolute-form target 含字面量 `#` 回 **400 `InvalidRequestTarget`**；`%23` 编码不受影响；
  CONNECT 的 authority-form 与 `OPTIONS *` 不查（与上游范围一致）。默认开启；兼容开关
  `NanoHttpOptions.AllowFragmentInRequestTarget = true` 或 AppContext `Microsoft.AspNetCore.Server.Kestrel.AllowFragmentInRequestTarget`。
- **TE+CL 并存请求处理后关闭连接**（对齐上游 PR #66671，首入 tag `v10.0.14`，RFC 9112 §6.1）：
  仍以 chunked 处理当前请求（原 CL 移入 `X-Content-Length`），但响应带 `Connection: close` 并关闭连接，
  管道里的后续请求不再被解析（实测修复前 keep-alive 继续处理了下一个管道请求）。兼容开关
  `NanoHttpOptions.AllowKeepAliveAfterClTe = true` 或 AppContext `Microsoft.AspNetCore.Server.Kestrel.AllowKeepAliveAfterCLTE`。

### 顺带修复的自发现缺陷

- **keep-alive 复用连接的下一请求头解析错误不返回 400**：`_responseStarted` 只在 `DispatchRequestAsync` 复位，
  若下一请求在**头解析阶段**抛 `NanoBadRequestException`（如 `Content-Length: abc`、Host 重复、字面量 `#`），
  `WriteSimpleErrorAsync` 看到残留的 `_responseStarted == true` 直接 return，客户端只收到 EOF 收不到 400。
  现 `ProcessRequestAsync` 开头先复位 `_responseStarted` / `_responseCompleted`。

### 测试与文档

- `tests/NanoHttp.Tests` **61 → 88**：上游 `#` 拒绝矩阵（origin-form 10 项 + absolute-form 10 项）、
  `%23` 编码放行、兼容开关、OPTIONS `*`、复用缓存不绕过 `#` 检查、CL+TE 默认关闭（含管道下一条请求不执行）、
  `AllowKeepAliveAfterClTe` 开关、复用连接头解析错误仍回 400。
- `tools/security-test.sh` 25 → **27 项**（补字面量 `#` → 400、CL+TE 后 `Connection: close` 且不处理管道后续请求两项）。
- `SECURITY.md` 新增「核对记录：v10.0.0 → v10.0.16」全表与不支持协议边界说明；`NOTICE` 基线注明已核对至 v10.0.16。

## 1.4.3（2026-12-19）

**互操作缺陷修复 + 生产部署指南 + 协议级安全回归脚本**（按上一轮「上生产前的阻塞项」落地）。

### 修复

- **OPC UA 用户名认证对真实客户端无效**（`UserNameIdentityToken` 漏读 `PolicyId`）：
  按 OPC Part 4 §7.40.4，令牌第一个字段是 `PolicyId`，其次才是 `UserName` / `Password` /
  `EncryptionAlgorithm`。服务端直接从 `UserName` 读，字段整体错位 → asyncua 等真实客户端
  即使口令正确也回 `BadUserAccessDenied`。测试构造器也漏了 `PolicyId`，所以测试一直没抓到。
  现在两边都按规范补齐。

### 新增

- **`docs/DEPLOYMENT.md`**：生产部署指南——OPC UA 只支持 `SecurityPolicy#None`（必须前置 TLS 隧道，
  给 nginx stream / stunnel 配置）、必改配置表（`AllowAnonymous=false`、`IdleTimeoutMilliseconds`、
  `MaxSessions` 等）、已知语义缺口、MCP 挂鉴权中间件的写法、上生产检查清单。
- **`tools/mcp-security-test.sh`**（22 项）：Origin 校验（含 `null` 与子域伪造）、Accept 协商、
  畸形 JSON-RPC（空体 / 非法 / 批量数组 / 未知方法 / 无 jsonrpc / 200 层嵌套）、4 MB 请求体上限、
  会话伪造、2026-07-28 信封时代头校验、`GET` 缺 SSE Accept、路径穿越、未注册方法 405。
- **`tools/opcua-security-test.sh`**：默认 8 项（只读写入被拒、类型不匹配、未知/非法 NodeId、
  垃圾字节、空连接不阻塞他人…）；加 `--auth` 跑生产加固配置 10 项（匿名被拒、用户名可登录、
  错口令被拒）。示例加 `--auth` 模式（`AllowAnonymous=false` + `UserName=operator` +
  `IdleTimeoutMilliseconds=300000`；口令取 `OPCUA_PASSWORD` 环境变量）。
- **`tools/opcua-soak.py`**：OPC UA 长稳压测（多客户端读写 + 订阅 + 重连 + 服务端 RSS 采样）。
  60s × 6 客户端实测 857k 次操作（写 215k）、0 错误、14238 ops/s、订阅通知 61 条。
- **MCP 覆盖率**：`tests/NanoHttp.Mcp.Tests` 加 `coverlet.collector`，补 3 项测试（prompts/list+get、
  未知提示词、5 种 content 变体：image/audio/resource_link/embedded text/embedded blob）。
  覆盖率 **行 74.8% / 分支 66.6%**（补测前 67.0% / 58.6%）。测试 34 → 37。
- **CI / release**：加「MCP 安全回归」「OPC UA 安全回归」两步（后者 pip 装 asyncua 2.2.0，
  跑默认与 `--auth` 两种模式）。

### 变更

- 四包版本 1.4.2 → 1.4.3。
- `samples/NanoHttp.OpcUa.Sample` 加 `--auth` 参数（演示 §1.3 的三件必改）。

## 1.4.2（2026-12-19）

新增 **`samples/NanoHttp.Launcher`**：一个主机、三个协议、一个依赖注入容器、一份数据。
另给 `NanoHttp.OpcUa` 补一个有实际用途的公开事件。

### 新增

- **`NanoHttp.Launcher`**（可执行示例主机，端口 HTTP 8095（含 `/mcp`）+ OPC UA 4841）：
  - **一份共享数据**：`DeviceState` 单例（6 个点位 + 256 条事件环形日志）。
    采样点只读（`temperature` / `pressure` / `humidity` / `counter`），设定点可写（`setpoint` / `running`）。
  - **三个后台任务**（`BackgroundService`）：`SamplerJob`（1s 采样）、`CounterJob`（1s 计数 + 心跳）、
    `StatsJob`（30s 统计）；`JobRegistry` 提供状态查询。
  - **三协议共用一个 `IServiceProvider`**：HTTP API（`/api/health` `/api/points` `/api/events`
    `/api/jobs` `/api/di`）、MCP（5 工具 + 3 资源 + 1 提示词，挂在同端口 `/mcp`）、
    OPC UA（`Objects/Device/<name>`，`ns=1;s=<name>`）。
    任一协议写入 → 另外两个协议立刻读到（`lastSource` 记 http / mcp / opcua / job）。
  - **目录分层**：`Domain/`（纯状态，不依赖任何协议库）→ `Jobs/`（只写 Domain）→
    `Protocols/{Http,Mcp,OpcUa}/`（协议 ↔ Domain 翻译，互不调用）→ `Json/`（AOT 源生成 DTO）→
    `Hosting/`（`ServiceRegistration` + `LauncherHost`）→ `SelfTest/`。
  - **`--selftest` 28 项**（不起网络）：DI 三生命周期、HTTP API 实打、HTML 页面、MCP 工具、OPC UA 点位与写回。
  - **可视化页面**：`GET /` 返回 `wwwroot/index.html`——点位表（每 2 秒刷新，可写点位可直接改值）、
    设备事件流、后台任务状态、HTTP API 测试台（方法+路径+请求体 → 状态码/耗时/格式化响应）、
    DI 状态。单文件零外部依赖，支持明暗两套配色。
  - 自带 README（分层图与依赖规则表、点位表、三协议端点表、DI 表、页面说明）。
- **`OpcUaServer.ValueWrittenByClient` 事件**：外部客户端 `Write` 成功后触发
  （`Action<OpcUaNodeId, OpcUaVariant>`），用于把外部写入桥回应用自己的状态层；
  `RaiseValueWrittenByClient` 供宿主自定义写路径显式触发。服务端自己 `UpdateValue` 不触发（避免回环）。

### 加固（按 2026-12-19 评估报告 §4 复核后落地）

- **挂起 Publish 队列上限**：`MaxPendingPublishRequests`（默认 64）。此前 `Session.PendingPublishes`
  是无界 `List`，客户端只发 Publish 不消费可把内存撑爆；超出后回 `BadTooManyPublishRequests`。
- **订阅待发变化上限**：单订阅 `Pending` 最多 256 条，超出丢最旧（订阅语义允许漏通知）。
- **延迟响应写出通道改为有界**（256，`DropOldest`）：`UaConnection._deferred` 原为 `CreateUnbounded`，
  客户端不读时无限堆积；丢旧帧只漏一次变化通知，下次变化会补上。
- **Browse 续传点上限**：`MaxContinuationPointsPerConnection`（默认 64）→ 超出回 `BadNoContinuationPoints`。
- **通道令牌过期**：`SecureChannelLifetimeMilliseconds` 此前只写进 OPN 响应、从不校验；
  现在过期请求回 `BadSecureChannelTokenUnknown`，需先 OPN Renew。
- **旧令牌窗口**：续期后的 `PreviousTokenId` 只在 `PreviousTokenWindowMilliseconds`（默认 300 000）内有效，
  此前"直到下一次 Renew"= 重放窗口无界。
- **用户名认证明文告警**：`UserName` 非空时启动打一条 Warning（SecurityPolicy None 下口令明文传输）。
- 新增状态码常量：`BadTooManyPublishRequests`(0x80780000)、`BadNoContinuationPoints`(0x804B0000)、
  `BadSecureChannelTokenUnknown`(0x80870000)、`BadTooManySessions`(0x80560000)。
- **会话表上限** `MaxSessions`（默认 256）：此前 `_sessions` 完全没有上限——实测一条匿名连接
  0.3 秒能建 5283 个会话（17610/s）、约 383 B/个，不设限就是内存放大。
- **同连接重复 `CreateSession` 先摘旧会话**：此前新会话覆盖 `Session` 字段但旧会话留在 `_sessions`
  里永不回收（5 次 CreateSession → SessionCount=5）。
- **握手超时** `HandshakeTimeoutMilliseconds`（默认 30 s）：建连后没收到 HEL 就关闭。
- **空闲超时** `IdleTimeoutMilliseconds`（默认 0 = 关）：此前完全没读超时，两条只建连不发字节的
  连接就能占满 `MaxConcurrentConnections` 且永不释放；默认关闭是怕误伤「只建会话偶尔读一次」的
  OPC UA 客户端（他们的 SessionTimeout 默认 1 小时），面向不可信网络建议设 300000。
- **MCP 会话表上限** `McpHttpOptions.MaxSessions`（默认 1024，满则淘汰最久未用）。
- 测试 137 → 146（挂起队列上限、续传点上限、令牌过期、明文告警、未知令牌、会话上限、握手/空闲超时）；MCP 33 → 34。
- 覆盖率：行 90.7% / 分支 76.1%（加固前 90.9% / 76.2%）。

### 文档

- `SECURITY.md` 支持范围：最新 minor 线 1.2.x → 1.4.x。
- 根 README 发布状态改为两张表（已发布 1.3.0 / 待打 tag 1.4.2）。
- `CHANGELOG` 1.3.0 的 MCP 测试数 22 → 31（实际 `[Fact]` 数，从 1.3.0 起就是 31）。
- `docs/REVIEW-2026-12-15.md` 头部加范围说明：只覆盖 1.2.0。
- MCP 测试 31 → 33（深层嵌套 JSON 400 + 重复键取后值），补齐 `HttpTransportTests`。
  `JsonDocument` 默认 MaxDepth=64，200 层嵌套被拒（返回 `-32700`，不栈溢出）。

### 备注

- Launcher 在 `samples/`（与其它示例并列），已加入 `NanoHttp.slnx`。

## 1.4.1（2026-12-19）

`NanoHttp.OpcUa` **生产化加固**：补齐分块传输、会话强制、订阅、分页与并发保护。

### 修复（阻断生产的缺陷）

- **分块传输**：此前只处理单帧 `F`，客户端发 >64KB 请求（如写个大字符串）会直接断连。
  现在接收端重组 `C`→`F` 帧（各块独立 SequenceNumber、共用 RequestId，首块 12 字节头保留），
  发送端按对端 `ReceiveBufferSize` 自动分块。
- **粘包丢字节**：`TryReadFrameAsync` 读完一帧后直接 `_bufferCount = 0`，会把同一 TCP 段里
  后续帧的字节一起丢掉。现在把剩余字节搬回缓冲前部。
- **会话免检**：Read/Write/Browse/TranslateBrowsePaths 此前完全不校验 `AuthenticationToken`，
  未建会话也能读点位。现在必须已激活会话（`BadSessionIdInvalid` / `BadSessionNotActivated`）。
- **属性 Variant 类型错**：`NodeId`/`BrowseName`/`DisplayName`/`DataType` 的 Value 此前一律用
  String 伪装；现在按规范分别是 `NodeId` / `QualifiedName` / `LocalizedText` / `NodeId`。
- **只读点 `AccessLevel` 报 3**：现在只读 `1`、可读写 `3`；`UserAccessLevel` 同步。
- **`StopAsync` 不停连接**：现在会停止订阅引擎、中止所有活跃连接、清会话表。
- **sync-over-async 死锁风险**：订阅引擎此前用 `GetAwaiter().GetResult()` 在同一流上写响应；
  现在延迟响应走连接内的 Channel 泵 + 写锁串行。
- **解码异常炸连接**：任何 `OpcUaDecodeException` 现在回 `ServiceFault(BadDecodingError)`，连接保持可用。

### 新增

- **订阅**：`CreateSubscription` / `ModifySubscription` / `DeleteSubscriptions` /
  `SetPublishingMode` / `CreateMonitoredItems` / `ModifyMonitoredItems` /
  `DeleteMonitoredItems` / `Publish`（延迟响应：变化即推、无变化按保活计数推空通知）/
  `Republish`（每订阅保留最近 16 条）。`DataChangeNotification` 用 ExtensionObject 811 编码。
- **Browse 分页**：`RequestedMaxReferencesPerNode` 截断 + 续传点（连接级 hex token）+ `BrowseNext`
  （533/536），`ReleaseContinuationPoints` 支持。
- **安全令牌校验**：`TokenId` 必须是当前或上一令牌（`ChannelState.PreviousTokenId`，通道续期可用旧令牌）。
- **用户认证**：`UserNameIdentityToken`（324）解析，`AllowAnonymous=false` 时匿名被拒；
  `EndpointDescription` 按是否配置用户名公布 1~2 条 UserTokenPolicy。
- **会话超时回收**、**`MaxSubscriptionsPerSession` / `MaxMonitoredItemsPerSubscription` 限额**。
- **测试**：`tests/NanoHttp.OpcUa.Tests` 70 → **133** 项
  （新增 `ProductionTests` 20 项、`EncodingCoverageTests` 30 项、`ProtocolEdgeTests` 13 项）。
  示例 `--selftest` 16 → **20** 项（Variant 新增 NodeId/QualifiedName/LocalizedText/StatusCode）。
- **文档**：`docs/OpcUa.md` 增「生产化保证」表与属性值类型表。
- **生效的选项**：`MaxMonitoredItemsPerSubscription`（→ `BadTooManyMonitoredItems`）、
  `MaxChunkSize`（与对端 `ReceiveBufferSize` 取小）、`Logger`（`LoggerMessage` 源生成，
  启动/停止/accept 失败/连接异常/连接被拒）。
- **每个 NuGet 包自带 README**（`src/<包>/README.md` 打包到包根，取代此前四包共用根 README）；
  仓库根 README 改为总览 + 各包链接。

### 覆盖率

`dotnet test tests/NanoHttp.OpcUa.Tests --collect:"XPlat Code Coverage"`：
**行 90.9% / 分支 76.2%**（加固前 79.5% / 58.9%）。删除了整类死代码 `UaTcpFraming`（0% 覆盖）。

### 外部验证

asyncua 2.2.0：订阅收到 `datachange_notification`、150KB 大 payload 读写（分块）、
`DataType` 为 NodeId、`AccessLevel` 只读点=1，全部通过。

## 1.4.0（2026-12-19）

新增 **`NanoHttp.OpcUa`**：基于 NanoHttp 传输层的 OPC UA 服务端库，零反射、NativeAOT。

### 新增

- **UA-TCP 二进制协议**（Part 6 §6.7.2）：帧头 `HEL`/`ACK`/`ERR`/`OPN`/`CLO`/`MSG` 解析与写出，
  ChunkType、MessageSize 限额、连接级错误帧（`BadTcpMessageTypeInvalid` / `BadTcpMessageTooLarge`）。
- **二进制编解码**：`OpcUaBinaryWriter` / `OpcUaBinaryReader`，覆盖 Boolean/整型/浮点/String/ByteString/
  DateTime/Guid、NodeId（TwoByte/FourByte/Numeric/String）、ExpandedNodeId、QualifiedName、LocalizedText、
  Variant（标量 + 同质数组）、DataValue、ExtensionObject、DiagnosticInfo。
  解码器对每个长度字段做边界检查，非法输入抛 `OpcUaDecodeException`。
- **服务**：`GetEndpoints`、`FindServers`、`OpenSecureChannel`（Issue/Renew）、`CloseSecureChannel`、
  `CreateSession`、`ActivateSession`（匿名）、`CloseSession`、`Read`（批量 + 多属性）、
  `Write`（仅 Value）、`Browse`（前/反向/双向 + 引用类型过滤）、`TranslateBrowsePathsToNodeIds`；
  其余回 `ServiceFault` + `BadServiceUnsupported`。
- **点位 API**：`OpcUaAddressSpace.AddObject` / `AddVariable` 注册，
  `OpcUaServer.UpdateValue` 更新（线程安全），`FindByBrowseName` / `TryGetNode` / `GetChildren` 定位。
  点位可标 `writable`，外部写只读点回 `BadNotWritable`、类型错回 `BadTypeMismatch`。
- **标准地址空间**：RootFolder(84) → ObjectsFolder(85) → Server(2253) 与其
  ServerArray / NamespaceArray / ServerStatus(StartTime|CurrentTime|State) / ServiceLevel；
  `NamespaceArray = ["http://opcfoundation.org/UA/", ApplicationUri]`。
- **传输复用 NanoHttp**：`OpcUaServerOptions.Transport`（`NanoHttp.NanoHttpOptions`）里
  `NoDelay` / `Backlog` / `CreateBoundListenSocket` / `Logger` 与 `NanoHttpServer` 同语义。
- **示例与测试**：`samples/NanoHttp.OpcUa.Sample`（`--port` / `--selftest` 16 项编码往返自测）、
  `tests/NanoHttp.OpcUa.Tests`（70 项：编码往返、地址空间、真实 socket 的协议级端到端）。
- **文档**：`docs/OpcUa.md`（服务矩阵、点位 API、地址空间、选项、协议说明、边界）。

### 外部验证

- **asyncua 2.2.0**（Python OPC UA 客户端）实测通过：`connect()` → `get_namespace_array()` →
  `get_children()` → 读/写点位 → 只读点写回 `BadNotWritable`、类型错回 `BadTypeMismatch` →
  `translate_browsepaths_to_nodeids`。
- AOT 发布零 IL 警告。

### 未做（诚实边界）

- 无订阅（`CreateSubscription` / `CreateMonitoredItems` / `Publish`）、无事件、无历史数据、无 `Call`。
- 只支持 `SecurityPolicy#None` / `MessageSecurityMode.None`（明文，内网/回环用）。
- 不做 Chunk 重组（多块 `C` 帧按单块处理）。

## 1.3.0（2026-12-19）

新增 **`NanoHttp.Mcp`**：基于 NanoHttp 的 MCP（Model Context Protocol）服务端库，零反射、NativeAOT。

### 新增

- **JSON-RPC 2.0**：请求/通知/响应分类、错误码、通知写出全部手写 `Utf8JsonWriter`（无反射）。
- **MCP 核心**：`McpServer` 注册与分发——
  `tools/list` / `tools/call`、`resources/list` / `resources/read` / `resources/templates/list`、
  `prompts/list` / `prompts/get`、`initialize` / `notifications/initialized` / `ping` /
  `logging/setLevel` / `resources/subscribe|unsubscribe` / `server/discover` / `subscriptions/listen`。
  可缓存结果带 `ttlMs` + `cacheScope`，现代协议结果带 `resultType` + `serverInfo` `_meta`。
- **双时代协议**：握手时代（2024-11-05 ～ 2025-11-25，`initialize` 协商 + 会话）与
  无状态信封时代（2026-07-28，每请求 `_meta` + `MCP-Protocol-Version` / `Mcp-Method` / `Mcp-Name` 三头校验）。
  错误码按时代区分：资源不存在握手时代 `-32002`、2026-07-28 起 `-32602`。
- **传输**：`McpStdioTransport`（换行 JSON，日志走 stderr）与
  `McpHttpTransport`（Streamable HTTP：`POST /mcp` 为 JSON 或 SSE，`GET` 为 SSE 通知流，`DELETE` 结束会话；
  Origin 校验、CSPRNG 会话 ID、会话超时回收）。
- **通知**：`notifications/progress`（仅当请求带 `progressToken`）、`notifications/message`（受日志阈值约束）、
  四种列表/资源变化广播，以及 `subscriptions/listen` 长连接订阅流（过滤器 + ack + 优雅结束）。
- **工具结果**：`content` 支持 text / image / audio / resource_link / 嵌入式 resource，
  外加 `structuredContent` 与 `isError`；工具注释（readOnly/destructive/idempotent/openWorld）。
- **示例与测试**：`samples/NanoHttp.Mcp.Sample`（stdio / `--http` / `--selftest` 21 项自测）、
  `tests/NanoHttp.Mcp.Tests`（31 项，含 HTTP 传输、会话、Origin、错误码、订阅流）。
- **文档**：`docs/MCP.md`（能力矩阵、双时代协议、传输、错误码、边界）。

### 外部验证

- 官方 python `mcp` SDK 1.26.0 实测：stdio 与 Streamable HTTP 的 `initialize` / `tools` / `resources` /
  `prompts` / `templates` 全通。
- 官方 python `mcp` SDK 2.3.0 实测：`server/discover` → 2026-07-28 无状态信封 → `tools/call` 全通（stdio 与 HTTP 两条传输）。
- AOT 发布（`-r osx-arm64`）零 IL 警告。

## 1.2.0（2026-12-15）

> 说明：本批修复原计划以 1.1.1 发布（审阅报告的 P0 建议），实际**从未发布过 1.1.1**，
> 直接合并进 1.2.0 发布。

按 `docs/REVIEW-2026-12-15.md` 的评估报告逐项修复。**3 个高危缺陷、7 个中危缺陷、
2 个文档问题**全部处理，并补了对应的回归测试（测试 39 → 61 项）。

### 高危（可远程触发，P0）

| 编号 | 问题 | 修复 |
|---|---|---|
| B1 | 响应声明 `Content-Length` 但少写：连接仍 keep-alive，下一响应前若干字节被对上一条请求的体 → **响应走私原语** | `CompleteResponseAsync` 完成时比对 `_responseBytesWritten` 与声明值，不符则 `AbortAsync()` 废弃连接并抛 `InvalidOperationException`（对齐 Kestrel `VerifyResponseContentLength`）；HEAD/204/304（`_suppressBody`）与 chunked/close-delimited 豁免 |
| B2 | **chunked 请求体不受 `MaxRequestBodySize` 约束**（无上限上传 DoS） | 体泵 chunked 分支按实际观测字节执行上限，超限抛 413 `RequestBodyTooLarge`（对齐 `MessageBody.OnObservedBytesExceedMaxRequestBodySize`）；handler 内抛出的 `NanoBadRequestException` 现在按其 `StatusCode` 回写并关连接（此前笼统回 500） |
| B3 | **未读的大请求体导致 `DisposeAsync` 死锁**，连接永久挂死（可耗尽连接槽位） | `RequestBody.DisposeAsync` 先 `_pipe.Reader.Complete()` 再 await 泵；`PumpAsync` 所有 `FlushAsync` 改为检查 `FlushResult.IsCompleted`（读端放弃即停泵）；引入 `FlushOrStopAsync`/`StopPump` |

### 中危（P1/P3）

| 编号 | 问题 | 修复 |
|---|---|---|
| B4 | 响应头 CRLF 注入（查询串可含 `%0D%0A`） | `NanoHeaderCollection.Set/Add` 校验名字为合法 token 字符、值不含 CR/LF/NUL；报错消息不回显原字节 |
| B5 | WebSocket 升级校验不全（缺方法/Upgrade/Connection/Key 格式检查；**未拒绝带请求体的升级**） | 补齐 RFC 6455 §4.2.1 全部守卫；`HasTransferEncoding \|\| ContentLength > 0` 直接拒绝 |
| B6 | HEAD 未显式设 CL 时回 `Content-Length: 0`；304 回 CL:0 | 对齐 Kestrel `CanAutoSetContentLengthZeroResponseHeader`：HEAD 不自动补 CL（镜像 GET 决策）、304 不发 CL、204/1xx 不得带 CL |
| B7 | trailer 段无上限（慢速滴注占连接） | trailer 限额 100 行 / 32 KB，超限 431（沿用 `TooManyHeaders`） |
| B8 | 多个 `Transfer-Encoding` 头「最后一个头生效」，空值 TE 会把 chunked 判成非 chunked | 按逗号合并全部 TE 值、取最后一个非空 token（对齐 `HttpHeaders.GetFinalTransferCoding`）。**注**：评审报告建议的「重复 chunked 必须 400」经实测**与 Kestrel 不符**——Kestrel 对 `chunked, chunked` 返回 200，本库未采纳该建议，改为与上游一致（16 组 TE 组合差分测试与 Kestrel 完全一致） |
| B9 | WS 生命周期绑定 handler（升级后即返回会断连） | 在 `AcceptWebSocketAsync` 的 XML 文档显著标注：收包循环必须写在处理器内 |
| B10 | 100-continue 用同步 `Stream.Write`（SslStream 上 sync-over-async）且吞异常 | 改 `EnsureContinueSentAsync`（异步写 + flush），失败记 `ContinueWriteFailed`（事件 3003） |

### 文档与流程

| 编号 | 修复 |
|---|---|
| D1 | `Parsing/HttpParser.cs` 那条与行为相反的注释已改正：`DisableHttp1LineFeedTerminators = false` 表示**接受** LF-only 请求行（Kestrel 默认） |
| D2 | `NanoHttpLimits` 注释里不存在的 `docs/nanoserver-kestrel.md §6.3` 引用已移除 |
| — | 新增 **`SECURITY.md`**：漏洞报告渠道、支持范围、**上游跟踪 SOP**（每个 .NET servicing 版本 diff 上游 `Kestrel/Core/src/Internal/Http/` 的步骤与已对齐行为清单） |

### 回归测试

新增 22 项（39 → 61）：CL 少写废弃连接、CL 超写、HEAD 不误伤、chunked 不受少写校验影响、
chunked 超限 413、CL 超限 413、未读 1MB 体 20 轮不挂死不泄漏、响应头 CRLF 注入被拒、
头名校验、WS 缺 Upgrade / 带体 / 坏 Key 被拒、HEAD 不回 CL:0、304 无 CL、204 无 CL、
trailer 超限 431、多 TE 头合并、非末位 chunked 400、Expect: 100-continue 仍工作。

### 其他

- 新增 `tools/soak.py`：长时稳定性压测（多轮短 hey 连续加压 + 每秒采 `/ws` 服务端快照）。
- `docs/PERFORMANCE.md` 补「安全修复后复测」与「长时稳定性压测（10 分钟 soak）」两节：
  修复后无性能回退（health 101.2k / 1.84x、JWT 95.2k / 2.08x），
  10 分钟 76 M 请求下内存 30 MB 封顶、GC 堆 6.5 MB 平稳、吞吐波动 2.3%、零错误。
- 包内文档新增 `CHANGELOG.md` 与 `docs/PERFORMANCE.md`（1.1.0 已开始打）。

### 未改动（诚实边界）

- `NanoHttp.Server` 上层（JWT/SSRF/静态文件）未逐行安全审计（评审报告附录 C 已说明）。
- 上游安全语料批量移植（评审 §7.1 的 P2）未做，本次只补了 22 项针对性回归。

## 1.1.0（2026-12-15）

### 性能：每请求分配 2,854 B → 1 B（-99.9%）

四轮优化全部为内部实现改动，公开 API 语义不变（新增 3 个选项，见下）。

| 轮次 | 主要改动 | 每请求分配（1 头 + JSON） |
|---|---|---:|
| 1.0.0 | — | 3,278 B |
| 第二轮 | 头集合单值主存储、请求头共享不复制、读超时复用 CTS/Timer、请求/响应对象复用、响应头与首段正文合并一次写出、结构体枚举器、Date 头字节缓存 | 664 B |
| 第三轮 | 池化 async 状态机（`PoolingAsyncValueTaskMethodBuilder`，对齐 Kestrel）、已知头名驻留、`ArrayPool` 缓冲 | 288 B |
| 第四轮 | 同连接内同值头复用、同 target 复用（对齐 Kestrel 的 `ReuseHeaderValues` / `_parsedRawTarget`） | 1 B |

同机对照（Apple M1 Pro，NativeAOT，`bench-compare.sh 20000 100`，7 轮中位数，双方关访问日志）：

| 路径 | NanoServer | NanoHttp | 倍数 |
|---|---:|---:|---:|
| `GET /api/health` | 50.7k | 96.6k | 1.90x |
| `GET /tiny.txt` | 23.4k | 45.3k | 1.93x |
| `GET /api/me` | 42.8k | 90.5k | 2.11x |
| `GET /api/di` | 43.6k | 91.6k | 2.10x |

### 修复

- **响应头 `Connection` 与请求不一致**：客户端发 `Connection: close`（或无 keep-alive 的
  HTTP/1.0）时，响应仍回 `Connection: keep-alive`，对端把连接放回复用池后被关闭，
  下次复用失败（`-disable-keepalive` 压测下 10 轮出现 5 次 `dial tcp: operation timed out`）。
  现按请求的 keep-alive 决定写响应头。

### 新增

- `NanoHttpOptions.Backlog`（默认 512，对齐 Kestrel `SocketTransportOptions.Backlog`）。
- `NanoHttpOptions.CreateBoundListenSocket`：自定义监听 socket 工厂（对齐 Kestrel 同名钩子，
  返回 `null` 回退默认）。用于在监听 socket 上设置 `SO_REUSEPORT` 等选项。
- 示例测试台扩充：48 项浏览器自测（30 HTTP 端点 + 1 WebSocket + 14 协议级裸 socket 自测）。
- `tools/bench.sh` / `bench-ab.sh` / `bench-compare.sh` / `alloc-probe` 压测与分配测量脚本。
- `docs/PERFORMANCE.md`：四轮优化依据、实测数据与否决项。

### 上游对齐

- 解析器仍为 Kestrel v10.0.0 的 HTTP/1.1 解析器移植（MIT，见 `NOTICE`）。
- 池化 async 状态机、已知头名驻留、同值头/target 复用、监听 socket 钩子四处均按
  .NET 10 Kestrel 的实现方式对齐（依据源码位置记在 `docs/PERFORMANCE.md`）。

## 1.0.0（2026-12-14）

首个版本：`NanoHttp`（Socket + Pipe 传输、Kestrel 移植解析器）与 `NanoHttp.Server`
（路由、中间件、静态文件、JWT/Token 鉴权、CORS、限流、SSRF 防护、WebSocket Hub、
每请求 DI 作用域、结构化日志、通用主机集成），全部 NativeAOT 兼容。
