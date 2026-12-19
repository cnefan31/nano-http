# NanoHttp.OpcUa

**基于 NanoHttp 传输层的 OPC UA 服务端库**。零反射、NativeAOT 友好。
在 HTTP 服务旁边开一个 UA-TCP 端点，把内部数据以**点位**（Variable 节点）的形式暴露给
任意 OPC UA 客户端（UaExpert、KEPServerEX、asyncua、open62541、.NET UA 栈……）。

写一个 OPC UA 服务端只需要：`new OpcUaServer(...)` → `AddressSpace.AddVariable(...)` →
`StartAsync()` → 业务侧 `UpdateValue(...)`。外部客户端即可读、写、浏览、订阅。

---

## 安装与依赖

```bash
dotnet add package NanoHttp.OpcUa --version 1.4.3
```

| 依赖 | 版本 | 用途 |
|---|---|---|
| `NanoHttp` | 1.4.3（传递） | 复用 `NanoHttpOptions` 的传输钩子（`NoDelay` / `Backlog` / `CreateBoundListenSocket`）与 `ILogger` 抽象 |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.13（传递） | `OpcUaServerOptions.Logger` |
| .NET | net10.0 | 唯一 TFM |

包内附带 `LICENSE`、`NOTICE`、`SECURITY.md`、`CHANGELOG.md`、`docs/OpcUa.md`。

---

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

客户端（asyncua，Python）：

```python
from asyncua import Client, ua

async with Client(url="opc.tcp://127.0.0.1:4840") as client:
    process = await client.nodes.objects.get_child(["1:Process"])
    temp = await process.get_child(["1:Temperature"])
    print(await temp.read_value())                       # 23.7
    pressure = await process.get_child(["1:Pressure"])
    await pressure.write_value(ua.Variant(120.0, ua.VariantType.Double))
```

---

## 点位 API

### `OpcUaAddressSpace`

| 方法 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `new OpcUaAddressSpace(string applicationUri)` | 应用 URI | — | 一般不需要自己构造（`OpcUaServer.AddressSpace` 已建好） |
| `AddObject(browseName, parent = null, id = null, displayName = null, description = null)` | 见右 | `OpcUaNode` | 注册对象节点（文件夹）。`parent=null` 挂 `ObjectsFolder` 下 |
| `AddVariable(browseName, dataType, initial = null, writable = false, parent = null, id = null, displayName = null, description = null)` | 见右 | `OpcUaNode` | 注册变量点位 |
| `TryGetNode(OpcUaNodeId id)` | 节点 ID | `OpcUaNode?` | 查节点 |
| `GetChildren(OpcUaNodeId parentId)` | 父节点 | `IReadOnlyList<OpcUaNode>` | 子节点（按注册顺序） |
| `AllNodes` | — | `IReadOnlyList<OpcUaNode>` | 全部节点 |
| `NamespaceArray` | — | `IReadOnlyList<string>` | `["http://opcfoundation.org/UA/", applicationUri]` |
| `AppNamespaceIndex`（常量） | — | `1` | 本服务端的命名空间索引 |

`OpcUaNode` 属性：`NodeId`、`BrowseName`、`DisplayName`、`Description`、`NodeClass`、`Parent`、
`DataType`、`Writable`、`Value`（`OpcUaVariant?`）、`Timestamp`。

约定：

- 命名空间：`ns=0` 标准地址空间，`ns=1` 本服务端。本库注册的点位默认 `ns=1`。
- `id` 传 null 时自动分配 `ns=1;i=1000+` 数字 NodeId；也可显式给
  `OpcUaNodeId.String(1, "Temperature")` 这类稳定标识。
- `writable` 为 false 的点位，外部 Write 回 `BadNotWritable`；类型不匹配回 `BadTypeMismatch`。

### `OpcUaServer`

