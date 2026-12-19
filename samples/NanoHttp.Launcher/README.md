# NanoHttp.Launcher

**一个主机，三个协议，一个依赖注入容器，一份数据。**

`NanoHttp.Launcher` 是一个可执行示例主机：进程内跑几个后台任务维护一批点位数据，
同时用 **HTTP API**、**MCP**、**OPC UA** 三种协议对外暴露同一份数据，
三种协议都从**同一个 `IServiceProvider`** 解析**同一个 `DeviceState` 单例**。
改一处（任一协议写入）后，另外两个协议立刻读到新值。

```
                    ┌──────────────────────────────┐
   HTTP API ───────▶│                              │
   MCP      ───────▶│   IServiceProvider（单一容器） │
   OPC UA   ───────▶│    ├─ DeviceState   (Singleton)│
                    │    ├─ JobRegistry   (Singleton)│
   后台任务 ────────▶│    ├─ SamplerJob / CounterJob  │
   (HostedService)  │    └─ StatsJob     (Singleton) │
                    └──────────────────────────────┘
```

## 运行

```bash
dotnet run --project samples/NanoHttp.Launcher                # HTTP 8095（含 /mcp）+ OPC UA 4841
dotnet run --project samples/NanoHttp.Launcher -- --http 8095 --opcua 4841
dotnet run --project samples/NanoHttp.Launcher -- --selftest  # 28 项进程内自测（不起网络）
```

## 目录分层

单个应用内部按「领域 → 任务 → 协议 → 宿主」纵向分层，每层一个目录：

```
samples/NanoHttp.Launcher/
├─ Program.cs                    入口（只做参数解析 + 建 Host）
├─ Domain/                       领域层：不含任何协议细节的纯状态与 DI 探针
│  ├─ DeviceState.cs             点位表 + 事件日志（三协议共用的一份状态）
│  └─ DiProbes.cs                SingletonProbe / ScopedProbe / TransientProbe / ScopeProbe
├─ Jobs/                         后台任务层：只写 Domain，不懂协议
│  ├─ PeriodicJob.cs             BackgroundService 基类（周期执行 + 次数 + 错误保护）
│  ├─ SamplerJob.cs              每 1s 模拟传感器读数（temperature / pressure / humidity）
│  ├─ CounterJob.cs              每 1s 递增 counter 并写心跳事件
│  ├─ StatsJob.cs                每 30s 写运行统计事件
│  └─ JobRegistry.cs             任务注册表（HTTP / MCP 查询用）
├─ Protocols/                    协议层：每个协议一个子目录，只做「协议 ↔ Domain」翻译
│  ├─ Http/HttpApi.cs            HTTP 端点（/api/health /points /events /jobs /di）
│  ├─ Mcp/McpTools.cs            MCP tools（5 个）+ resources（3 个）+ prompts（1 个）
│  └─ OpcUa/OpcUaBridge.cs       OPC UA 点位注册 + 双向同步（进 OPC UA 就写 Domain）
├─ Json/                         AOT 友好的 JSON 层
│  ├─ LauncherDtos.cs            DTO 记录类型
│  └─ LauncherJson.cs            JsonSerializerContext 源生成（无反射）
├─ Hosting/                      宿主层：把上面的层装进 DI 与通用主机
│  ├─ ServiceRegistration.cs     AddLauncher(services, httpPort, opcUaPort)（含静态文件中间件）
│  └─ LauncherHost.cs            IHostedService：挂 /mcp、启 OPC UA、停机反序
├─ wwwroot/index.html            可视化页面（点位 / 事件 / 任务 / HTTP API 测试台）
└─ SelfTest/LauncherSelfTest.cs  进程内自测（28 项）
```

分层规则（本项目的硬约束）：

| 层 | 可以依赖 | 不可以依赖 |
|---|---|---|
| `Domain/` | 只有 BCL | 任何协议库（NanoHttp.Server / Mcp / OpcUa） |
| `Jobs/` | `Domain/` + `Microsoft.Extensions.Hosting` | 任何协议库 |
| `Protocols/Http/` | `Domain/` `Jobs/` `Json/` + `NanoHttp.Server` | 另两个协议子目录 |
| `Protocols/Mcp/` | `Domain/` `Jobs/` `Json/` + `NanoHttp.Mcp` | 另两个协议子目录 |
| `Protocols/OpcUa/` | `Domain/` `Json/` + `NanoHttp.OpcUa` | 另两个协议子目录 |
| `Hosting/` | 全部 | 无（最上层组装点） |
| `wwwroot/` | 无（纯静态） | 后端代码 |

三个协议之间不互相调用，只共享 `Domain/DeviceState`：这就是「一个 DI 容器给多个协议共用」的落法。
`Domain` 与 `Jobs` 完全不引用任何协议库，所以去掉某个协议不影响其余层。

## 数据模型：`Domain/DeviceState.cs`

