# 生产部署指南

本文给出把 `NanoHttp.Mcp` 与 `NanoHttp.OpcUa` 放到**可信度较低的网络**里之前必须做的事。
面向回环 / 内网可信对端时，默认配置即可直接用。

| 协议 | 内网 / 回环 | 面向不可信网络 |
|---|---|---|
| `NanoHttp.Server`（HTTP） | 可直接用 | 挂 `UseJwtAuth` 或 `UseSimpleToken`，只监听需要的网卡 |
| `NanoHttp.Mcp`（HTTP 传输） | 可直接用 | **必须**挂鉴权中间件；`AllowedOrigins` 保持 null |
| `NanoHttp.OpcUa` | 可直接用 | **必须**前置 TLS 隧道；`AllowAnonymous = false`；设超时与上限 |

---

## 1. OPC UA

### 1.1 硬边界：只支持 SecurityPolicy None

库只实现 `SecurityPolicy#None` / `MessageSecurityMode.None`——**UA-TCP 层面没有加密、没有签名**。
`UserName` / `Password` 认证也是明文上网（库会在启动时打一条 Warning 提醒）。

因此：**不要把 OPC UA 端口直接暴露到不可信网络。**

### 1.2 前置 TLS 隧道

客户端连到 TLS 终结点，隧道把明文转给本机回环的 OPC UA 端口：

```nginx
# nginx stream（四层代理，不解析 OPC UA）
stream {
    server {
        listen 4843 ssl;
        ssl_certificate     /etc/nginx/opcua.crt;
        ssl_certificate_key /etc/nginx/opcua.key;
        ssl_protocols       TLSv1.2 TLSv1.3;
        proxy_pass          127.0.0.1:4841;
    }
}
```

或 stunnel：

```ini
[opcua]
client = no
accept  = 4843
connect = 127.0.0.1:4841
cert    = /etc/stunnel/server.crt
key     = /etc/stunnel/server.key
```

（也可以在前面放 Envoy / HAProxy 的 tcpproxy。）客户端连接 `opc.tcp://host:4843` 即可——
OPC UA 的 `EndpointUrl` 里仍是 `opc.tcp://127.0.0.1:4841`，如客户端按 `EndpointUrl` 重连，
用 `AdvertisedHost` / `AdvertisedPort` 把它改成对外地址：

```csharp
new OpcUaServerOptions
{
    ListenAddress = IPAddress.Loopback,     // 只暴露给本机隧道
    Port = 4841,
    AdvertisedHost = "opcua.example.com",
    AdvertisedPort = 4843,
}
```

### 1.3 必改的配置

| 选项 | 默认 | 生产建议 | 原因 |
|---|---|---|---|
| `ListenAddress` | `127.0.0.1` | 保持回环，由隧道对外 | 默认就只监听本机 |
| `AllowAnonymous` | **true** | **false** | 默认允许匿名：不关就是任何人可读写 |
| `UserName` / `Password` | null | 设成强口令（在 TLS 隧道之后） | 配合 `AllowAnonymous=false`，否则没人能连 |
| `IdleTimeoutMilliseconds` | 0（关） | `300000` | 防止「只建连不发言」的连接永远占着槽位 |
| `HandshakeTimeoutMilliseconds` | 30 000 | 保持 | 建连后没收到 HEL 就关闭 |
| `MaxConcurrentConnections` | 256 | 按业务规模调 | 与超时配合才是完整防护 |
| `MaxSessions` | 256 | 保持 | 防「一条连接死建会话」 |
| `MaxOperationsPerRequest` | 1000 | 保持 | 单个 Read/Write/Browse 的项数上限 |
| `MaxSubscriptionsPerSession` | 64 | 保持 | |
| `MaxMonitoredItemsPerSubscription` | 1000 | 保持 | |
| `MaxPendingPublishRequests` | 64 | 保持 | 防「只发 Publish 不消费」 |
| `MaxContinuationPointsPerConnection` | 64 | 保持 | Browse 分页的续传点上限 |
| `MaxMessageSize` | 4 MB | 保持 | |
| `MaxChunkSize` | 65536 | 保持 | 分块发送的块大小上限 |

