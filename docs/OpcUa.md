# NanoHttp.OpcUa

基于 NanoHttp 传输层的 **OPC UA 服务端库**。零反射、NativeAOT 友好，
在 HTTP 服务旁边开一个 UA-TCP 端点，把内部数据以**点位**（Variable 节点）的形式暴露给
任意 OPC UA 客户端（UaExpert、KEPServerEX、asyncua、open62541、.NET UA 栈……）。

---

## 安装

```bash
dotnet add package NanoHttp.OpcUa --version 1.4.0
```

依赖 `NanoHttp`（同版本）。

## 30 秒上手

```csharp
using NanoHttp.OpcUa;

await using var server = new OpcUaServer(new OpcUaServerOptions
{
    ApplicationName = "我的服务端",
    ApplicationUri = "urn:myapp:opcua",
    Port = 4840,
});

// 1. 注册点位（注册即生效）
OpcUaAddressSpace space = server.AddressSpace;
OpcUaNode process = space.AddObject("Process");

OpcUaNodeId tempId = OpcUaNodeId.String(1, "Temperature");
space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5,
    writable: false, parent: process.NodeId, id: tempId,
    description: "温度（只读）");

space.AddVariable("Pressure", OpcUaBuiltInType.Double, 101.3,
    writable: true, parent: process.NodeId, id: OpcUaNodeId.String(1, "Pressure"),
    description: "压力（可读写）");

// 2. 启动
await server.StartAsync();

// 3. 服务端更新数据（线程安全，外部客户端立刻读到新值）
server.UpdateValue(tempId, 23.7);
```

客户端（asyncua）：

```python
from asyncua import Client, ua

async with Client(url="opc.tcp://127.0.0.1:4840") as client:
    process = await client.nodes.objects.get_child(["1:Process"])
    temp = await process.get_child(["1:Temperature"])
    print(await temp.read_value())                       # 23.7
    pressure = await process.get_child(["1:Pressure"])
    await pressure.write_value(ua.Variant(120.0, ua.VariantType.Double))
```

## 点位 API

| 操作 | 方法 |
|---|---|
| 注册对象（文件夹） | `space.AddObject(browseName, parent, id, displayName, description)` |
| 注册点位 | `space.AddVariable(browseName, dataType, initial, writable, parent, id, displayName, description)` |
| 更新点位值 | `server.UpdateValue(nodeId, value[, timestamp])` 或 `UpdateValue(nodeId, variant)` |
| 按名称查找 | `server.FindByBrowseName(parent, browseName)` |
| 读节点 | `space.TryGetNode(nodeId)` |
| 列子节点 | `space.GetChildren(nodeId)` |

约定：

- 命名空间：`ns=0` 为标准地址空间，`ns=1`（`OpcUaAddressSpace.AppNamespaceIndex`）是本服务端。
  本库注册的点位默认 `ns=1`。
- `id` 传 null 时自动分配 `ns=1;i=1000+` 数字 NodeId；也可显式给
  `OpcUaNodeId.String(1, "Temperature")` 这类稳定标识。
- `writable` 为 false 的点位，外部 Write 回 `BadNotWritable`；类型不匹配回 `BadTypeMismatch`。
- `UpdateValue` 支持 `double` / `float` / `int` / `uint` / `long` / `ulong` / `short` / `ushort` /
  `byte` / `sbyte` / `bool` / `string` / `DateTime` / `byte[]` / `Guid`，值按点位声明的 `dataType` 装箱。

## 支持的服务

| 服务 | TypeId | 支持 |
|---|---|---|
| `GetEndpoints` | 428 / 431 | ✅ 单个 None 端点 + Anonymous UserTokenPolicy |
| `FindServers` | 422 / 425 | ✅ |
| `OpenSecureChannel`（Issue / Renew） | 446 / 449 | ✅ SecurityPolicy None、MessageSecurityMode None |
| `CloseSecureChannel` | 452 | ✅ |
| `CreateSession` | 461 / 464 | ✅ |
| `ActivateSession` | 467 / 470 | ✅ 匿名 |
| `CloseSession` | 473 / 476 | ✅ |
| `Read` | 631 / 634 | ✅ 批量 `NodesToRead`，属性 1/2/3/4/5/13/14/15/16/17/18/19/20 |
| `Write` | 673 / 676 | ✅ 仅 `AttributeId=Value`，其余回 `BadWriteNotSupported` |
| `Browse` | 527 / 530 | ✅ 前向/反向/双向，HierarchicalReferences 过滤 |
| `TranslateBrowsePathsToNodeIds` | 554 / 557 | ✅ 按 BrowseName 路径解析 |
| 其余服务 | — | 回 `ServiceFault` + `BadServiceUnsupported` |

**有意不做**（边界清楚）：

- **不做订阅**（`CreateSubscription` / `CreateMonitoredItems` / `Publish`）——外部客户端需用轮询 Read。
  asyncua 的 `Client.get_namespace_array()`、`read_value()`、`write_value()`、`get_children()` 都不依赖订阅。