| 点位 | 单位 | 可写 | 范围 | 初始值 | 说明 |
|---|---|---:|---|---:|---|
| `temperature` | °C | ❌ | −40 ~ 120 | 21.5 | 采样点：只读，`SamplerJob` 周期更新 |
| `pressure` | kPa | ❌ | 0 ~ 500 | 101.3 | 采样点：只读，`SamplerJob` 周期更新 |
| `humidity` | %RH | ❌ | 0 ~ 100 | 48.0 | 采样点：只读，`SamplerJob` 周期更新 |
| `counter` | count | ❌ | 0 ~ 1 000 000 | 0 | 采样点：只读，`CounterJob` 递增 |
| `setpoint` | °C | ✅ | 0 ~ 120 | 22.0 | 设定点：可写，后台任务不碰 |
| `running` | bool | ✅ | 0 ~ 1 | 1 | 设定点：可写（OPC UA 侧为 Boolean）|

**采样点（只读）与设定点（可写）分开**：后台任务只写只读点，外部写只读点回 422 / `isError` /
`BadNotWritable`；可写点只有外部能改，不会被后台任务覆盖 —— 否则写入会被下一次采样冲掉。

`DeviceState` 的 API：

| 成员 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `Snapshot()` | — | `IReadOnlyList<PointSnapshot>` | 全部点位快照（按名排序） |
| `TryGet(name, out snapshot)` | 点位名 | `bool` | 取单点位 |
| `TrySet(name, value, source, out error)` | 名、值、来源 | `bool` | 写点位（检查存在、可写、范围） |
| `UpdateFromJob(name, value)` | 名、值 | `void` | 后台任务更新（不看可写性） |
| `Events(max)` | 条数上限 | `IReadOnlyList<DeviceEvent>` | 最近事件（环形保留 256 条） |
| `AppendEvent(kind, message)` | 类型、消息 | `void` | 追加事件 |
| `UptimeSeconds` / `StartedAt` | — | `double` / `DateTime` | 运行时长 |

## 可视化页面

启动后浏览器打开 **<http://127.0.0.1:8095/>** 就是测试台（静态文件 `wwwroot/index.html`，随程序发布）：

| 区域 | 内容 |
|---|---|
| 顶栏 | 运行时（JIT / NativeAOT）、uptime、点位数、任务数（每 2 秒刷新） |
| 点位表 | 6 个点位的值、单位、范围、可写性、写入次数、更新次数、最后来源；**可写点位右侧可直接改值并提交 `PUT /api/points/{name}`** |
| 设备事件 | 最近 30 条（心跳 / 写入 / 统计），带序号与时间戳 |
| 后台任务 | sampler / counter / stats 的执行次数、周期、最后执行时刻 |
| HTTP API 测试 | 方法 + 路径 + 请求体 → 发送，显示状态码、耗时与格式化响应体；预设按钮：点位 / 单点位 / 事件 / 任务 / DI / 写 setpoint |
| 依赖注入 | `/api/di` 原文（三生命周期实例号与调用次数） |

页面零外部依赖（无 CDN、无框架），一个 HTML 文件内联 CSS + JS；`prefers-color-scheme` 支持明暗两套配色。

## 三个协议

### HTTP API（端口 8095）

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/` | 可视化测试台（`wwwroot/index.html`） |
| `GET` | `/api/health` | 健康检查（匿名）：状态、运行时、uptime、点位与任务数 |
| `GET` | `/api/points` | 全部点位（含单位、范围、可写性、写入次数、最后来源） |
| `GET` | `/api/points/{name}` | 单点位 |
| `PUT`·`POST` | `/api/points/{name}` | 写点位：`{"value": 23.5}`；只读 → 422，超范围 → 422，不存在 → 404 |
| `GET` | `/api/events?max=50` | 最近设备事件 |
| `GET` | `/api/jobs` | 后台任务状态（次数、周期、最后执行） |
| `GET` | `/api/jobs/{name}` | 单任务 |
| `GET` | `/api/di` | 依赖注入生命周期验证（三种生命周期实例号与调用次数） |

```bash
curl -s http://127.0.0.1:8095/api/health
curl -s http://127.0.0.1:8095/api/points/temperature
curl -s -X PUT http://127.0.0.1:8095/api/points/setpoint -d '{"value":33.5}'
```

### MCP（同端口 `/mcp`，Streamable HTTP）

挂在同一个 `NanoWebServer` 上（路径 `/mcp`），所以 HTTP 与 MCP 共用一个端口：

```bash
curl -s -X POST http://127.0.0.1:8095/mcp \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'
```

| 工具 | 说明 | 返回 |
|---|---|---|
| `list_points` | 列出全部点位 | `structuredContent` = 点位数组 |
| `read_point` | 读单个点位（`{"name":"temperature"}`） | 点位对象 |
| `write_point` | 写点位（`{"name":"setpoint","value":33.5}`） | 只读/超范围 → `isError:true` |
| `list_events` | 最近事件（`{"max":20}`） | 事件数组 |
| `job_status` | 后台任务状态 | 任务数组 |

资源：`launcher://points` · `launcher://jobs` · `launcher://state`。
提示词：`diagnose`（参数 `point`）。

### OPC UA（端口 4841）