| 成员 | 入参 | 返回 | 说明 |
|---|---|---|---|
| `new OpcUaServer(OpcUaServerOptions? options = null)` | 选项 | — | 构造，同时建好地址空间 |
| `AddressSpace` | — | `OpcUaAddressSpace` | 注册点位 / 查找节点 |
| `Options` | — | `OpcUaServerOptions` | 选项 |
| `StartAsync(CancellationToken ct = default)` | | `Task` | 绑定并开始 accept；同时启动订阅引擎 |
| `StopAsync()` | | `Task` | 停止监听 + 停订阅引擎 + 中止所有活跃连接 + 清会话 |
| `DisposeAsync()` | | `ValueTask` | 停机并释放 |
| `BoundPort` | — | `int` | 实际监听端口（`Port = 0` 时由系统分配） |
| `ConnectionCount` | — | `long` | 当前活跃连接数 |
| `SessionCount` | — | `int` | 当前活跃会话数 |
| `UpdateValue(OpcUaNodeId nodeId, object? value, DateTime? timestamp = null)` | 点位 ID、CLR 值 | `bool` | 更新点位值（按点位声明的 `DataType` 装箱）。返回 false 表示节点不存在/不是变量 |
| `UpdateValue(OpcUaNodeId nodeId, OpcUaVariant value, DateTime? timestamp = null)` | 点位 ID、Variant | `bool` | 直接给 Variant |
| `FindByBrowseName(OpcUaNodeId parent, string browseName)` | 父节点、名字 | `OpcUaNode?` | 按 BrowseName 找子节点 |
| `ValueWrittenByClient`（事件） | `(OpcUaNodeId, OpcUaVariant)` | — | 外部客户端 `Write` 成功后触发；把外部写入桥回应用自己的状态层 |
| `RaiseValueWrittenByClient(nodeId, value)` | 点位 ID、Variant | `void` | 自定义写路径也可显式触发该事件 |

`UpdateValue` 支持 `double` / `float` / `int` / `uint` / `long` / `ulong` / `short` / `ushort` /
`byte` / `sbyte` / `bool` / `string` / `DateTime` / `byte[]` / `Guid`，以及它们的数组
（`double[]` / `string[]` 等）。**线程安全**（内部按节点写，读侧快照）。

**外部写入回调**（把 OPC UA 侧的 `Write` 桥回应用状态）：

```csharp
server.ValueWrittenByClient += (nodeId, value) =>
{
    // 在连接线程上同步调用：处理器要快，不要阻塞 I/O
    myState.Apply(nodeId, value);
};
```

服务端自己调 `UpdateValue` **不会**触发该事件（避免与自己的同步循环回环）。

### `OpcUaServerOptions`

| 选项 | 默认 | 说明 |
|---|---|---|
| `ApplicationName` | `NanoHttp.OpcUa Server` | `ApplicationDescription.ApplicationName` |
| `ApplicationUri` | `urn:nanohttp:opcua:server` | 进 NamespaceArray 的 ns=1 |
| `ProductUri` | 仓库地址 | `ApplicationDescription.ProductUri` |
| `ListenAddress` | `127.0.0.1` | 监听地址 |
| `Port` | 4840 | 0 表示系统分配（读 `BoundPort`） |
| `AdvertisedHost` / `AdvertisedPort` | null | 对外公布的端点 URL（NAT / 容器场景） |
| `SecurityPolicyUri` | `…SecurityPolicy#None` | 仅支持 None（见「边界」） |
| `AllowAnonymous` | true | 允许匿名会话 |
| `UserName` / `Password` | null | 启用用户名认证；**仅 None 策略，用户名与口令明文**（启动时打一条 Warning，需加密时前置 TLS） |
| `SessionTimeoutMilliseconds` | 3,600,000 | 会话超时；超时由订阅引擎每 25 ms 扫一次并回收 |
| `SecureChannelLifetimeMilliseconds` | 3,600,000 | 通道令牌生命周期；过期后请求回 `BadSecureChannelTokenUnknown`，需 OPN Renew |
| `MaxMessageSize` | 4 MB | 超过的帧回 ERR `BadTcpMessageTooLarge` 并断开 |
| `MaxConcurrentConnections` | 256 | 超出直接关闭新连接（配合 `HandshakeTimeoutMilliseconds` 防空连接占满） |
| `MaxOperationsPerRequest` | 1000 | 单请求 `NodesToRead` / `NodesToWrite` / `Browse` 项数上限 → `BadTooManyOperations` |
| `MaxSubscriptionsPerSession` | 64 | 超出 → `BadTooManySubscriptions` |
| `MaxMonitoredItemsPerSubscription` | 1000 | 超出 → `BadTooManyMonitoredItems` |
| `MaxChunkSize` | 65536 | 发送分块上限（会与对端 `ReceiveBufferSize` 取小） |
| `MaxSessions` | 256 | 服务端活跃会话总数上限；超出 → `BadTooManySessions`（同连接重复 `CreateSession` 会先摘旧会话） |
| `HandshakeTimeoutMilliseconds` | 30,000 | 建连后没收到 HEL 就关闭（0 = 不设超时） |
| `IdleTimeoutMilliseconds` | 0（关） | 已握手的连接空闲超时，0 = 不设；面向不可信网络建议 300000 |
| `MaxPendingPublishRequests` | 64 | 单会话挂起的 Publish 请求上限；超出 → `BadTooManyPublishRequests`（防只在发不消费） |
| `MaxContinuationPointsPerConnection` | 64 | 单连接 Browse 续传点上限；超出 → `BadNoContinuationPoints` |
| `PreviousTokenWindowMilliseconds` | 300,000 | 续期后旧 TokenId（`PreviousTokenId`）的额外可用窗口；此后旧令牌失效 |
| `Logger` | null | `ILogger`；未设置时不记任何日志 |
| `Transport`（`NanoHttp.NanoHttpOptions`） | — | 复用 `NoDelay` / `Backlog` / `CreateBoundListenSocket` / `Logger` |

