using System.Buffers;
using System.Buffers.Binary;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>生产化补齐后的协议级测试：会话校验、分块、订阅、分页、用户认证。</summary>
public class ProductionTests : IAsyncLifetime
{
    private OpcUaServer _server = null!;
    private int _port;
    private OpcUaNodeId _temperatureId;
    private OpcUaNodeId _pressureId;
    private OpcUaNodeId _counterId;

    public async Task InitializeAsync()
    {
        _server = new OpcUaServer(new OpcUaServerOptions
        {
            ApplicationName = "生产化测试服务端",
            ApplicationUri = "urn:nanohttp:prod-test",
            Port = 0,
        });

        OpcUaAddressSpace space = _server.AddressSpace;
        OpcUaNode process = space.AddObject("Process");
        _temperatureId = OpcUaNodeId.String(1, "Temperature");
        _pressureId = OpcUaNodeId.String(1, "Pressure");
        _counterId = OpcUaNodeId.String(1, "Counter");

        space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5, writable: false,
            parent: process.NodeId, id: _temperatureId);
        space.AddVariable("Pressure", OpcUaBuiltInType.Double, 101.3, writable: true,
            parent: process.NodeId, id: _pressureId);
        space.AddVariable("Counter", OpcUaBuiltInType.Int32, 7, writable: true,
            parent: process.NodeId, id: _counterId);

        await _server.StartAsync();
        _port = _server.BoundPort;
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    // ============ 请求构造 ============

