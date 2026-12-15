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

> 当前最新 minor 线为 1.2.x（首个版本 1.2.0，2026-12-15 发布）。
> 本表不写死具体版本号，发布新 minor 线时只需改这句。

## 上游跟踪（重要）

本库的 HTTP/1.1 解析器**移植自 dotnet/aspnetcore 的 Kestrel**（MIT，见 `NOTICE`），
连接与响应层的多条规则也按上游对齐。重写路线的固定义务：

> **上游的安全修复不会自动流到本库，需要手工 backport。**

### 跟踪对象（v10.0.0 基线）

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

- TE+CL 同时出现：以 TE 为准，原 CL 移到 `X-Content-Length`（`Http1MessageBody.For` 同）。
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

## 安全的非目标（明确不做）

- 不内置 TLS 证书管理、不做 OCSP/CRL 检查（交予系统 `SslStream`）。
- 不做请求体内容校验（JSON 解析、迁移到上层）。
- 不承诺对抗已握有本机内网访问权的攻击者。