**`Transport` 是「基于 NanoHttp」的实现衔接点**：监听 socket 的创建走与 `NanoHttpServer`
同一套 `CreateBoundListenSocket` 钩子（返回 null 回退默认），`NoDelay` / `Backlog` 语义一致。
需要 `SO_REUSEPORT` 或自定义 socket 选项时，用法与 `NanoHttp` 完全相同。

---

## 值类型：`OpcUaVariant` / `OpcUaDataValue` / `OpcUaNodeId`

### `OpcUaNodeId`（`readonly struct`，`IEquatable`）

| 成员 | 说明 |
|---|---|
| `OpcUaNodeId.Numeric(ushort ns, uint identifier)` | 数字标识（自动选 TwoByte/FourByte/Numeric 编码） |
| `OpcUaNodeId.String(ushort ns, string identifier)` | 字符串标识 |
| `NamespaceIndex` / `NumericIdentifier` / `StringId` / `IsString` / `IsNull` | 字段与判断 |
| `ToString()` | `ns=1;i=1000` 或 `ns=1;s=Temperature` |
| `==` / `!=` / `Equals` / `GetHashCode` | 值语义 |

`:record struct` 的 `OpcUaQualifiedName(ushort NamespaceIndex, string Name)`、
`OpcUaLocalizedText(string Text, string? Locale = null)`。

### `OpcUaVariant`

| 成员 | 说明 |
|---|---|
| `Type`（`OpcUaBuiltInType`） / `IsArray` / `Scalar` / `Array` | 类型标签与载荷 |
| `FromBoolean` / `FromSByte` / `FromByte` / `FromInt16` / `FromUInt16` / `FromInt32` / `FromUInt32` / `FromInt64` / `FromUInt64` / `FromFloat` / `FromDouble` / `FromString` / `FromDateTime` / `FromByteString` / `FromGuid` / `FromNodeId` / `FromQualifiedName` / `FromLocalizedText` / `FromStatusCode` | 标量工厂 |
| `FromArray(OpcUaBuiltInType type, Array values)` | 同质数组（`double[]` / `string[]` / `OpcUaNodeId[]` …） |
| `Box(OpcUaBuiltInType type, object? value)` | 按声明类型把 CLR 值装箱（`UpdateValue` 内部用它） |
| `Null` / `NullValue(type)` / `ToDisplayString()` | 空值 / 显示串 |

`OpcUaBuiltInType`：`Null` `Boolean` `SByte` `Byte` `Int16` `UInt16` `Int32` `UInt32` `Int64`
`UInt64` `Float` `Double` `String` `DateTime` `Guid` `ByteString` `XmlElement` `NodeId`
`ExpandedNodeId` `StatusCode` `QualifiedName` `LocalizedText` `ExtensionObject`。

### `OpcUaDataValue`

`Value`（`OpcUaVariant?`）、`StatusCode`（`uint`，默认 Good）、`SourceTimestamp`、`ServerTimestamp`；
工厂 `Of(variant, sourceTimestamp?)`、`Bad(statusCode)`。