- **不做安全策略**（只 `SecurityPolicy#None` / `MessageSecurityMode.None`）——明文，仅适用于内网/回环。
  需要加密时在前面加 TLS 隧道或反向代理，或在同端口用 NanoHttp 的 TLS 端点另走 HTTPS 控制通道。
- **不做历史数据**（`HistoryRead`）、**不做事件**（`EventNotifier`）、**不做方法调用**（`Call`）。
- **不做中文 BrowseName 的编码保真问题**——支持 UTF-8 字符串；但 `TranslateBrowsePaths` 按名字精确匹配。

## 地址空间

启动时自动注册：

```
RootFolder(84)
└─ ObjectsFolder(85)
   ├─ Server(2253)                ← NamespaceArray(2255) / ServerArray(2254) / ServerStatus(2256)
   │                                / ServiceLevel(2267)
   └─ 你的对象/点位（ns=1）
```

`ServerStatus.CurrentTime` 每次 Read 时刷新；`NamespaceArray` 返回
`["http://opcfoundation.org/UA/", ApplicationUri]`。
`asyncua` 的 `get_namespace_index("urn:...")` 依赖它。

## 选项

| 选项 | 默认 | 说明 |
|---|---|---|
| `ApplicationName` | `NanoHttp.OpcUa Server` | ApplicationDescription.ApplicationName |
| `ApplicationUri` | `urn:nanohttp:opcua:server` | 也进 NamespaceArray 的 ns=1 |
| `Port` | 4840 | 0 表示系统分配（读 `server.BoundPort`） |
| `ListenAddress` | `127.0.0.1` | 监听地址 |
| `AdvertisedHost` / `AdvertisedPort` | null | 对外公布的端点 URL（NAT/容器场景） |
| `MaxMessageSize` | 4 MB | 超过的帧回 ERR 并断开 |
| `MaxConcurrentConnections` | 256 | 超出直接关闭新连接 |
| `MaxOperationsPerRequest` | 1000 | 单请求 NodesToRead / NodesToWrite 上限，超出回 `BadTooManyOperations` |
| `SessionTimeoutMilliseconds` | 3,600,000 | RevisedSessionTimeout |
| `AllowAnonymous` | true | 匿名会话 |
| `Transport`（`NanoHttp.NanoHttpOptions`） | — | 复用 `NoDelay` / `Backlog` / `CreateBoundListenSocket` / `Logger` |

**`Transport` 是「基于 NanoHttp」的落点**：监听 socket 的创建走与 `NanoHttpServer`
同一套 `CreateBoundListenSocket` 钩子（返回 null 回退默认），`NoDelay` / `Backlog` 语义一致。
这样在需要 `SO_REUSEPORT`、自定义 socket 选项的场景下，两个库的用法完全对齐。

## 协议实现说明

手写 UA-TCP 二进制协议（Part 6 §6.7.2）：

- 帧头：`HEL` / `ACK` / `ERR` 8 字节（3 字符类型 + 1 字节分块 + UInt32 长度）；
  `OPN` / `CLO` / `MSG` 12 字节（多 4 字节 ChannelId）。长度包含头部。
- 安全消息负载：SecurityHeader + SequenceHeader（SequenceNumber + RequestId）+ 服务体。
  None 策略下不加密不签名，但字段照写（`SecurityPolicy#None`，证书字段写 null）。
- 编码器/解码器：`NanoHttp.OpcUa.Encoding.OpcUaBinaryWriter` / `OpcUaBinaryReader`，
  覆盖 NodeId（TwoByte/FourByte/Numeric/String）、QualifiedName、LocalizedText、
  Variant（标量 + 同质数组）、DataValue、ExtensionObject。
  解码器对每个长度字段做边界检查，非法输入抛 `OpcUaDecodeException`。
- **反射：零**。全库无 `System.Text.Json` / 无 `Activator` / 无动态代码。
- `Duration` 是 `Double`（毫秒）而非 `UInt32`——这是 `CreateSessionResponse.RevisedSessionTimeout`
  的解码位置关键（写错会让 asyncua 解码整包错位）。

## 示例与验证

```bash
dotnet run --project samples/NanoHttp.OpcUa.Sample            # 监听 opc.tcp://127.0.0.1:4840
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --port 4841
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --selftest   # 16 项编码往返自测
dotnet test tests/NanoHttp.OpcUa.Tests
```

外部验证：**asyncua 2.2.0**（Python，`pip install asyncua`）实测通过 ——
`connect()` → `get_namespace_array()` → `get_children()` → 读/写点位 →
只读点写回 `BadNotWritable`、类型错回 `BadTypeMismatch` → `translate_browsepaths_to_nodeids`。

## 限制

- 单连接串行处理请求（每连接一个读循环），不做请求并发流水线。
- 不做 Chunk 重组（多块 `C` 帧会按单块处理）；单条消息须 ≤ `MaxMessageSize`。
- 子节点/父引用是双向的（Browse 双向都能看到父子），但 `HasTypeDefinition`
  只回 `FolderType` / `BaseDataVariableType` 两个默认值。