- 端点：`opc.tcp://127.0.0.1:4841`（SecurityPolicy None，匿名会话）。
- 地址空间：`Objects/Device/<点位名>`，NodeId 用字符串标识 `ns=1;s=<点位名>`。
- 点位类型：`running` 是 `Boolean`，其余是 `Double`；可写性与 `DeviceState` 一致。
- 双向同步：`OpcUaBridge` 每 500 ms 把 `DeviceState` 的变化 `UpdateValue` 到 OPC UA；
  外部客户端 `Write` 成功 → `OpcUaServer.ValueWrittenByClient` 事件 → 回写 `DeviceState`（来源记 `opcua`）。
  桥接本身是 `BackgroundService`，注册为 `IHostedService` 才会跑（同步循环）。

```python
# asyncua 2.2.0
from asyncua import Client, ua

async with Client("opc.tcp://127.0.0.1:4841") as client:
    device = await client.nodes.objects.get_child(["1:Device"])
    temp = await device.get_child(["1:temperature"])
    print(await temp.read_value())                      # 由 SamplerJob 周期更新
    setpoint = await device.get_child(["1:setpoint"])
    await setpoint.write_value(ua.Variant(33.5, ua.VariantType.Double))   # → HTTP/MCP 也读到
```

## 依赖注入

一个 `IServiceCollection`，`Hosting/ServiceRegistration.AddLauncher` 注册：

| 生命周期 | 服务 | 用途 |
|---|---|---|
| Singleton | `DeviceState` | 三协议共用的一份点位状态 |
| Singleton | `JobRegistry` · `SamplerJob` · `CounterJob` · `StatsJob` | 后台任务（同时注册为 `IHostedService`） |
| Singleton | `McpServer` · `McpHttpTransport` · `OpcUaServer` · `OpcUaBridge` | 协议侧 |
| Singleton / Scoped / Transient | `SingletonProbe` / `ScopedProbe` / `TransientProbe` | 生命周期验证 |
| Scoped | `ScopeProbe` | `/api/di` 用，校验每请求作用域 |

- HTTP 侧每请求作用域由 `NanoWebServer.ServiceProvider` 提供（`AddNanoServer` 自动接上），
  处理器里 `request.RequireService<DeviceState>()` 解析到的就是那个 Singleton。
- MCP 与 OPC UA 侧不从 HTTP 请求作用域取，而是在注册工厂里一次性注入同一个 Singleton。
- 三协议因此**读写的都是同一个对象实例**，不需要任何跨协议同步代码。

## 依赖

| 依赖 | 版本 | 用途 |
|---|---|---|
| `NanoHttp` | 1.4.1（项目引用） | 传输核心 |
| `NanoHttp.Server` | 1.4.1（项目引用） | HTTP 端点与每请求 DI 作用域 |
| `NanoHttp.Mcp` | 1.4.1（项目引用） | MCP 工具 / 资源 / 提示词 + Streamable HTTP 传输 |
| `NanoHttp.OpcUa` | 1.4.1（项目引用） | OPC UA 服务端与点位地址空间 |
| `Microsoft.Extensions.Hosting` | 10.0.13 | 通用主机、DI、`IHostedService` |
| `Microsoft.Extensions.Logging.Console` | 10.0.13 | 控制台日志 |

`IsAotCompatible=true`，`dotnet publish -p:PublishAot=true` 零 IL 警告（JSON 全走源生成）。

## 自测（28 项，不起网络）

```bash
dotnet run --project samples/NanoHttp.Launcher -- --selftest
```

覆盖：

- **DI 容器**：`DeviceState` 两次解析是同一实例；同 scope 同实例 / 跨 scope 不同实例；瞬态每次新实例。
- **HTTP API**（真实监听一个临时端口、`HttpClient` 实打）：health、points、单点位、写入成功、
  写入后读回、只读 422、超范围 422、不存在 404、events、jobs、di。
- **HTML 页面**：`GET /` 返回 `<!doctype html>` 且含 `NanoHttp.Launcher`；页面里引用了
  `/api/points` `/api/events` `/api/jobs` 三个 fetch 路径。
- **MCP**（直接调 `McpServer.HandleAsync`）：tools/list 含 `list_points`/`write_point`、
  `read_point`、`write_point` 写进共享状态、写只读返回 `isError`、resources/list 与 read、
  prompts/list 含 `diagnose`、未知工具 `-32602`。
- **OPC UA**：点位注册（`ns=1;s=temperature`）、可写性正确、外部写回共享状态、临时端口启动成功。

## 边界（有意不做）

- 数据只在内存（进程重启即丢），没有持久化。
- 无鉴权（示例主机）：HTTP 的 `/api/health` 匿名，其余端点也没挂 `UseJwtAuth`。
- MCP 只用 Streamable HTTP 传输（`/mcp`），没有开 stdio；`EnableSubscriptions = false`。
- OPC UA 只支持 SecurityPolicy None（库本身的边界），没有订阅（`ValueWrittenByClient` 只在 Write 时触发）。
- 后台任务模拟数据（正弦 / 随机 / 计数），不是真实采集。