### `OpcUaStatusCodes` / `OpcUaStandardNodes`

- `OpcUaStatusCodes`：`Good`、`BadInternalError`、`BadServiceUnsupported`、`BadNothingToDo`、
  `BadTooManyOperations`、`BadSecurityChecksFailed`、`BadUserAccessDenied`、`BadIdentityTokenInvalid`、
  `BadIdentityTokenRejected`、`BadSecureChannelIdInvalid`、`BadSessionIdInvalid`、`BadSessionClosed`、
  `BadNodeIdInvalid`、`BadNodeIdUnknown`、`BadAttributeIdInvalid`、`BadIndexRangeInvalid`、
  `BadNotWritable`、`BadOutOfRange`、`BadTypeMismatch`、`BadWriteNotSupported`、
  `BadDecodingError`、`BadTcpMessageTypeInvalid`、`BadTcpSecureChannelUnknown`、`BadTcpMessageTooLarge`、
  `BadBrowseDirectionInvalid`、`BadReferenceTypeIdInvalid`、`BadProtocolVersionUnsupported`、
  `BadTimestampsToReturnInvalid`、`BadSubscriptionIdInvalid`、`BadMonitoredItemIdInvalid`、
  `BadNoSubscription`、`BadMessageNotAvailable`、`BadTooManySubscriptions`、`BadSequenceNumberUnknown`、
  `BadRequestTooLarge`、`BadMonitoringModeInvalid`、`BadSessionNotActivated`、`BadContinuationPointInvalid`、
  `BadNodeClassInvalid`、`BadTooManyMonitoredItems`。
- `OpcUaStandardNodes`：`RootFolder`(84) `ObjectsFolder`(85) `TypesFolder` `ViewsFolder` `Server`(2253)
  `ServerArray` `NamespaceArray` `ServerStatus` `ServerStatusStartTime` `ServerStatusCurrentTime`
  `ServerStatusState` `ServiceLevel` `FolderType` `BaseObjectType` `BaseDataVariableType` `PropertyType`
  `References` `HierarchicalReferences` `Organizes` `HasChild` `HasTypeDefinition` `HasProperty`
  `HasComponent`；`DataTypeOf(OpcUaBuiltInType)` 映射到标准 DataType 节点（ns=0）。

### 编解码（`NanoHttp.OpcUa.Encoding`，一般只在做自定义服务时用）

- `OpcUaBinaryWriter`（`struct`，构造 `OpcUaBinaryWriter(IBufferWriter<byte> output)`）：
  `WriteByte` `WriteBoolean` `WriteSByte` `WriteInt16` `WriteUInt16` `WriteInt32` `WriteUInt32`
  `WriteInt64` `WriteUInt64` `WriteFloat` `WriteDouble` `WriteString` `WriteByteString`
  `WriteNullableByteString` `WriteDateTime` `WriteGuid` `WriteNodeId` `WriteExpandedNodeId`
  `WriteQualifiedName` `WriteLocalizedText` `WriteExtensionObjectWithBody` `WriteEmptyExtensionObject`
  `WriteEmptyDiagnosticInfo` `WriteStatusCode` `WriteVariant` `WriteDataValue`。
- `OpcUaBinaryReader`（`ref struct`，构造 `OpcUaBinaryReader(ReadOnlySpan<byte> buffer)`）：
  同名 `Read*` 系列 + `Skip(int)` `SkipDiagnosticInfo()` `ReadExtensionObjectHeader()`
  `ReadIdentityTokenPolicyId()`；`Position` 可读写；`Remaining`。
  **所有长度字段做边界检查**，非法输入抛 `OpcUaDecodeException`。
- `OpcUaTime.ToFileTimeUtc(DateTime)` / `FromFileTimeUtc(long)`：OPC UA 的 100 ns 计数（自 1601-01-01）。

---

## 支持的服务

