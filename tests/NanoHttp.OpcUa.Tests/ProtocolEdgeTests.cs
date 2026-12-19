using System.Buffers;
using System.Buffers.Binary;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>协议级边界与剩余服务：订阅改/删、Republish、限额、错误帧、帧头解析。</summary>
public class ProtocolEdgeTests : IAsyncLifetime
{
    private OpcUaServer _server = null!;
    private int _port;
    private OpcUaNodeId _counterId;

    public async Task InitializeAsync()
    {
        _server = new OpcUaServer(new OpcUaServerOptions
        {
            ApplicationUri = "urn:nanohttp:edge-test",
            Port = 0,
            MaxOperationsPerRequest = 4,
        });
        OpcUaNode process = _server.AddressSpace.AddObject("Process");
        _counterId = OpcUaNodeId.String(1, "Counter");
        _server.AddressSpace.AddVariable("Counter", OpcUaBuiltInType.Int32, 1, writable: true,
            parent: process.NodeId, id: _counterId);
        _server.AddressSpace.AddVariable("Other", OpcUaBuiltInType.Int32, 2, parent: process.NodeId);

        await _server.StartAsync();
        _port = _server.BoundPort;
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    // ============ 会话准备 ============

    private static byte[] BuildCreateSession()
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, OpcUaNodeId.Null, 2);
        writer.WriteString("urn:test:client");
        writer.WriteString("urn:test:client:product");
        writer.WriteLocalizedText(new OpcUaLocalizedText("C"));
        writer.WriteUInt32(1);
        writer.WriteString(null);
        writer.WriteString(null);
        writer.WriteInt32(0);
        writer.WriteString(null);
        writer.WriteString(null);
        writer.WriteString("edge test");
        writer.WriteByteString([]);
        writer.WriteByteString([]);
        writer.WriteDouble(3_600_000);
        writer.WriteUInt32(0);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildActivateSession(OpcUaNodeId token)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, 3);
        writer.WriteString(null);
        writer.WriteInt32(-1);
        writer.WriteInt32(0);
        writer.WriteInt32(0);
        var body = new ArrayBufferWriter<byte>(16);
        new OpcUaBinaryWriter(body).WriteString("anonymous");
        writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 321), body.WrittenSpan);
        writer.WriteString(null);
        writer.WriteInt32(-1);
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task<(MiniUaClient Client, OpcUaNodeId Token)> ConnectAsync(int port)
    {
        MiniUaClient client = await MiniUaClient.ConnectAsync(port);

        (_, byte[] createResponse) = await client.SendRequestAsync(461, BuildCreateSession());
        var reader = new OpcUaBinaryReader(createResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadNodeId();
        OpcUaNodeId token = reader.ReadNodeId();

        (_, byte[] activateResponse) = await client.SendRequestAsync(467, BuildActivateSession(token));
        var activateReader = new OpcUaBinaryReader(activateResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref activateReader));

        return (client, token);
    }

    private static byte[] BuildCreateSubscription(OpcUaNodeId token, uint handle, double interval = 100)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, handle);
        writer.WriteDouble(interval);
        writer.WriteUInt32(60);
        writer.WriteUInt32(10);
        writer.WriteUInt32(0);
        writer.WriteBoolean(true);
        writer.WriteByte(1);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildCreateMonitoredItems(OpcUaNodeId token, uint handle, uint subscriptionId,
        params (OpcUaNodeId NodeId, uint ClientHandle)[] items)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, token, handle);
        writer.WriteUInt32(subscriptionId);
        writer.WriteUInt32(2);
        writer.WriteInt32(items.Length);
        foreach ((OpcUaNodeId nodeId, uint clientHandle) in items)
        {
            writer.WriteNodeId(nodeId);
            writer.WriteUInt32(13);
            writer.WriteString(null);
            writer.WriteQualifiedName(new OpcUaQualifiedName(0, null!));
            writer.WriteUInt32(2);
            writer.WriteUInt32(clientHandle);
            writer.WriteDouble(0);
            writer.WriteNodeId(OpcUaNodeId.Null);
            writer.WriteByte(0);
            writer.WriteUInt32(0);
            writer.WriteBoolean(true);
        }
        return buffer.WrittenSpan.ToArray();
    }

    // ============ 限额 ============

    [Fact]
    public async Task TooManyOperationsIsRejected()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            var buffer = new ArrayBufferWriter<byte>(128);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 10);
            writer.WriteDouble(0);
            writer.WriteUInt32(2);
            writer.WriteInt32(99);   // 超过 MaxOperationsPerRequest = 4

            (uint typeId, byte[] response) = await client.SendRequestAsync(631, buffer.WrittenSpan.ToArray());
            Assert.Equal(397u, typeId);
            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadTooManyOperations, MiniUaClient.SkipResponseHeader(ref reader));
        }
    }

    [Fact]
    public async Task NegativeOperationCountIsRejected()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            var buffer = new ArrayBufferWriter<byte>(64);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 11);
            writer.WriteDouble(0);
            writer.WriteUInt32(2);
            writer.WriteInt32(-1);

            (uint typeId, byte[] response) = await client.SendRequestAsync(631, buffer.WrittenSpan.ToArray());
            Assert.Equal(397u, typeId);
            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadTooManyOperations, MiniUaClient.SkipResponseHeader(ref reader));
        }
    }

    [Fact]
    public async Task InvalidTimestampsToReturnIsRejected()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            var buffer = new ArrayBufferWriter<byte>(64);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 12);
            writer.WriteDouble(0);
            writer.WriteUInt32(99);   // 非法
            writer.WriteInt32(0);

            (_, byte[] response) = await client.SendRequestAsync(631, buffer.WrittenSpan.ToArray());
            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadTimestampsToReturnInvalid, MiniUaClient.SkipResponseHeader(ref reader));
        }
    }

    // ============ 订阅：Modify / SetPublishingMode / ModifyMonitoredItems / Republish ============

    [Fact]
    public async Task ModifySubscriptionUpdatesParameters()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            (_, byte[] createResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 20, 100));
            var subReader = new OpcUaBinaryReader(createResponse.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader);
            uint subscriptionId = subReader.ReadUInt32();

            var buffer = new ArrayBufferWriter<byte>(64);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 21);
            writer.WriteUInt32(subscriptionId);
            writer.WriteDouble(500);
            writer.WriteUInt32(120);
            writer.WriteUInt32(20);
            writer.WriteUInt32(5);
            writer.WriteByte(3);

            (uint typeId, byte[] response) = await client.SendRequestAsync(793, buffer.WrittenSpan.ToArray());
            Assert.Equal(796u, typeId);

            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
            Assert.Equal(500d, reader.ReadDouble());
            Assert.Equal(120u, reader.ReadUInt32());
            Assert.Equal(20u, reader.ReadUInt32());
        }
    }

    [Fact]
    public async Task ModifySubscriptionForUnknownIdIsRejected()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            var buffer = new ArrayBufferWriter<byte>(64);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 22);
            writer.WriteUInt32(987654);
            writer.WriteDouble(100);
            writer.WriteUInt32(60);
            writer.WriteUInt32(10);
            writer.WriteUInt32(0);
            writer.WriteByte(0);

            (uint typeId, byte[] response) = await client.SendRequestAsync(793, buffer.WrittenSpan.ToArray());
            Assert.Equal(397u, typeId);
            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadSubscriptionIdInvalid, MiniUaClient.SkipResponseHeader(ref reader));
        }
    }

    [Fact]
    public async Task SetPublishingModeTogglesAndReportsPerIdStatus()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            (_, byte[] createResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 30));
            var subReader = new OpcUaBinaryReader(createResponse.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader);
            uint subscriptionId = subReader.ReadUInt32();

            var buffer = new ArrayBufferWriter<byte>(64);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 31);
            writer.WriteBoolean(false);
            writer.WriteInt32(2);
            writer.WriteUInt32(subscriptionId);
            writer.WriteUInt32(555555);

            (uint typeId, byte[] response) = await client.SendRequestAsync(799, buffer.WrittenSpan.ToArray());
            Assert.Equal(802u, typeId);

            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
            Assert.Equal(2, reader.ReadInt32());
            Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
            Assert.Equal(OpcUaStatusCodes.BadSubscriptionIdInvalid, reader.ReadUInt32());
        }
    }

    [Fact]
    public async Task ModifyMonitoredItemsUpdatesSamplingAndReportsUnknown()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            (_, byte[] createResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 40));
            var subReader = new OpcUaBinaryReader(createResponse.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader);
            uint subscriptionId = subReader.ReadUInt32();

            (_, byte[] itemsResponse) = await client.SendRequestAsync(751,
                BuildCreateMonitoredItems(token, 41, subscriptionId, (_counterId, 1)));
            var itemsReader = new OpcUaBinaryReader(itemsResponse.AsSpan());
            MiniUaClient.SkipResponseHeader(ref itemsReader);
            itemsReader.ReadInt32();
            itemsReader.ReadUInt32();
            uint monitoredItemId = itemsReader.ReadUInt32();

            var buffer = new ArrayBufferWriter<byte>(128);
            var writer = new OpcUaBinaryWriter(buffer);
            MiniUaClient.WriteRequestHeader(ref writer, token, 42);
            writer.WriteUInt32(subscriptionId);
            writer.WriteUInt32(2);
            writer.WriteInt32(2);
            // 第一项：已存在
            writer.WriteUInt32(monitoredItemId);
            writer.WriteUInt32(1);
            writer.WriteDouble(250);
            writer.WriteNodeId(OpcUaNodeId.Null);
            writer.WriteByte(0);
            writer.WriteUInt32(4);
            writer.WriteBoolean(true);
            // 第二项：不存在
            writer.WriteUInt32(999999);
            writer.WriteUInt32(2);
            writer.WriteDouble(100);
            writer.WriteNodeId(OpcUaNodeId.Null);
            writer.WriteByte(0);
            writer.WriteUInt32(0);
            writer.WriteBoolean(true);

            (uint typeId, byte[] response) = await client.SendRequestAsync(763, buffer.WrittenSpan.ToArray());
            Assert.Equal(766u, typeId);

            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
            Assert.Equal(2, reader.ReadInt32());

            Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
            Assert.Equal(monitoredItemId, reader.ReadUInt32());
            Assert.Equal(250d, reader.ReadDouble());
            Assert.Equal(4u, reader.ReadUInt32());
            reader.ReadNodeId(); reader.ReadByte();   // FilterResult

            Assert.Equal(OpcUaStatusCodes.BadMonitoredItemIdInvalid, reader.ReadUInt32());
        }
    }

    [Fact]
    public async Task RepublishReturnsStoredNotificationOrBadMessageNotAvailable()
    {
        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(_port);
        await using (client)
        {
            (_, byte[] createResponse) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 50, 100));
            var subReader = new OpcUaBinaryReader(createResponse.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader);
            uint subscriptionId = subReader.ReadUInt32();

            await client.SendRequestAsync(751,
                BuildCreateMonitoredItems(token, 51, subscriptionId, (_counterId, 7)));

            var publishBuffer = new ArrayBufferWriter<byte>(32);
            var pw = new OpcUaBinaryWriter(publishBuffer);
            MiniUaClient.WriteRequestHeader(ref pw, token, 52);
            pw.WriteInt32(0);
            await client.SendPublishRequestAsync(publishBuffer.WrittenSpan.ToArray());

            Assert.True(_server.UpdateValue(_counterId, 42));
            (_, byte[] publishBody, _) = await client.ReceivePushedResponseAsync();
            var publishReader = new OpcUaBinaryReader(publishBody.AsSpan());
            MiniUaClient.SkipResponseHeader(ref publishReader);
            publishReader.ReadUInt32();       // SubscriptionId
            int available = publishReader.ReadInt32();
            uint firstSequence = 0;
            for (int i = 0; i < available; i++)
            {
                uint seq = publishReader.ReadUInt32();
                if (i == 0) firstSequence = seq;
            }

            // Republish 该序列号
            var republishBuffer = new ArrayBufferWriter<byte>(32);
            var rw = new OpcUaBinaryWriter(republishBuffer);
            MiniUaClient.WriteRequestHeader(ref rw, token, 53);
            rw.WriteUInt32(subscriptionId);
            rw.WriteUInt32(firstSequence);

            (uint typeId, byte[] response) = await client.SendRequestAsync(832, republishBuffer.WrittenSpan.ToArray());
            Assert.Equal(835u, typeId);

            var reader = new OpcUaBinaryReader(response.AsSpan());
            Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
            Assert.Equal(firstSequence, reader.ReadUInt32());   // NotificationMessage.SequenceNumber

            // 不存在的序列号 → BadMessageNotAvailable
            var missingBuffer = new ArrayBufferWriter<byte>(32);
            var mw = new OpcUaBinaryWriter(missingBuffer);
            MiniUaClient.WriteRequestHeader(ref mw, token, 54);
            mw.WriteUInt32(subscriptionId);
            mw.WriteUInt32(999999);

            (uint missingType, byte[] missingResponse) = await client.SendRequestAsync(832, missingBuffer.WrittenSpan.ToArray());
            Assert.Equal(397u, missingType);
            var missingReader = new OpcUaBinaryReader(missingResponse.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadMessageNotAvailable, MiniUaClient.SkipResponseHeader(ref missingReader));
        }
    }

    [Fact]
    public async Task TooManySubscriptionsPerSessionIsRejected()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxSubscriptionsPerSession = 2 };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(server.BoundPort);
        await using (client)
        {
            (_, byte[] r1) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 60));
            (_, byte[] r2) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 61));

            (uint typeId, byte[] r3) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 62));
            Assert.Equal(397u, typeId);
            var reader = new OpcUaBinaryReader(r3.AsSpan());
            Assert.Equal(OpcUaStatusCodes.BadTooManySubscriptions, MiniUaClient.SkipResponseHeader(ref reader));

            // 删掉一个后可以再建
            var subReader = new OpcUaBinaryReader(r1.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader);
            uint first = subReader.ReadUInt32();

            var deleteBuffer = new ArrayBufferWriter<byte>(32);
            var dw = new OpcUaBinaryWriter(deleteBuffer);
            MiniUaClient.WriteRequestHeader(ref dw, token, 63);
            dw.WriteInt32(1);
            dw.WriteUInt32(first);
            await client.SendRequestAsync(847, deleteBuffer.WrittenSpan.ToArray());

            (uint typeId4, byte[] r4) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 64));
            Assert.Equal(790u, typeId4);

            var subReader2 = new OpcUaBinaryReader(r2.AsSpan());
            MiniUaClient.SkipResponseHeader(ref subReader2);
            _ = r4;
        }
    }

    [Fact]
    public async Task MonitoredItemsOverLimitIsRejected()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxMonitoredItemsPerSubscription = 2 };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        OpcUaNodeId id = OpcUaNodeId.String(1, "V");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId, id: id);
        await server.StartAsync();

        (MiniUaClient client, OpcUaNodeId token) = await ConnectAsync(server.BoundPort);
        await using (client)
        {
            (_, byte[] sub) = await client.SendRequestAsync(787, BuildCreateSubscription(token, 700));
            var sr = new OpcUaBinaryReader(sub.AsSpan());
            MiniUaClient.SkipResponseHeader(ref sr);
            uint subId = sr.ReadUInt32();

            (_, byte[] items) = await client.SendRequestAsync(751,
                BuildCreateMonitoredItems(token, 701, subId, (id, 1), (id, 2), (id, 3)));
            var ir = new OpcUaBinaryReader(items.AsSpan());
            MiniUaClient.SkipResponseHeader(ref ir);
            Assert.Equal(3, ir.ReadInt32());

            Assert.Equal(OpcUaStatusCodes.Good, ir.ReadUInt32());
            ir.ReadUInt32(); ir.ReadDouble(); ir.ReadUInt32(); ir.ReadNodeId(); ir.ReadByte();
            Assert.Equal(OpcUaStatusCodes.Good, ir.ReadUInt32());
            ir.ReadUInt32(); ir.ReadDouble(); ir.ReadUInt32(); ir.ReadNodeId(); ir.ReadByte();

            // 第 3 个超过 MaxMonitoredItemsPerSubscription = 2
            Assert.Equal(OpcUaStatusCodes.BadTooManyMonitoredItems, ir.ReadUInt32());
        }
    }

    // ============ 帧头与错误帧 ============

    [Fact]
    public async Task UnknownMessageTypeIsRejectedWithErrorFrame()
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _port);
        using System.Net.Sockets.NetworkStream stream = tcp.GetStream();

        // 非法三字符类型
        byte[] frame = new byte[16];
        frame[0] = (byte)'X'; frame[1] = (byte)'X'; frame[2] = (byte)'X'; frame[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), 16);
        await stream.WriteAsync(frame);
        await stream.FlushAsync();

        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        Assert.Equal("ERR", $"{(char)head[0]}{(char)head[1]}{(char)head[2]}");
    }

    [Fact]
    public async Task OversizedFrameIsRejectedWithErrorFrame()
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _port);
        using System.Net.Sockets.NetworkStream stream = tcp.GetStream();

        byte[] frame = new byte[8];
        frame[0] = (byte)'H'; frame[1] = (byte)'E'; frame[2] = (byte)'L'; frame[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), 100 * 1024 * 1024);   // 远超 MaxMessageSize
        await stream.WriteAsync(frame);
        await stream.FlushAsync();

        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        Assert.Equal("ERR", $"{(char)head[0]}{(char)head[1]}{(char)head[2]}");
    }

    [Fact]
    public async Task UnsupportedProtocolVersionIsRejected()
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _port);
        using System.Net.Sockets.NetworkStream stream = tcp.GetStream();

        var body = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteUInt32(1);          // ProtocolVersion = 1（只支持 0）
        writer.WriteUInt32(65536);
        writer.WriteUInt32(65536);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);
        writer.WriteString("opc.tcp://127.0.0.1");

        byte[] payload = body.WrittenSpan.ToArray();
        byte[] frame = new byte[8 + payload.Length];
        frame[0] = (byte)'H'; frame[1] = (byte)'E'; frame[2] = (byte)'L'; frame[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), frame.Length);
        payload.CopyTo(frame.AsSpan(8));

        await stream.WriteAsync(frame);
        await stream.FlushAsync();

        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        Assert.Equal("ERR", $"{(char)head[0]}{(char)head[1]}{(char)head[2]}");
    }

    [Fact]
    public async Task WrongSecurityPolicyInOpnIsRejected()
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", _port);
        using System.Net.Sockets.NetworkStream stream = tcp.GetStream();

        // HEL
        var hel = new ArrayBufferWriter<byte>(64);
        var hw = new OpcUaBinaryWriter(hel);
        hw.WriteUInt32(0); hw.WriteUInt32(65536); hw.WriteUInt32(65536);
        hw.WriteUInt32(0); hw.WriteUInt32(0); hw.WriteString("opc.tcp://127.0.0.1");
        await SendFrameAsync(stream, "HEL", hel.WrittenSpan.ToArray(), channel: null);
        await ReadFullFrameAsync(stream);

        // OPN 用 Basic256
        var opn = new ArrayBufferWriter<byte>(128);
        var ow = new OpcUaBinaryWriter(opn);
        ow.WriteString("http://opcfoundation.org/UA/SecurityPolicy#Basic256");
        ow.WriteInt32(-1);
        ow.WriteInt32(-1);
        ow.WriteUInt32(1);
        ow.WriteUInt32(1);
        ow.WriteNodeId(OpcUaNodeId.Numeric(0, 446));
        MiniUaClient.WriteRequestHeader(ref ow, OpcUaNodeId.Null, 1);
        ow.WriteUInt32(0);
        ow.WriteUInt32(0);
        ow.WriteUInt32(1);
        ow.WriteInt32(0);
        ow.WriteUInt32(3_600_000);

        await SendFrameAsync(stream, "OPN", opn.WrittenSpan.ToArray(), channel: 0u);
        byte[] head = await ReadFrameHeadAsync(stream);
        Assert.Equal("ERR", $"{(char)head[0]}{(char)head[1]}{(char)head[2]}");
    }

    private static async Task SendFrameAsync(System.Net.Sockets.NetworkStream stream, string code, byte[] body, uint? channel)
    {
        bool hasChannel = code is "OPN" or "MSG" or "CLO";
        int headerLength = hasChannel ? 12 : 8;
        byte[] frame = new byte[headerLength + body.Length];
        frame[0] = (byte)code[0]; frame[1] = (byte)code[1]; frame[2] = (byte)code[2]; frame[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), frame.Length);
        if (hasChannel) BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), channel ?? 0);
        body.CopyTo(frame.AsSpan(headerLength));
        await stream.WriteAsync(frame);
        await stream.FlushAsync();
    }

    private static async Task<byte[]> ReadFrameHeadAsync(System.Net.Sockets.NetworkStream stream)
    {
        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        return head;
    }

    /// <summary>读一整帧（头 + 体），返回头 8 字节。</summary>
    private static async Task<byte[]> ReadFullFrameAsync(System.Net.Sockets.NetworkStream stream)
    {
        byte[] head = new byte[8];
        await stream.ReadExactlyAsync(head);
        int size = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        byte[] rest = new byte[size - 8];
        await stream.ReadExactlyAsync(rest);
        return head;
    }

    // ============ 多客户端与连接数 ============

    [Fact]
    public async Task MaxConcurrentConnectionsRejectsExtraClients()
    {
        var options = new OpcUaServerOptions { Port = 0, MaxConcurrentConnections = 1 };
        await using var server = new OpcUaServer(options);
        OpcUaNode process = server.AddressSpace.AddObject("P");
        server.AddressSpace.AddVariable("V", OpcUaBuiltInType.Int32, 1, parent: process.NodeId);
        await server.StartAsync();

        (MiniUaClient first, OpcUaNodeId token) = await ConnectAsync(server.BoundPort);
        await using (first)
        {
            await Task.Delay(100);   // 让服务端计数到 1

            using var second = new System.Net.Sockets.TcpClient();
            await second.ConnectAsync("127.0.0.1", server.BoundPort);
            await Task.Delay(100);

            // 服务端会直接关掉第二条连接 → 读返回 0
            byte[] buffer = new byte[16];
            var stream = second.GetStream();
            stream.ReadTimeout = 2000;
            int read = await stream.ReadAsync(buffer);
            Assert.Equal(0, read);
        }
    }
}
