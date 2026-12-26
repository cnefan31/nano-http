# 安全策略

## 报告漏洞

发现安全问题请**不要**公开提 issue。请通过 GitHub 仓库的
[Security Advisories](https://github.com/cnefan31/nano-http/security/advisories/new)
私下报告，或在 issue 中仅说明「有安全问题，请求私下联系方式」。

报告请尽量包含：受影响版本、复现请求（可用 `tools/security-test.sh` 的格式）、
期望与实际行为、影响评估。收到后会在 72 小时内确认，并在修复发布时致谢。

## 支持范围

| 版本 | 安全修复 |
|---|---|
| 最新 minor 线 | 支持 |
| 更早的 minor 线 | 仅该线最终版本，视严重程度 |

> 当前最新 minor 线为 1.4.x（首个版本 1.4.0，2026-12-19 发布）。
> 本表不写死具体版本号，发布新 minor 线时只需改这句。

## 上游跟踪（重要）

本库的 HTTP/1.1 解析器**移植自 dotnet/aspnetcore 的 Kestrel**（MIT，见 `NOTICE`），
连接与响应层的多条规则也按上游对齐。重写路线的固定义务：

> **上游的安全修复不会自动流到本库，需要手工 backport。**

### 跟踪对象（解析器移植自 v10.0.0；已于 2026-12-26 核对至上游 v10.0.16）

| 上游文件 | 本库对应 |
|---|---|
| `src/Servers/Kestrel/Core/src/Internal/Http/HttpParser.cs` | `src/NanoHttp/Parsing/HttpParser.cs` |
| `.../Http/HttpUtilities{,.Generated}.cs` | `src/NanoHttp/Parsing/HttpUtilities.cs` |
| `.../Http/HttpCharacters.cs` | `src/NanoHttp/Parsing/HttpCharacters.cs` |
| `.../Http/Http1Connection.cs`（拒绝原因、Host 校验） | `src/NanoHttp/Internal/RequestParseState.cs` |
| `.../Http/Http1MessageBody.cs`、`MessageBody.cs`（体限额、TE 决策） | `src/NanoHttp/Internal/BodyPump.cs`、`NanoConnection.cs` |
| `.../Http/HttpProtocol.cs`（响应收尾、CL 校验、框架决策） | `src/NanoHttp/Internal/NanoConnection.cs` |
| `.../Http/HttpHeaders.Generated.cs`（已知头、值复用） | `src/NanoHttp/Internal/KnownHeaderNames.cs`、`RequestParseState.cs` |
| `Transport.Sockets/SocketTransportOptions.cs` | `src/NanoHttp/NanoHttpOptions.cs` |

### 每个 .NET servicing 版本的做法

1. 取上游 tag（如 `v10.0.1`）与基线（`v10.0.0`）的 diff，只看上面列的路径：
   ```bash
   gh api repos/dotnet/aspnetcore/compare/v10.0.0...v10.0.1 \
     --jq '.files[] | select(.filename | test("Kestrel/Core/src/Internal/Http/|Transport.Sockets")) | .filename'
   ```
2. 逐条判断是否属安全修复（Release Notes / CVE 列表对照）。
3. 命中的改动在对应文件手工 backport，并在 `CHANGELOG.md` 标注来源（上游 PR 号）。
4. 用 `tests/NanoHttp.Tests` 的语料回归；缺语料就按上游测试补一条。

### 已对齐的上游行为（离线基线）

- TE+CL 同时出现：以 TE 为准处理当前请求，原 CL 移到 `X-Content-Length`；**处理后关闭连接（回 `Connection: close`）**
  （上游 PR #66671，v10.0.14；可用 `NanoHttpOptions.AllowKeepAliveAfterClTe = true` 或 AppContext 开关
  `Microsoft.AspNetCore.Server.Kestrel.AllowKeepAliveAfterCLTE` 恢复 keep-alive）。
- 请求 target 含字面量 `#`（origin-form / absolute-form）→ 400；`%23` 编码正常放行（上游 PR #70578，v10.0.16；
  可用 `NanoHttpOptions.AllowFragmentInRequestTarget = true` 或 AppContext 开关
  `Microsoft.AspNetCore.Server.Kestrel.AllowFragmentInRequestTarget` 恢复旧行为）。
- 多个 Transfer-Encoding 头按逗号合并，取最后一个非空编码；最终非 chunked → 400。
- 请求体限额对 **Content-Length 与 chunked 统一执行**（`MessageBody.OnObservedBytesExceedMaxRequestBodySize`）。
- 响应声明 Content-Length 但少写 → 废弃连接 + 抛异常（`HttpProtocol.VerifyResponseContentLength`）。
- HEAD / 204 / 205 / 304：不自动补 `Content-Length: 0`（`CanAutoSetContentLengthZeroResponseHeader`）。
- Transferred-Encoding/Content-Length/Connection/Date/Server 等头由本库托管，不可由 handler 覆盖。

## 已修安全问题（chronological）

| 版本 | 问题 | 说明 |
|---|---|---|
| 1.1.0 | 响应头 `Connection` 与请求不一致 | 客户端发 `Connection: close` 时回 `keep-alive`，连接复用错位 |
| 1.2.0 | 响应 Content-Length 少写 → 响应走私原语 | 声明 N 写 <N，连接仍 keep-alive；现废弃连接并抛异常 |
| 1.2.0 | chunked 请求体无上限（DoS） | `MaxRequestBodySize` 仅对声明 CL 生效；现 CL 与 chunked 统一执行 |
| 1.2.0 | 未读大请求体导致连接永久挂死 | `DisposeAsync` 先 await 泵，泵阻塞在 FlushAsync；现先断读端并检查 FlushResult |
| 1.2.0 | 响应头 CRLF 注入 | 头名/头值此前无校验；现在 `NanoHeaderCollection` 设置时拒绝 CR/LF/NUL 与非法头名字符 |
| 1.2.0 | WebSocket 升级校验不全 | 补齐方法、Connection、Upgrade、Key 格式、带请求体拒绝 |
| 1.2.0 | trailer 段无上限 | 100 行 / 32 KB 封顶，超限 431 |
| 1.4.4 | 请求 target 含字面量 `#` 未拒绝（上游 PR #70578，v10.0.16） | origin-form / absolute-form 含 `#` 回 400，`%23` 不受影响；默认开启，提供兼容开关 |
| 1.4.4 | TE+CL 并存请求处理后仍 keep-alive（上游 PR #66671，v10.0.14） | 以 TE 为准处理当前请求，响应后关闭连接；提供 `AllowKeepAliveAfterClTe` 开关 |
| 1.4.4 | keep-alive 复用连接的下一请求头解析错误不返回 400（本库自发现） | `_responseStarted` 未在 `ProcessRequestAsync` 开头复位，`WriteSimpleErrorAsync` 误判已开工而跳过，客户端只见 EOF；现解析前复位 |

### 核对记录：v10.0.0 → v10.0.16（2026-12-26 执行）

上游 v10 线截至 2026-12-26 已发布至 **v10.0.16**（v10.0.7 为跳号，微软未单独发布该 tag）。
Kestrel HTTP/1 相关的全部服务端改动与 CVE 对照如下：

| 上游改动 | 首次进 tag | 来源 / CVE | 与本库关系 | 处置 |
|---|---|---|---|---|
| 移植的解析器文件（`HttpParser.cs` / `HttpUtilities*` / `HttpCharacters` 等 13 个文件） | — | — | v10.0.0 与 v10.0.16 逐文件 diff 均为 **0 行** | 无需改动 |
| `Http1MessageBody.For`：TE+CL 并存默认关闭 keep-alive | v10.0.14（commit `539e11d3` 回流） | RFC 9112 §6.1，PR #66671 | 本库原先保留 keep-alive（实测响应后处理第二个管道请求） | **已 backport** |
| `Http1Connection.OnOriginFormTarget/OnAbsoluteFormTarget`：拒绝字面量 `#` | v10.0.16（commit `63724ce4`） | 上游 PR #70578 | 本库原先未拦截，把 `#` 当普通字符留在 Path 里 | **已 backport** |
| `HttpProtocol.OnTrailer`：`checkForNewlineChars: true`（trailer 值含换行） | v10.0.13 | **CVE-2026-70188**（9.1，CWE-444，#462） | 上游说明针对 HTTP/2 trailer 与 HPACK 动态表；本库 HTTP/1 trailer 不写入请求头集合，且含 CR 的行无法跨越 LF 边界 | 不适用（边界见下） |
| `HttpProtocol.Reset` / `CancelRequestAbortedToken`：abort 后置 `_keepAlive = false` | v10.0.14（commit `477d3699` 回流） | **CVE-2026-88092**（9.4，CWE-444，#472） | 本库 `AbortAsync()` 直接调 `Close()`（取消 token + 关闭 socket），主循环退出不复用 | 不适用（已免疫） |
| `MessageBody` / `TimeoutControl`：新增 `StreamRequestBodyDataRateLimiter` | v10.0.16（commit `1af772f2`） | **CVE-2026-133296**（3.7，#540） | 官方公告明确只针对 **HTTP/2 与 HTTP/3** 流级速率；本库仅 HTTP/1（单流），每请求速率已有独立计时 | 不适用 |

**其他 ASP.NET Core CVE 与本库无关**（按 `dotnet/announcements` 逐条核对）：

- **ASP.NET Core 非 Kestrel 层**（本库不引用、不实现对应组件）：
  - CVE-2026-70186（HTTP/3 reset 死锁）、CVE-2026-70159 / 70179（SignalR）、CVE-2026-114147（SignalR Redis）、
    CVE-2026-114146（Blazor/SignalR 身份）、CVE-2026-109481（Blazor `/_blazor/refresh` CSRF）、
    CVE-2026-114149 / 118750（`FormPipeReader` / Multipart WebUtilities 二次扫描与缓冲）、
    CVE-2026-114154（HttpSys 畸形 chunked）、CVE-2026-133288（IIS ANCM WebSocket 竞争）、
    CVE-2026-69304（IIS 中间件解压内存）、CVE-2026-109478（逗号分隔头累积分配，在 SignalR/共享 Header 辅助层而非 Kestrel 行解析）、
    CVE-2026-42899（Minimal API `RequestDelegateFactory` 参数过滤死循环，v10.0.8 修）、
    CVE-2026-70196 / 88092 之外的身份/Blazor/Validation/MVC 校验与模型绑定类 CVE（CVE-2026-114157 Named Pipes、
    CVE-2026-133298/133292/133291/133299/133297/136581/133289/136568/133295、CVE-2026-40372 DataProtection 等）。
- **本库自建组件而非上游的等价物**：`UseRateLimit`、JWT、CORS、`WebSocket`（`System.Net.WebSockets`）均为本库实现，
  上游在 `src/Middleware`、`src/Http` 中的修复不直接适用；但上游公开的安全模式（CRLF 拒绝、CL/TE 冲突、限额）已全部对照。

> **能力边界备注**：本库 **不支持 HTTP/2、HTTP/3、IIS 托管、Blazor、SignalR、gRPC**，因此所有 HTTP/2/HTTP/3、
> SignalR、Blazor、IIS/ANCM、HttpSys、MVC/Minimal API 专属 CVE 在本库**不存在对应攻击面**。
> HTTP/1 chunked trailer 仅作限额后丢弃（不放进请求头字典），因此 trailer 值不会污染后续请求头解析。

## 安全的非目标（明确不做）

- 不内置 TLS 证书管理、不做 OCSP/CRL 检查（交予系统 `SslStream`）。
- 不做请求体内容校验（JSON 解析、迁移到上层）。
- 不承诺对抗已握有本机内网访问权的攻击者。