| 服务 | TypeId（请求 / 响应） | 支持 |
|---|---|---|
| `GetEndpoints` | 428 / 431 | ✅ 单个 None 端点 + Anonymous（+ 配置了用户名时多一条 UserName） |
| `FindServers` | 422 / 425 | ✅ |
| `OpenSecureChannel`（Issue / Renew） | 446 / 449 | ✅ SecurityPolicy None、MessageSecurityMode None |
| `CloseSecureChannel` | 452 | ✅ |
| `CreateSession` | 461 / 464 | ✅ |
| `ActivateSession` | 467 / 470 | ✅ 匿名或用户名口令 |
| `CloseSession` | 473 / 476 | ✅ 连带清理订阅 |
| `Read` | 631 / 634 | ✅ 批量 `NodesToRead`，属性 1/2/3/4/5/13/14/15/16/17/18/19/20 |
| `Write` | 673 / 676 | ✅ 仅 `AttributeId=Value`，其余回 `BadWriteNotSupported` |
| `Browse` | 527 / 530 | ✅ 前/反向/双向 + 引用类型过滤 + `RequestedMaxReferencesPerNode` 分页 |
| `BrowseNext` | 533 / 536 | ✅ 续传点（连接级 16 字节 hex token），支持 `ReleaseContinuationPoints` |
| `TranslateBrowsePathsToNodeIds` | 554 / 557 | ✅ 按 BrowseName 路径解析 |
| `CreateSubscription` / `ModifySubscription` / `DeleteSubscriptions` | 787 / 793 / 847 | ✅ |
| `SetPublishingMode` | 799 / 802 | ✅ |
| `CreateMonitoredItems` / `ModifyMonitoredItems` / `DeleteMonitoredItems` | 751 / 763 / 781 | ✅ 仅 `AttributeId=Value`，`MonitoringMode` 支持 Reporting |
| `Publish` | 826 / 829 | ✅ 延迟响应：变化即推；无变化按保活计数推空通知 |
| `Republish` | 832 / 835 | ✅ 每订阅保留最近 16 条通知 |
| 其余服务 | — | `ServiceFault` + `BadServiceUnsupported` |
| 解码失败 | — | `ServiceFault` + `BadDecodingError`（连接保持可用） |

### 生产化保证

| 保证 | 实现 |
|---|---|
| **会话强制** | Read / Write / Browse / BrowseNext / TranslateBrowsePaths / 所有订阅服务必须带已激活会话的 `AuthenticationToken`；否则 `BadSessionIdInvalid` / `BadSessionNotActivated` |
| **分块传输** | 接收端重组 `C`→`F` 帧（各块独立 SequenceNumber、共用 RequestId）；发送端按对端 `ReceiveBufferSize` 与 `MaxChunkSize` 取小自动分块 |
| **粘包安全** | 接收缓冲里后续帧的字节搬回前部保留，不丢 |
| **令牌校验** | `TokenId` 必须是当前或上一令牌（`ChannelState.PreviousTokenId`，通道续期期间仍接受旧令牌） |
| **并发写保护** | 读循环与订阅引擎的延迟 Publish 响应共用一条流 → 写锁串行 + 延迟响应走 Channel 泵（不 sync-over-async） |
| **解码容错** | 任何 `OpcUaDecodeException` → `ServiceFault(BadDecodingError)`，连接保持可用 |
| **会话/订阅超时** | 会话超过 `SessionTimeoutMilliseconds` 无活动即回收（订阅一并清理） |
| **限额** | `MaxOperationsPerRequest` / `MaxMessageSize` / `MaxConcurrentConnections` / `MaxSubscriptionsPerSession` / `MaxMonitoredItemsPerSubscription` |
| **停机** | `StopAsync()` 关监听 + 停订阅引擎 + 中止所有活跃连接 + 清会话表 |

### 地址空间（启动时自动注册）

```
RootFolder(84)
└─ ObjectsFolder(85)
   ├─ Server(2253)                ← NamespaceArray(2255) / ServerArray(2254) / ServerStatus(2256)
   │                                / ServiceLevel(2267)
   └─ 你的对象/点位（ns=1）
```

`ServerStatus.CurrentTime` 每次 Read 时刷新；`NamespaceArray` 返回
`["http://opcfoundation.org/UA/", ApplicationUri]`（asyncua 的 `get_namespace_index` 依赖它）。

### 属性与值的类型（与 Part 3 §8.2 对齐）