```csharp
var server = new OpcUaServer(new OpcUaServerOptions
{
    ApplicationName = "MyDevice",
    ApplicationUri = "urn:my:device",
    ListenAddress = IPAddress.Loopback,
    Port = 4841,
    AllowAnonymous = false,
    UserName = "operator",
    Password = Environment.GetEnvironmentVariable("OPCUA_PASSWORD")!,
    IdleTimeoutMilliseconds = 300_000,
    MaxSessions = 256,
    AdvertisedHost = "opcua.example.com",
    AdvertisedPort = 4843,
});
```

### 1.4 已知语义缺口（上生产前评估）

| 缺口 | 影响 |
|---|---|
| `QueueSize` / `DataChangeFilter` 收下但不生效 | 每次发布只给最新值，**会漏中间变化**；需要历史轨迹就自己留快照 |
| 无 `TransferSubscriptions` | 客户端断线重连后订阅丢失，要重新订阅 |
| 会话 / 订阅只在内存 | 进程重启即丢；客户端需自己重连重建 |
| 单连接串行处理请求（`Publish` 例外） | 单连接吞吐有上界；要并发就多连接 |
| 无 `HistoryRead` / `Call` / 事件 | 只做数据订阅场景 |

### 1.5 验证

示例自带加固模式：

```bash
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --port 4845 --auth
# AllowAnonymous=false + UserName=operator + IdleTimeoutMilliseconds=300000
# 口令取 OPCUA_PASSWORD 环境变量，未设时为演示口令 opcua-demo
```

asyncua 侧：匿名应连不上（`BadUserAccessDenied`），用户名可登录。

```python
from asyncua import Client
c = Client("opc.tcp://127.0.0.1:4845")
c.set_user("operator"); c.set_password("opcua-demo")
await c.connect()          # OK
```

```bash
./tools/opcua-security-test.sh 127.0.0.1 4845 /tmp/opcua-venv/bin/python --auth   # 10 项
./tools/opcua-security-test.sh 127.0.0.1 4840                                    # 8 项（默认配置）
```

`--auth` 断言：匿名被拒、用户名可登录、错口令被拒，另加只读点位写入被拒（`BadNotWritable`）、
类型不匹配（`BadTypeMismatch`）、未知 NodeId、垃圾字节、空连接不阻塞其他客户端等共 10 项。

> 规范细节：`UserNameIdentityToken`（Part 4 §7.40.4）的第一个字段是 `PolicyId`，
> 其次才是 `UserName` / `Password` / `EncryptionAlgorithm`。真实客户端（asyncua）都带它；
> 漏读会令字段整体错位、用户名认证静默失败。1.4.3 已修。

---

## 2. MCP

### 2.1 库自身不鉴权

`McpHttpTransport` 只做 **Origin 校验**（防 DNS 重绑定：只接受无 Origin 或
`localhost` / `127.0.0.1` / `::1`，或 `AllowedOrigins` 名单里的）。
**它不验证调用者身份**——鉴权交给 `NanoHttp.Server` 的中间件。

### 2.2 必改的配置

| 项 | 默认 | 生产建议 |
|---|---|---|
| `AllowedOrigins` | null（只接受同机 Origin） | **保持 null**；`["*"]` 等于关闭检查，只在测试用 |
| 鉴权 | 未挂 | `server.UseJwtAuth(secret)` 或 `UseSimpleToken(token)`；`UseSimpleToken` 比对 `Authorization` 头原值，`UseBearerToken` 会剥 `Bearer ` 前缀 |
| 监听地址 | 取决于你怎么 `Listen` | `Listen("127.0.0.1", port)`；对外走反向代理 |
| `EnableSessions` | false（无状态） | 需要会话级状态才开；开了记得 `MaxSessions` |
| `RequireSessionId` | false | 不要求会话就别开；开了客户端得回传 `Mcp-Session-Id` |
| `MaxSessions` | 1024 | 保持（满则淘汰最久未用） |
| `MaxRequestBodyBytes` | 4 MB | 保持 |
| `EnableSubscriptions` | true | 用不上就关（少一条长连接攻击面） |
| 白名单 | — | `server.AllowAnonymous("/api/health")` 之类的路径要显式列 |