    private static byte[] BuildCreateSession()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, OpcUaNodeId.Null, 2);
        writer.WriteString("urn:test:client");
        writer.WriteString("urn:test:client:product");
        writer.WriteLocalizedText(new OpcUaLocalizedText("Test Client"));
        writer.WriteUInt32(1);
        writer.WriteString(null);
        writer.WriteString(null);
        writer.WriteInt32(0);
        writer.WriteString(null);
        writer.WriteString(null);
        writer.WriteString("prod test session");
        writer.WriteByteString([]);
        writer.WriteByteString([]);
        writer.WriteDouble(3_600_000);
        writer.WriteUInt32(0);
        return buffer.WrittenSpan.ToArray();
    }

    private static OpcUaNodeId ParseCreateSessionToken(byte[] body)
    {
        var reader = new OpcUaBinaryReader(body.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        reader.ReadNodeId();              // SessionId
        return reader.ReadNodeId();       // AuthenticationToken
    }

    private static byte[] BuildActivateSession(OpcUaNodeId authToken, string? userName = null, string? password = null)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 3);
        writer.WriteString(null);       // ClientSignature.Algorithm
        writer.WriteInt32(-1);          // ClientSignature.Signature
        writer.WriteInt32(0);           // ClientSoftwareCertificates
        writer.WriteInt32(0);           // LocaleIds

        if (userName is null)
        {
            // 匿名：AnonymousIdentityToken(321)，体 = PolicyId(String)
            var body = new ArrayBufferWriter<byte>(16);
            var bw = new OpcUaBinaryWriter(body);
            bw.WriteString("anonymous");
            writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 321), body.WrittenSpan);
        }
        else
        {
            // UserNameIdentityToken(324)：PolicyId, UserName, Password(ByteString), EncryptionAlgorithm
            var body = new ArrayBufferWriter<byte>(64);
            var bw = new OpcUaBinaryWriter(body);
            bw.WriteString("username");      // PolicyId（Part 4 §7.40.4 的第一个字段）
            bw.WriteString(userName);
            bw.WriteByteString(System.Text.Encoding.UTF8.GetBytes(password ?? string.Empty));
            bw.WriteString(null);
            writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 324), body.WrittenSpan);
        }

        writer.WriteString(null);       // UserTokenSignature.Algorithm
        writer.WriteInt32(-1);          // UserTokenSignature.Signature
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildRead(OpcUaNodeId authToken, uint handle, params OpcUaNodeId[] nodes)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteDouble(0);
        writer.WriteUInt32(2);
        writer.WriteInt32(nodes.Length);
        foreach (OpcUaNodeId nodeId in nodes)
        {
            writer.WriteNodeId(nodeId);
            writer.WriteUInt32(13);
            writer.WriteString(null);
            writer.WriteQualifiedName(new OpcUaQualifiedName(0, null!));
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildBrowse(OpcUaNodeId authToken, uint handle, OpcUaNodeId nodeId, int maxReferences = 0)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteNodeId(OpcUaNodeId.Null);
        writer.WriteDateTime(DateTime.MinValue);
        writer.WriteUInt32(0);
        writer.WriteInt32(maxReferences);
        writer.WriteInt32(1);
        writer.WriteNodeId(nodeId);
        writer.WriteUInt32(2);            // Forward
        writer.WriteNodeId(OpcUaStandardNodes.HierarchicalReferences);
        writer.WriteBoolean(true);
        writer.WriteUInt32(0);
        writer.WriteUInt32(63);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildBrowseNext(OpcUaNodeId authToken, uint handle, byte[] continuationPoint, bool release = false)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteBoolean(release);
        writer.WriteInt32(1);
        writer.WriteByteString(continuationPoint);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildCreateSubscription(OpcUaNodeId authToken, uint handle, double interval = 100)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteDouble(interval);
        writer.WriteUInt32(60);     // LifetimeCount
        writer.WriteUInt32(10);     // MaxKeepAliveCount
        writer.WriteUInt32(0);      // MaxNotificationsPerPublish
        writer.WriteBoolean(true);  // PublishingEnabled
        writer.WriteByte(0);        // Priority
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildCreateMonitoredItems(OpcUaNodeId authToken, uint handle, uint subscriptionId,
        params (OpcUaNodeId NodeId, uint ClientHandle)[] items)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteUInt32(subscriptionId);
        writer.WriteUInt32(2);      // TimestampsToReturn = Both
        writer.WriteInt32(items.Length);
        foreach ((OpcUaNodeId nodeId, uint clientHandle) in items)
        {
            writer.WriteNodeId(nodeId);
            writer.WriteUInt32(13);            // AttributeId = Value
            writer.WriteString(null);          // IndexRange
            writer.WriteQualifiedName(new OpcUaQualifiedName(0, null!));
            writer.WriteUInt32(2);             // MonitoringMode = Reporting
            writer.WriteUInt32(clientHandle);
            writer.WriteDouble(0);             // SamplingInterval
            writer.WriteNodeId(OpcUaNodeId.Null);   // Filter.TypeId
            writer.WriteByte(0);               // Filter encoding
            writer.WriteUInt32(0);             // QueueSize
            writer.WriteBoolean(true);         // DiscardOldest
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildDeleteSubscriptions(OpcUaNodeId authToken, uint handle, params uint[] ids)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteInt32(ids.Length);
        foreach (uint id in ids) writer.WriteUInt32(id);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildDeleteMonitoredItems(OpcUaNodeId authToken, uint handle, uint subscriptionId, params uint[] ids)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteUInt32(subscriptionId);
        writer.WriteInt32(ids.Length);
        foreach (uint id in ids) writer.WriteUInt32(id);
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task<OpcUaNodeId> ActivateAsync(MiniUaClient client, string? user = null, string? password = null)
    {
        (_, byte[] createResponse) = await client.SendRequestAsync(461, BuildCreateSession());
        OpcUaNodeId authToken = ParseCreateSessionToken(createResponse);
        (_, byte[] activateResponse) = await client.SendRequestAsync(467, BuildActivateSession(authToken, user, password));
        var reader = new OpcUaBinaryReader(activateResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        return authToken;
    }

    // ============ 会话校验 ============

    [Fact]
    public async Task ReadWithoutSessionIsRejected()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (uint typeId, byte[] response) = await client.SendRequestAsync(631,
            BuildRead(OpcUaNodeId.Numeric(1, 99999), 10, _temperatureId));
        Assert.Equal(397u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task ReadWithWrongAuthenticationTokenIsRejected()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId realToken = await ActivateAsync(client);

        OpcUaNodeId fakeToken = OpcUaNodeId.Numeric(1, 88888);
        (uint typeId, byte[] response) = await client.SendRequestAsync(631, BuildRead(fakeToken, 11, _temperatureId));

        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.NotEqual(realToken, fakeToken);
    }

    [Fact]
    public async Task ReadBeforeActivateIsRejectedAsNotActivated()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (_, byte[] createResponse) = await client.SendRequestAsync(461, BuildCreateSession());
        OpcUaNodeId token = ParseCreateSessionToken(createResponse);

        // 未 ActivateSession → BadSessionNotActivated
        (uint typeId, byte[] response) = await client.SendRequestAsync(631, BuildRead(token, 12, _temperatureId));
        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionNotActivated, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task WriteAndBrowseRequireSession()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId anonymous = OpcUaNodeId.Numeric(1, 77777);

        var writeBuffer = new ArrayBufferWriter<byte>(64);
        var w = new OpcUaBinaryWriter(writeBuffer);
        MiniUaClient.WriteRequestHeader(ref w, anonymous, 13);
        w.WriteInt32(1);
        w.WriteNodeId(_pressureId);
        w.WriteUInt32(13);
        w.WriteString(null);
        w.WriteDataValue(OpcUaDataValue.Of(OpcUaVariant.FromDouble(1.0)));

        (uint writeType, byte[] writeResponse) = await client.SendRequestAsync(673, writeBuffer.WrittenSpan.ToArray());
        Assert.Equal(397u, writeType);
        var writeReader = new OpcUaBinaryReader(writeResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, MiniUaClient.SkipResponseHeader(ref writeReader));

        (uint browseType, byte[] browseResponse) = await client.SendRequestAsync(527,
            BuildBrowse(anonymous, 14, OpcUaStandardNodes.ObjectsFolder));
        Assert.Equal(397u, browseType);
        var browseReader = new OpcUaBinaryReader(browseResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, MiniUaClient.SkipResponseHeader(ref browseReader));
    }

    // ============ 用户认证 ============

    [Fact]
    public async Task UsernameAuthRejectsWrongPassword()
    {
        var options = new OpcUaServerOptions { Port = 0, UserName = "operator", Password = "s3cret", AllowAnonymous = false };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);

        (_, byte[] createResponse) = await client.SendRequestAsync(461, BuildCreateSession());
        OpcUaNodeId token = ParseCreateSessionToken(createResponse);

        (uint typeId, byte[] response) = await client.SendRequestAsync(467,
            BuildActivateSession(token, "operator", "wrong"));
        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadUserAccessDenied, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task UsernameAuthAcceptsCorrectPassword()
    {
        var options = new OpcUaServerOptions { Port = 0, UserName = "operator", Password = "s3cret", AllowAnonymous = false };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        OpcUaNodeId token = await ActivateAsync(client, "operator", "s3cret");
        Assert.False(token.IsNull);
    }

    [Fact]
    public async Task AnonymousRejectedWhenAllowAnonymousFalse()
    {
        var options = new OpcUaServerOptions { Port = 0, UserName = "op", Password = "pw", AllowAnonymous = false };
        await using var server = new OpcUaServer(options);
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        (_, byte[] createResponse) = await client.SendRequestAsync(461, BuildCreateSession());
        OpcUaNodeId token = ParseCreateSessionToken(createResponse);

        (uint typeId, byte[] response) = await client.SendRequestAsync(467, BuildActivateSession(token));
        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadUserAccessDenied, MiniUaClient.SkipResponseHeader(ref reader));
    }

    // ============ 分块 ============

    [Fact]
    public async Task ChunkedRequestIsReassembled()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        // 写一个 4KB 字符串（值不长，但请求被拆成 100 字节的块）
        var value = new string('x', 4000);
        var buffer = new ArrayBufferWriter<byte>(512);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, 20);
        writer.WriteInt32(1);
        writer.WriteNodeId(_pressureId);
        writer.WriteUInt32(13);
        writer.WriteString(null);
        writer.WriteDataValue(OpcUaDataValue.Of(OpcUaVariant.FromString(value)));   // 类型不匹配，但能被解析

        (uint typeId, byte[] response) = await client.SendChunkedRequestAsync(673, buffer.WrittenSpan.ToArray(), 100);
        Assert.Equal(676u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task LargeValueRoundTripsThroughChunkedResponse()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        // 跑过 64KB 的读取响应（NamespaceArray 不够大 → 用大字符串点位）
        OpcUaNodeId bigId = OpcUaNodeId.String(1, "Big");
        _server.AddressSpace.AddVariable("Big", OpcUaBuiltInType.String, new string('a', 200_000),
            writable: true, id: bigId);

        (uint typeId, byte[] response) = await client.SendRequestAsync(631, BuildRead(token, 21, bigId));
        Assert.Equal(634u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());
        OpcUaDataValue value = reader.ReadDataValue();
        Assert.Equal(OpcUaStatusCodes.Good, value.StatusCode);
        Assert.Equal(200_000, ((string)value.Value!.Scalar!).Length);
    }

    // ============ 分页 ============

    [Fact]
    public async Task BrowseRespectsMaxReferencesAndReturnsContinuationPoint()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        // ObjectsFolder 下有 Server + Process（+ 反向引用视情况）→ 限制每次 1 条
        (uint typeId, byte[] response) = await client.SendRequestAsync(527,
            BuildBrowse(token, 30, OpcUaStandardNodes.ObjectsFolder, maxReferences: 1));
        Assert.Equal(530u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());

        byte[] continuationPoint = reader.ReadByteString() ?? [];
        Assert.NotEmpty(continuationPoint);   // 必须给续传点

        int refCount = reader.ReadInt32();
        Assert.Equal(1, refCount);

        // BrowseNext 取剩余
        (uint nextType, byte[] nextResponse) = await client.SendRequestAsync(533,
            BuildBrowseNext(token, 31, continuationPoint));
        Assert.Equal(536u, nextType);

        var nextReader = new OpcUaBinaryReader(nextResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref nextReader));
        Assert.Equal(1, nextReader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.Good, nextReader.ReadUInt32());
        Assert.Empty(nextReader.ReadByteString() ?? []);
        Assert.True(nextReader.ReadInt32() >= 1);
    }

    [Fact]
    public async Task BrowseNextWithUnknownContinuationPointReturnsInvalid()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] response) = await client.SendRequestAsync(533,
            BuildBrowseNext(token, 32, [1, 2, 3, 4]));
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.BadContinuationPointInvalid, reader.ReadUInt32());
    }

    [Fact]
    public async Task BrowseWithoutLimitReturnsNoContinuationPoint()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] response) = await client.SendRequestAsync(527,
            BuildBrowse(token, 33, OpcUaStandardNodes.ObjectsFolder));
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        reader.ReadUInt32();
        Assert.Empty(reader.ReadByteString() ?? []);
    }

    // ============ 订阅 ============

    [Fact]
    public async Task CreateSubscriptionReturnsIdAndRevisedParameters()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (uint typeId, byte[] response) = await client.SendRequestAsync(787,
            BuildCreateSubscription(token, 40, 250));
        Assert.Equal(790u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        uint subscriptionId = reader.ReadUInt32();
        Assert.True(subscriptionId > 0);
        Assert.Equal(250d, reader.ReadDouble());
        Assert.Equal(60u, reader.ReadUInt32());
        Assert.Equal(10u, reader.ReadUInt32());
    }

    [Fact]
    public async Task CreateSubscriptionWithoutSessionIsRejected()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (uint typeId, byte[] response) = await client.SendRequestAsync(787,
            BuildCreateSubscription(OpcUaNodeId.Numeric(1, 55555), 41));
        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task PublishWithoutSubscriptionReturnsBadNoSubscription()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, 42);
        writer.WriteInt32(0);

        (uint typeId, byte[] response) = await client.SendRequestAsync(826, buffer.WrittenSpan.ToArray());
        Assert.Equal(397u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadNoSubscription, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task SubscriptionDeliversDataChangeNotification()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] createSubResponse) = await client.SendRequestAsync(787,
            BuildCreateSubscription(token, 50, 100));
        var subReader = new OpcUaBinaryReader(createSubResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        (uint createItemsType, byte[] itemsResponse) = await client.SendRequestAsync(751,
            BuildCreateMonitoredItems(token, 51, subscriptionId, (_temperatureId, 4242)));
        Assert.Equal(754u, createItemsType);

        var itemsReader = new OpcUaBinaryReader(itemsResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref itemsReader));
        Assert.Equal(1, itemsReader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.Good, itemsReader.ReadUInt32());   // StatusCode
        uint monitoredItemId = itemsReader.ReadUInt32();
        Assert.True(monitoredItemId > 0);

        // 发 Publish（延迟响应）→ 等推送
        var publishBuffer = new ArrayBufferWriter<byte>(32);
        var pw = new OpcUaBinaryWriter(publishBuffer);
        MiniUaClient.WriteRequestHeader(ref pw, token, 52);
        pw.WriteInt32(0);
        await client.SendPublishRequestAsync(publishBuffer.WrittenSpan.ToArray());

        // 改值触发通知
        Assert.True(_server.UpdateValue(_temperatureId, 55.5));

        (uint publishType, byte[] publishBody, uint requestId) = await client.ReceivePushedResponseAsync();
        Assert.Equal(829u, publishType);

        var reader = new OpcUaBinaryReader(publishBody.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(subscriptionId, reader.ReadUInt32());       // SubscriptionId
        int available = reader.ReadInt32();                      // AvailableSequenceNumbers
        for (int i = 0; i < available; i++) reader.ReadUInt32();
        reader.ReadBoolean();                                    // MoreNotifications

        reader.ReadUInt32();                                     // NotificationMessage.SequenceNumber
        reader.ReadDateTime();                                   // PublishTime
        int dataCount = reader.ReadInt32();
        Assert.Equal(1, dataCount);

        // DataChangeNotification（ExtensionObject 811）
        OpcUaNodeId notificationTypeId = reader.ReadNodeId();
        Assert.Equal(OpcUaNodeId.Numeric(0, 811), notificationTypeId);
        Assert.Equal(1, reader.ReadByte());                      // encoding = 二进制体
        int bodyLength = reader.ReadInt32();
        Assert.True(bodyLength > 0);

        int monitoredCount = reader.ReadInt32();
        Assert.Equal(1, monitoredCount);
        Assert.Equal(4242u, reader.ReadUInt32());                // ClientHandle
        OpcUaDataValue value = reader.ReadDataValue();
        Assert.Equal(OpcUaStatusCodes.Good, value.StatusCode);
        Assert.Equal(55.5, (double)value.Value!.Scalar!);
        Assert.True(requestId > 0);
    }

    [Fact]
    public async Task DeleteSubscriptionsReturnsGoodAndRejectsUnknown()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] createSubResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 60));
        var subReader = new OpcUaBinaryReader(createSubResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        (uint typeId, byte[] response) = await client.SendRequestAsync(847,
            BuildDeleteSubscriptions(token, 61, subscriptionId, 99999));
        Assert.Equal(850u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(2, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
        Assert.Equal(OpcUaStatusCodes.BadSubscriptionIdInvalid, reader.ReadUInt32());
    }

    [Fact]
    public async Task CreateMonitoredItemsWithUnknownNodeReportsBadNodeIdUnknown()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] createSubResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 70));
        var subReader = new OpcUaBinaryReader(createSubResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        (_, byte[] itemsResponse) = await client.SendRequestAsync(751,
            BuildCreateMonitoredItems(token, 71, subscriptionId,
                (OpcUaNodeId.String(1, "NoSuchNode"), 1),
                (_pressureId, 2)));
        var reader = new OpcUaBinaryReader(itemsResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(2, reader.ReadInt32());

        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, reader.ReadUInt32());
        reader.ReadUInt32(); reader.ReadDouble(); reader.ReadUInt32();
        reader.ReadNodeId(); reader.ReadByte();   // FilterResult

        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
    }

    [Fact]
    public async Task DeleteMonitoredItemsRejectsUnknownId()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] createSubResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 80));
        var subReader = new OpcUaBinaryReader(createSubResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        (_, byte[] response) = await client.SendRequestAsync(781,
            BuildDeleteMonitoredItems(token, 81, subscriptionId, 12345));
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.BadMonitoredItemIdInvalid, reader.ReadUInt32());
    }

    [Fact]
    public async Task KeepAliveNotificationArrivesWithoutDataChange()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        // 100ms 间隔 × 2 保活 = 约 200ms 后发保活
        (_, byte[] createSubResponse) = await client.SendRequestAsync(787,
            BuildCreateSubscription(token, 90, 100));
        var subReader = new OpcUaBinaryReader(createSubResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        var publishBuffer = new ArrayBufferWriter<byte>(32);
        var pw = new OpcUaBinaryWriter(publishBuffer);
        MiniUaClient.WriteRequestHeader(ref pw, token, 91);
        pw.WriteInt32(0);
        await client.SendPublishRequestAsync(publishBuffer.WrittenSpan.ToArray());

        (uint publishType, byte[] publishBody, _) = await client.ReceivePushedResponseAsync();
        Assert.Equal(829u, publishType);

        var reader = new OpcUaBinaryReader(publishBody.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(subscriptionId, reader.ReadUInt32());
    }

    // ============ 外部写入事件 ============

    [Fact]
    public async Task ClientWriteRaisesValueWrittenByClient()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        var seen = new List<(OpcUaNodeId Id, OpcUaVariant Value)>();
        _server.ValueWrittenByClient += (id, value) => seen.Add((id, value));

        var buffer = new ArrayBufferWriter<byte>(64);
        var w = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref w, token, 130);
        w.WriteInt32(1);
        w.WriteNodeId(_pressureId);
        w.WriteUInt32(13);
        w.WriteString(null);
        w.WriteDataValue(OpcUaDataValue.Of(OpcUaVariant.FromDouble(77.5)));

        (uint typeId, _) = await client.SendRequestAsync(673, buffer.WrittenSpan.ToArray());
        Assert.Equal(676u, typeId);

        Assert.Single(seen);
        Assert.Equal(_pressureId, seen[0].Id);
        Assert.Equal(OpcUaBuiltInType.Double, seen[0].Value.Type);
        Assert.Equal(77.5, (double)seen[0].Value.Scalar!);
    }

    [Fact]
    public async Task ServerSideUpdateDoesNotRaiseValueWrittenByClient()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);
        _ = token;

        int count = 0;
        void Handler(OpcUaNodeId id, OpcUaVariant value) { _ = id; _ = value; count++; }
        _server.ValueWrittenByClient += Handler;
        try
        {
            Assert.True(_server.UpdateValue(_temperatureId, 12.5));
            Assert.Equal(0, count);   // 服务端自己更新不触发
        }
        finally
        {
            _server.ValueWrittenByClient -= Handler;
        }
    }

    [Fact]
    public async Task RejectedWriteDoesNotRaiseValueWrittenByClient()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        int count = 0;
        void Handler(OpcUaNodeId id, OpcUaVariant value) { _ = id; _ = value; count++; }
        _server.ValueWrittenByClient += Handler;
        try
        {
            // 只读点位：写入被拒，不应触发事件
            var buffer = new ArrayBufferWriter<byte>(64);
            var w = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref w, token, 131);
            w.WriteInt32(1);
            w.WriteNodeId(_temperatureId);
            w.WriteUInt32(13);
            w.WriteString(null);
            w.WriteDataValue(OpcUaDataValue.Of(OpcUaVariant.FromDouble(99.9)));

            await client.SendRequestAsync(673, buffer.WrittenSpan.ToArray());
            Assert.Equal(0, count);
        }
        finally
        {
            _server.ValueWrittenByClient -= Handler;
        }
    }

    [Fact]
    public async Task RaiseValueWrittenByClientInvokesSubscribers()
    {
        await using OpcUaServer server = new(new OpcUaServerOptions());
        int count = 0;
        server.ValueWrittenByClient += (id, value) => { _ = id; _ = value; count++; };
        server.RaiseValueWrittenByClient(OpcUaNodeId.Numeric(1, 1), OpcUaVariant.FromInt32(1));
        Assert.Equal(1, count);
        await Task.CompletedTask;
    }

    // ============ 资源限额（1.4.3） ============

    [Fact]
    public async Task PendingPublishQueueIsBounded()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxPendingPublishRequests = 3 };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        OpcUaNodeId token = await ActivateAsync(client);
        // 建订阅（不挂受监视项：不会有数据变化，Publish 会一直挂着）
        (uint subType, byte[] subResponse) = await client.SendRequestAsync(787,
            BuildCreateSubscription(token, 40, interval: 100_000));
        Assert.Equal(790u, subType);

        static byte[] PublishWithHeader(OpcUaNodeId token, uint handle)
        {
            var buffer = new ArrayBufferWriter<byte>(32);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, handle);
            writer.WriteInt32(0);   // 无 ack
            return buffer.WrittenSpan.ToArray();
        }

        // 前 3 个 Publish 被挂起（不读响应）。
        for (int i = 0; i < 3; i++)
        {
            await client.SendPublishRequestAsync(PublishWithHeader(token, 40 + (uint)i));
        }

        // 第 4 个应立刻回 ServiceFault + BadTooManyPublishRequests。
        (uint faultType, byte[] faultResponse) = await client.SendRequestAsync(826, PublishWithHeader(token, 44));
        Assert.Equal(397u, faultType);   // ServiceFault
        var reader = new OpcUaBinaryReader(faultResponse.AsSpan());
        uint status = MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(OpcUaStatusCodes.BadTooManyPublishRequests, status);
    }

    [Fact]
    public async Task ContinuationPointsAreBoundedPerConnection()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxContinuationPointsPerConnection = 1 };
        await using var server = new OpcUaServer(options);
        OpcUaNode root = server.AddressSpace.AddObject("R");
        for (int i = 0; i < 4; i++)
        {
            server.AddressSpace.AddObject($"C{i}", parent: root.NodeId);
        }
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        OpcUaNodeId token = await ActivateAsync(client);

        // 第一次分页：给续传点
        (_, byte[] first) = await client.SendRequestAsync(527,
            BuildBrowse(token, 50, root.NodeId, maxReferences: 1));
        var r1 = new OpcUaBinaryReader(first.AsSpan());
        MiniUaClient.SkipResponseHeader(ref r1);
        r1.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.Good, r1.ReadUInt32());
        byte[] cp = r1.ReadByteString() ?? [];
        Assert.NotEmpty(cp);

        // 第二次分页：续传点已满 → 回 BadNoContinuationPoints
        (_, byte[] second) = await client.SendRequestAsync(527,
            BuildBrowse(token, 51, root.NodeId, maxReferences: 1));
        var r2 = new OpcUaBinaryReader(second.AsSpan());
        MiniUaClient.SkipResponseHeader(ref r2);
        r2.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadNoContinuationPoints, r2.ReadUInt32());
    }

    [Fact]
    public async Task UserNameAuthOverPlaintextLogsWarning()
    {
        var captured = new List<string>();
        var options = new OpcUaServerOptions
        {
            Port = 0,
            UserName = "operator",
            Password = "s3cret",
            AllowAnonymous = false,
            Logger = new CapturingLogger(captured),
        };
        await using var server = new OpcUaServer(options);
        await server.StartAsync();

        Assert.Contains(captured, line => line.Contains("明文", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownTokenIdIsRejected()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        client.TokenIdForTest = 0xDEADBEEF;

        await Assert.ThrowsAsync<OpcUaDecodeException>(async () =>
            await client.SendRequestAsync(631, BuildRead(token, 61, _temperatureId)));
    }

    [Fact]
    public async Task SecureChannelTokenExpiresAfterLifetime()
    {
        var options = new OpcUaServerOptions { Port = 0, SecureChannelLifetimeMilliseconds = 100 };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        OpcUaNodeId token = await ActivateAsync(client);

        // 令牌生命周期 100ms：等它过期再发请求。
        await Task.Delay(250);

        await Assert.ThrowsAsync<OpcUaDecodeException>(async () =>
            await client.SendRequestAsync(631, BuildRead(token, 60, _temperatureId)));
    }

    [Fact]
    public async Task RepeatedCreateSessionOnOneConnectionReplacesOldSession()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        for (int i = 0; i < 5; i++)
        {
            (uint typeId, _) = await client.SendRequestAsync(461, BuildCreateSession());
            Assert.Equal(464u, typeId);
        }

        // 旧会话必须先摘掉：否则 _sessions 随 CreateSession 次数无界增长。
        Assert.Equal(1, _server.SessionCount);
    }

    [Fact]
    public async Task SessionCreationIsCapped()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxSessions = 3 };
        await using var server = new OpcUaServer(options);
        server.AddressSpace.AddObject("P");
        await server.StartAsync();

        // 用 3 条连接各建 1 个会话，第 4 条应被拒。
        var clients = new List<MiniUaClient>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                MiniUaClient c = await MiniUaClient.ConnectAsync(server.BoundPort);
                clients.Add(c);
                (uint t, _) = await c.SendRequestAsync(461, BuildCreateSession());
                Assert.Equal(464u, t);
            }
            Assert.Equal(3, server.SessionCount);

            await using MiniUaClient extra = await MiniUaClient.ConnectAsync(server.BoundPort);
            (uint faultType, byte[] response) = await extra.SendRequestAsync(461, BuildCreateSession());
            Assert.Equal(397u, faultType);   // ServiceFault
            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadTooManySessions, MiniUaClient.SkipResponseHeader(ref reader));
        }
        finally
        {
            foreach (MiniUaClient c in clients) await c.DisposeAsync();
        }
    }

    [Fact]
    public async Task SilentConnectionIsDroppedAfterHandshakeTimeout()
    {
        var options = new OpcUaServerOptions
        {
            Port = 0,
            HandshakeTimeoutMilliseconds = 150,
            MaxConcurrentConnections = 2,
        };
        await using var server = new OpcUaServer(options);
        await server.StartAsync();

        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.BoundPort);
        await Task.Delay(600);

        // 未发 HEL 的连接超时后必须被回收，否则两条空连接就能占满连接槽。
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task IdleConnectionIsDroppedAfterIdleTimeout()
    {
        var options = new OpcUaServerOptions { Port = 0, IdleTimeoutMilliseconds = 200 };
        await using var server = new OpcUaServer(options);
        server.AddressSpace.AddObject("P");
        await server.StartAsync();

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(server.BoundPort);
        OpcUaNodeId token = await ActivateAsync(client);
        Assert.Equal(1, server.ConnectionCount);

        await Task.Delay(600);

        Assert.Equal(0, server.ConnectionCount);
        // 连接已被服务端关闭：再发请求会读到 EOF（IOException）。
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await client.SendRequestAsync(631, BuildRead(token, 62, _temperatureId)));
    }

    /// <summary>把日志行收进列表的极简 ILogger。</summary>
    private sealed class CapturingLogger(List<string> lines) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Add(formatter(state, exception));
    }

    // ============ 并发与超时 ============

    [Fact]
    public async Task ConcurrentClientsReadAndWriteWithoutCorruption()
    {
        var tasks = new List<Task>();
        for (int i = 0; i < 8; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
                OpcUaNodeId token = await ActivateAsync(client);

                for (int n = 0; n < 20; n++)
                {
                    (uint typeId, byte[] response) = await client.SendRequestAsync(631,
                        BuildRead(token, (uint)(200 + n), _temperatureId));
                    Assert.Equal(634u, typeId);
                    var reader = new OpcUaBinaryReader(response.AsSpan());
                    Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
                    Assert.Equal(1, reader.ReadInt32());
                    Assert.Equal(OpcUaStatusCodes.Good, reader.ReadDataValue().StatusCode);
                }
                _ = index;
            }));
        }

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task ConcurrentUpdatesAndReadsAreConsistent()
    {
        int errors = 0;
        using var cts = new CancellationTokenSource();

        Task writer = Task.Run(async () =>
        {
            double v = 1.0;
            while (!cts.IsCancellationRequested)
            {
                _server.UpdateValue(_temperatureId, v);
                v += 0.1;
                await Task.Delay(2);
            }
        });

        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        for (int i = 0; i < 40; i++)
        {
            (_, byte[] response) = await client.SendRequestAsync(631, BuildRead(token, (uint)(300 + i), _temperatureId));
            var reader = new OpcUaBinaryReader(response.AsSpan());
            if (MiniUaClient.SkipResponseHeader(ref reader) != OpcUaStatusCodes.Good) errors++;
            reader.ReadInt32();
            OpcUaDataValue value = reader.ReadDataValue();
            if (value.Value?.Scalar is not double d || double.IsNaN(d)) errors++;
        }

        cts.Cancel();
        await writer;
        Assert.Equal(0, errors);
    }

    [Fact]
    public async Task SubscriptionPublishIsNotInterleavedWithConcurrentReads()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        (_, byte[] createSub) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 400, 50));
        var subReader = new OpcUaBinaryReader(createSub.AsSpan());
        MiniUaClient.SkipResponseHeader(ref subReader);
        uint subscriptionId = subReader.ReadUInt32();

        await client.SendRequestAsync(751, BuildCreateMonitoredItems(token, 401, subscriptionId, (_counterId, 1)));

        // 挂上 Publish，然后疯狂更新值 + 发普通读请求，验证帧不交错。
        var publishBuffer = new ArrayBufferWriter<byte>(32);
        var pw = new OpcUaBinaryWriter(publishBuffer);
        MiniUaClient.WriteRequestHeader(ref pw, token, 402);
        pw.WriteInt32(0);
        await client.SendPublishRequestAsync(publishBuffer.WrittenSpan.ToArray());

        Task updater = Task.Run(async () =>
        {
            for (int i = 0; i < 60; i++)
            {
                _server.UpdateValue(_counterId, i);
                await Task.Delay(5);
            }
        });

        for (int i = 0; i < 10; i++)
        {
            (uint typeId, _) = await client.SendRequestAsync(631, BuildRead(token, (uint)(410 + i), _temperatureId));
            Assert.Equal(634u, typeId);
        }

        await updater;
    }

    // ============ 解码错误不崩连接 ============

    [Fact]
    public async Task MalformedRequestReturnsServiceFaultAndKeepsConnectionAlive()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId token = await ActivateAsync(client);

        // 截断的 ReadRequest：声称 5 个节点却只给 0 字节
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, 100);
        writer.WriteDouble(0);
        writer.WriteUInt32(2);
        writer.WriteInt32(5);   // 声称 5 个，实际没有

        (uint typeId, byte[] response) = await client.SendRequestAsync(631, buffer.WrittenSpan.ToArray());
        Assert.Equal(397u, typeId);   // ServiceFault
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadDecodingError, MiniUaClient.SkipResponseHeader(ref reader));

        // 连接仍然可用
        (_, byte[] readResponse) = await client.SendRequestAsync(631, BuildRead(token, 101, _temperatureId));
        var readReader = new OpcUaBinaryReader(readResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref readReader));
    }

    // ============ 停机关闭连接 ============

    [Fact]
    public async Task StopAsyncClosesActiveConnections()
    {
        var server = new OpcUaServer(new OpcUaServerOptions { Port = 0 });
        await server.StartAsync();
        int port = server.BoundPort;

        MiniUaClient client = await MiniUaClient.ConnectAsync(port);
        OpcUaNodeId token = await ActivateAsync(client);
        Assert.Equal(1, server.SessionCount);

        await server.StopAsync();

        // 连接已关闭 → 读会失败（或空）
        bool failed = false;
        try
        {
            await client.SendRequestAsync(631, BuildRead(token, 110, _temperatureId));
        }
        catch (Exception)
        {
            failed = true;
        }
        Assert.True(failed);
        Assert.Equal(0, server.SessionCount);

        await client.DisposeAsync();
        await server.DisposeAsync();
    }
}