| AttributeId | Variant 类型 |
|---|---|
| 1 NodeId | `NodeId` |
| 2 NodeClass | `Int32` |
| 3 BrowseName | `QualifiedName` |
| 4 DisplayName · 5 Description | `LocalizedText` |
| 14 DataType | `NodeId`（标准 ns=0 类型节点） |
| 15 ValueRank | `Int32`（标量 −1） |
| 16 ArrayDimensions | `Int32[]`（空） |
| 17 AccessLevel · 18 UserAccessLevel | `Byte`（只读 `1`，可读写 `3`） |
| 19 MinimumSamplingInterval | `Double` |
| 20 Historizing | `Boolean` |

---

## 性能实测

环境：Apple M1 Pro（10 核）、macOS 15.7.9、.NET 10、回环，自写极简 UA-TCP 客户端（3 轮取中位）。

| 场景 | 结果 |
|---|---:|
| 单连接顺序 `Read` | **20,900 req/s**（0.048 ms/req） |
| 10 节点批量 `Read` | 15,771 req/s → **157,700 values/s** |
| 16 连接 × 500 次 `Read` | **91,100 req/s** 总吞吐 |
| 建连 + CreateSession + ActivateSession + Read | **0.33 ms** 一轮 |
| 客户端侧每请求分配（含读者解码） | 约 0.9 KB |

参考点：每秒 20k 次 Read = 20k 个点位刷新，单条 `Read` 往返 48 µs。

**AOT**：`dotnet publish -c Release -r osx-arm64 -p:PublishAot=true` 零 IL 警告；
AOT 二进制 `--selftest` 20/20（与 JIT 相同）。

---

## 外部验证

**asyncua 2.2.0**（Python OPC UA 客户端）实测通过：

- `connect()` → `get_namespace_array()` → `get_children()` → 读点位
- 写 `double` / `bool` / `int32` / 中文 `string`；只读点 → `BadNotWritable`；类型错 → `BadTypeMismatch`
- 批量 `read_attributes`；`translate_browsepaths_to_nodeids`
- **订阅**：`create_subscription` + `subscribe_data_change` → 收到 `datachange_notification`；
  `unsubscribe` / `delete`
- **150 KB 大 payload 读写**（分块传输）
- 属性正确性：`DataType` 的 Variant 类型 17(`NodeId`)、`AccessLevel` 只读=1 / 可写=3

---

## 示例与测试

```bash
dotnet run --project samples/NanoHttp.OpcUa.Sample                  # 监听 opc.tcp://127.0.0.1:4840
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --port 4841
dotnet run --project samples/NanoHttp.OpcUa.Sample -- --selftest    # 20 项编码往返自测
dotnet test tests/NanoHttp.OpcUa.Tests                              # 146 项
```

测试覆盖：编码往返（全部标量/数组类型、错误输入）、地址空间、真实 socket 协议级端到端、
订阅（数据变化 / 保活 / Republish）、分页、认证、限额、并发（8 客户端 × 20 次读、并发写读、
Publish 与读不交错）。覆盖率：`dotnet test --collect:"XPlat Code Coverage"` → 行 **90.7%** / 分支 **76.1%**。

---

## 边界（有意不做）

- **只支持 `SecurityPolicy#None` / `MessageSecurityMode.None`**——明文，仅适用于内网/回环。
  需要加密时在前面加 TLS 隧道或反向代理。
- **不做历史数据**（`HistoryRead`）、**不做事件**（`EventNotifier`）、**不做方法调用**（`Call`）。
- **不做队列排队与死区过滤**（`QueueSize` / `DataChangeFilter` 只接受不生效，每次发布给最新值）。
- **不做 `TransferSubscriptions` / `RegisterNodes` / `AddNodes` / `DeleteNodes`**（静态地址空间）。
- **会话 / 订阅状态只在内存**，进程重启即丢（无持久化）。
- 单连接串行处理请求（不做请求并发流水线；`Publish` 例外，延迟响应）。

## 相关包

| 包 | 说明 |
|---|---|
| `NanoHttp` | 核心传输与解析（本包的依赖） |
| `NanoHttp.Server` | 网页侧 HTTP 服务端：路由 / 中间件 / 静态文件 / JWT / CORS / WebSocket / DI |
| `NanoHttp.Mcp` | MCP 服务端：JSON-RPC 2.0、tools/resources/prompts、stdio + Streamable HTTP |

## 许可

MIT。