```csharp
var transport = new McpHttpTransport(server, new McpHttpOptions
{
    Path = "/mcp",
    AllowedOrigins = null,          // 只接受同机或没有 Origin
    EnableSessions = false,         // 无状态
    EnableSubscriptions = false,    // 不需要 SSE 长连接就关
});

transport.Map(web);                 // 后台 mapper：POST /mcp、GET /mcp、DELETE /mcp

web.UseJwtAuth(jwtSecret);          // 或 UseSimpleToken / UseBearerToken
web.Listen("127.0.0.1", 8000);      // 对外交给反向代理
```

> 注意 `UseJwtAuth` 的顺序：中间件是顺序执行的，`UseJwtAuth` 要在 `transport.Map(web)`
> **之前**注册（`Map` 注册的是路由，路由在中间件之后才跑，所以中间件先注册即可覆盖到）。

### 2.3 已知边界

| 边界 | 说明 |
|---|---|
| 不做 JSON Schema 校验 | `inputSchema` 原样透传；工具参数自检建议返回 `isError` |
| 不做 OAuth 授权服务器 | 只用 Origin 校验；鉴权自己挂 |
| 不做 `input_required`（MRTR） | 2026-07-28 的服务端发起交互未实现 |
| 不支持旧 HTTP+SSE 传输 | 不做 `/sse` + `/messages`（2024-11-05 的旧传输） |
| 2026-07-28 信封时代很新 | 只在 python `mcp` SDK 1.26.0 与 2.3.0 上验证过 |

### 2.4 验证

```bash
# 未带 token → 401
curl -s -o /dev/null -w "%{http_code}\n" -X POST http://127.0.0.1:8000/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'

# 带 token → 200
curl -s -X POST http://127.0.0.1:8000/mcp \
  -H 'Authorization: Bearer <secret>' \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'
```

配好之后跑 `tools/mcp-security-test.sh`（本仓库）。

---

## 3. 反向代理与观测

- **TLS 终止**：HTTP/MCP 走 nginx / Caddy 的 HTTPS；OPC UA 走四层 TLS（§1.2）。
- **只回环监听**：`Listen("127.0.0.1", …)` 与 `ListenAddress = IPAddress.Loopback`；
  对外只暴露代理的 443 / 4843。
- **日志**：`NanoWebServer.Logger` + `AccessLog`（含慢请求门槛、采样率）；
  OPC UA 用 `OpcUaServerOptions.Logger`（启动/停止/拒绝连接/会话事件）。
- **健康检查**：HTTP `/api/health`（记得 `AllowAnonymous`）；OPC UA 看 `ConnectionCount` / `SessionCount`。
- **限流**：`web.UseRateLimit(rateLimiter)` 可按 token / IP 限流；OPC UA 靠
  `MaxConcurrentConnections` / `MaxSessions` / `MaxPendingPublishRequests` 这类配额。

---

## 4. 上生产检查清单

**NanoHttp.OpcUa**

- [ ] `ListenAddress` 为回环，对外只有 TLS 隧道
- [ ] `AllowAnonymous = false`，`UserName` / `Password` 已设（口令取自环境变量，不落代码）
- [ ] `IdleTimeoutMilliseconds = 300000`；`HandshakeTimeoutMilliseconds` 保持 30 s
- [ ] `MaxConcurrentConnections` / `MaxSessions` 按容量调整
- [ ] `tools/opcua-security-test.sh` 通过
- [ ] 已知语义缺口（§1.4）已评估：漏中间变化、订阅不可转移、无持久化

**NanoHttp.Mcp**

- [ ] `AllowedOrigins = null`
- [ ] 挂了鉴权中间件（`UseJwtAuth` / `UseSimpleToken` / `UseBearerToken`）
- [ ] `Listen("127.0.0.1", …)`，对外走反向代理的 HTTPS
- [ ] 用不上 `EnableSubscriptions` 就关；`MaxSessions` 已确认
- [ ] `tools/mcp-security-test.sh` 通过
- [ ] 已知边界（§2.3）已评估：不做 schema 校验、不做 OAuth

**两者共同**

- [ ] 只监听回环，前面有 TLS 代理
- [ ] 日志在跑（含拒绝事件）；有告警出口
- [ ] 有长稳压测结论（`tools/soak.py` 覆盖 HTTP；OPC UA 见 `tools/opcua-soak.py`）
