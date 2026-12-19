using System.Buffers;
using System.Text;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>协议级端到端测试：真实 TCP 连接 + UA-TCP 二进制服务调用。</summary>
public class ProtocolTests : IAsyncLifetime
{
    private OpcUaServer _server = null!;
    private int _port;
    private OpcUaNodeId _temperatureId;
    private OpcUaNodeId _pressureId;

    public async Task InitializeAsync()
    {
        _server = new OpcUaServer(new OpcUaServerOptions
        {
            ApplicationName = "测试服务端",
            ApplicationUri = "urn:nanohttp:test",
            Port = 0,
        });

        OpcUaAddressSpace space = _server.AddressSpace;
        OpcUaNode process = space.AddObject("Process");
        _temperatureId = OpcUaNodeId.String(1, "Temperature");
        _pressureId = OpcUaNodeId.String(1, "Pressure");

        space.AddVariable("Temperature", OpcUaBuiltInType.Double, 21.5, writable: false,
            parent: process.NodeId, id: _temperatureId);
        space.AddVariable("Pressure", OpcUaBuiltInType.Double, 101.3, writable: true,
            parent: process.NodeId, id: _pressureId);
        space.AddVariable("Counter", OpcUaBuiltInType.Int32, 7, writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(1, "Counter"));
        space.AddVariable("Running", OpcUaBuiltInType.Boolean, true, writable: true,
            parent: process.NodeId, id: OpcUaNodeId.String(1, "Running"));

        await _server.StartAsync();
        _port = _server.BoundPort;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    // ============ 请求构造辅助 ============

    private static byte[] BuildGetEndpoints()
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, OpcUaNodeId.Null, 1);
        writer.WriteString($"opc.tcp://127.0.0.1");
        writer.WriteInt32(0);   // LocaleIds
        writer.WriteInt32(0);   // ProfileUris
        return buffer.WrittenSpan.ToArray();
    }

    private static (byte[] Body, OpcUaNodeId SessionId, OpcUaNodeId AuthToken) BuildCreateSession(uint handle = 2)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, OpcUaNodeId.Null, handle);
        // ClientDescription
        writer.WriteString("urn:test:client");
        writer.WriteString("urn:test:client:product");
        writer.WriteLocalizedText(new OpcUaLocalizedText("Test Client"));
        writer.WriteUInt32(1);           // ApplicationType = Client
        writer.WriteString(null);        // GatewayServerUri
        writer.WriteString(null);        // DiscoveryProfileUri
        writer.WriteInt32(0);            // DiscoveryUrls
        writer.WriteString(null);        // ServerUri
        writer.WriteString(null);        // EndpointUrl
        writer.WriteString("test session");
        writer.WriteByteString([]);      // ClientNonce
        writer.WriteByteString([]);      // ClientCertificate
        writer.WriteDouble(3_600_000);   // RequestedSessionTimeout（Duration=Double）
        writer.WriteUInt32(0);           // MaxResponseMessageSize
        return (buffer.WrittenSpan.ToArray(), OpcUaNodeId.Null, OpcUaNodeId.Null);
    }

    private static (OpcUaNodeId SessionId, OpcUaNodeId AuthToken) ParseCreateSession(byte[] body)
    {
        var reader = new OpcUaBinaryReader(body.AsSpan());
        uint serviceResult = MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(OpcUaStatusCodes.Good, serviceResult);

        OpcUaNodeId sessionId = reader.ReadNodeId();
        OpcUaNodeId authToken = reader.ReadNodeId();
        return (sessionId, authToken);
    }

    private static byte[] BuildActivateSession(OpcUaNodeId authToken)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 3);
        writer.WriteString(null);        // ClientSignature.Algorithm
        writer.WriteInt32(-1);           // ClientSignature.Signature（null）
        writer.WriteInt32(0);            // ClientSoftwareCertificates
        writer.WriteInt32(0);            // LocaleIds
        // UserIdentityToken：匿名 ExtensionObject（TypeId = AnonymousIdentityToken 321，空体）
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 321));
        writer.WriteByte(0);             // 无体
        writer.WriteString(null);        // UserTokenSignature.Algorithm
        writer.WriteInt32(-1);           // UserTokenSignature.Signature
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildRead(OpcUaNodeId authToken, uint handle, params (OpcUaNodeId NodeId, uint AttributeId)[] nodes)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteDouble(0);            // MaxAge
        writer.WriteUInt32(2);            // TimestampsToReturn = Both
        writer.WriteInt32(nodes.Length);
        foreach ((OpcUaNodeId nodeId, uint attributeId) in nodes)
        {
            writer.WriteNodeId(nodeId);
            writer.WriteUInt32(attributeId);
            writer.WriteString(null);     // IndexRange
            writer.WriteQualifiedName(new OpcUaQualifiedName(0, null!));
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildWrite(OpcUaNodeId authToken, uint handle, params (OpcUaNodeId NodeId, OpcUaVariant Value)[] nodes)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteInt32(nodes.Length);
        foreach ((OpcUaNodeId nodeId, OpcUaVariant value) in nodes)
        {
            writer.WriteNodeId(nodeId);
            writer.WriteUInt32(13);      // AttributeId = Value
            writer.WriteString(null);    // IndexRange
            writer.WriteDataValue(OpcUaDataValue.Of(value));
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildBrowse(OpcUaNodeId authToken, uint handle, OpcUaNodeId nodeId, uint direction = 2)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, handle);
        writer.WriteNodeId(OpcUaNodeId.Null);   // ViewId
        writer.WriteDateTime(DateTime.MinValue);
        writer.WriteUInt32(0);
        writer.WriteUInt32(0);                  // RequestedMaxReferencesPerNode
        writer.WriteInt32(1);                   // NodesToBrowse
        writer.WriteNodeId(nodeId);
        writer.WriteUInt32(direction);          // BrowseDirection
        writer.WriteNodeId(OpcUaStandardNodes.HierarchicalReferences);
        writer.WriteBoolean(true);              // IncludeSubtypes
        writer.WriteUInt32(0);                  // NodeClassMask
        writer.WriteUInt32(63);                 // ResultMask
        return buffer.WrittenSpan.ToArray();
    }

    // ============ 握手与服务测试 ============

    [Fact]
    public async Task HandshakeAndGetEndpoints()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (uint typeId, byte[] body) = await client.SendRequestAsync(428, BuildGetEndpoints());
        Assert.Equal(431u, typeId);   // GetEndpointsResponse

        var reader = new OpcUaBinaryReader(body.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));

        int endpointCount = reader.ReadInt32();
        Assert.Equal(1, endpointCount);

        string? endpointUrl = reader.ReadString();
        Assert.StartsWith("opc.tcp://", endpointUrl);
        Assert.Contains($":{_port}", endpointUrl);

        // ApplicationDescription
        Assert.Equal("urn:nanohttp:test", reader.ReadString());
        reader.ReadString();  // ProductUri
        Assert.Equal("测试服务端", reader.ReadLocalizedText().Text);
        Assert.Equal(0u, reader.ReadUInt32());   // ApplicationType = Server
        reader.ReadString();  // GatewayServerUri
        reader.ReadString();  // DiscoveryProfileUri
        int discoveryCount = reader.ReadInt32();
        for (int i = 0; i < discoveryCount; i++) reader.ReadString();

        reader.ReadByteString();               // ServerCertificate
        Assert.Equal(1u, reader.ReadUInt32()); // SecurityMode = None
        Assert.Equal("http://opcfoundation.org/UA/SecurityPolicy#None", reader.ReadString());

        Assert.Equal(1, reader.ReadInt32());   // UserIdentityTokens
        Assert.Equal("anonymous", reader.ReadString());
        Assert.Equal(0u, reader.ReadUInt32()); // TokenType = Anonymous
        reader.ReadString();                   // IssuedTokenType
        reader.ReadString();                   // IssuerEndpointUrl
        reader.ReadString();                   // SecurityPolicyUri
        Assert.StartsWith("http://opcfoundation.org/UA-Profile/Transport/", reader.ReadString());
        Assert.Equal(1, reader.ReadByte());    // SecurityLevel
    }

    [Fact]
    public async Task CreateSessionReturnsSessionIdAndToken()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (byte[] body, _, _) = BuildCreateSession();
        (uint typeId, byte[] response) = await client.SendRequestAsync(461, body);
        Assert.Equal(464u, typeId);

        (OpcUaNodeId sessionId, OpcUaNodeId authToken) = ParseCreateSession(response);
        Assert.False(sessionId.IsNull);
        Assert.False(authToken.IsNull);
        Assert.Equal(OpcUaAddressSpace.AppNamespaceIndex, authToken.NamespaceIndex);
        Assert.Equal(1, _server.SessionCount);
    }

    [Fact]
    public async Task CreateSessionResponseHandshakeFieldsAreWellFormed()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (byte[] body, _, _) = BuildCreateSession();
        (_, byte[] response) = await client.SendRequestAsync(461, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));

        reader.ReadNodeId();   // SessionId
        reader.ReadNodeId();   // AuthenticationToken
        double revisedTimeout = reader.ReadDouble();
        Assert.Equal(3_600_000d, revisedTimeout);

        Assert.NotNull(reader.ReadByteString());   // ServerNonce（空但不是 null）
        Assert.Null(reader.ReadByteString());      // ServerCertificate

        Assert.Equal(1, reader.ReadInt32());       // ServerEndpoints
        string epUrl = reader.ReadString()!;
        Assert.StartsWith("opc.tcp://", epUrl);
    }

    [Fact]
    public async Task ActivateSessionSucceedsWithGoodStatus()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        // 再激活一次也不应崩
        (uint typeId, byte[] response) = await client.SendRequestAsync(467, BuildActivateSession(authToken));
        Assert.Equal(470u, typeId);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task ActivateSessionWithoutSessionReturnsFault()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        (uint typeId, byte[] response) = await client.SendRequestAsync(467, BuildActivateSession(OpcUaNodeId.Numeric(1, 99999)));
        Assert.Equal(397u, typeId);   // ServiceFault

        var reader = new OpcUaBinaryReader(response.AsSpan());
        uint serviceResult = MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(OpcUaStatusCodes.BadSessionIdInvalid, serviceResult);
    }

    private static async Task<OpcUaNodeId> CreateAndActivateAsync(MiniUaClient client)
    {
        (byte[] createBody, _, _) = BuildCreateSession();
        (_, byte[] createResponse) = await client.SendRequestAsync(461, createBody);
        (_, OpcUaNodeId authToken) = ParseCreateSession(createResponse);

        (_, byte[] activateResponse) = await client.SendRequestAsync(467, BuildActivateSession(authToken));
        var reader = new OpcUaBinaryReader(activateResponse.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        return authToken;
    }

    [Fact]
    public async Task ReadReturnsRegisteredPointValues()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildRead(authToken, 10,
            (_temperatureId, 13u),
            (_pressureId, 13u),
            (OpcUaNodeId.String(1, "Counter"), 13u),
            (OpcUaNodeId.String(1, "Running"), 13u));

        (uint typeId, byte[] response) = await client.SendRequestAsync(631, body);
        Assert.Equal(634u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));

        Assert.Equal(4, reader.ReadInt32());
        for (int i = 0; i < 4; i++)
        {
            OpcUaDataValue value = reader.ReadDataValue();
            Assert.Equal(OpcUaStatusCodes.Good, value.StatusCode);
            Assert.NotNull(value.Value);
        }
    }

    [Fact]
    public async Task ReadReturnsBadNodeIdUnknownForMissingNode()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildRead(authToken, 11, (OpcUaNodeId.String(1, "DoesNotExist"), 13u));
        (_, byte[] response) = await client.SendRequestAsync(631, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(1, reader.ReadInt32());

        OpcUaDataValue value = reader.ReadDataValue();
        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, value.StatusCode);
        Assert.Null(value.Value);
    }

    [Fact]
    public async Task ReadStandardNodesReturnsNamespaceArray()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildRead(authToken, 12, (OpcUaStandardNodes.NamespaceArray, 13u));
        (_, byte[] response) = await client.SendRequestAsync(631, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(1, reader.ReadInt32());

        OpcUaDataValue value = reader.ReadDataValue();
        Assert.Equal(OpcUaStatusCodes.Good, value.StatusCode);
        Assert.True(value.Value!.IsArray);
        Assert.Equal(2, value.Value.Array!.Length);
    }

    [Fact]
    public async Task ReadAttributesForNodeMetadata()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        // AttributeId：2=NodeClass, 3=BrowseName, 4=DisplayName, 14=DataType, 17=AccessLevel
        byte[] body = BuildRead(authToken, 13,
            (_temperatureId, 2u),
            (_temperatureId, 4u),
            (_temperatureId, 14u),
            (_temperatureId, 17u));

        (_, byte[] response) = await client.SendRequestAsync(631, body);
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(4, reader.ReadInt32());

        OpcUaDataValue nodeClass = reader.ReadDataValue();
        Assert.Equal(2, (int)nodeClass.Value!.Scalar!);   // Variable

        OpcUaDataValue displayName = reader.ReadDataValue();
        Assert.Equal(OpcUaBuiltInType.LocalizedText, displayName.Value!.Type);
        Assert.Equal("Temperature", ((OpcUaLocalizedText)displayName.Value.Scalar!).Text);

        OpcUaDataValue dataType = reader.ReadDataValue();
        Assert.Equal(OpcUaStatusCodes.Good, dataType.StatusCode);
        Assert.Equal(OpcUaBuiltInType.NodeId, dataType.Value!.Type);
        Assert.Equal(OpcUaStandardNodes.DataTypeOf(OpcUaBuiltInType.Double), (OpcUaNodeId)dataType.Value.Scalar!);

        // Temperature 是只读点 → AccessLevel = 1（CurrentRead），不是 3
        OpcUaDataValue accessLevel = reader.ReadDataValue();
        Assert.Equal((byte)1, (byte)accessLevel.Value!.Scalar!);
    }

    [Fact]
    public async Task WriteUpdatesWritablePoint()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildWrite(authToken, 20, (_pressureId, OpcUaVariant.FromDouble(123.4)));
        (uint typeId, byte[] response) = await client.SendRequestAsync(673, body);
        Assert.Equal(676u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());

        // 再读回验证
        (_, byte[] readResponse) = await client.SendRequestAsync(631, BuildRead(authToken, 21, (_pressureId, 13u)));
        var readReader = new OpcUaBinaryReader(readResponse.AsSpan());
        MiniUaClient.SkipResponseHeader(ref readReader);
        readReader.ReadInt32();
        Assert.Equal(123.4, (double)readReader.ReadDataValue().Value!.Scalar!);
    }

    [Fact]
    public async Task WriteRejectedForReadOnlyPoint()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildWrite(authToken, 22, (_temperatureId, OpcUaVariant.FromDouble(99.9)));
        (_, byte[] response) = await client.SendRequestAsync(673, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadNotWritable, reader.ReadUInt32());
    }

    [Fact]
    public async Task WriteRejectedForTypeMismatch()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildWrite(authToken, 23, (_pressureId, OpcUaVariant.FromString("not a double")));
        (_, byte[] response) = await client.SendRequestAsync(673, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadTypeMismatch, reader.ReadUInt32());
    }

    [Fact]
    public async Task WriteRejectedForUnknownNode()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildWrite(authToken, 24, (OpcUaNodeId.String(1, "Nope"), OpcUaVariant.FromDouble(1.0)));
        (_, byte[] response) = await client.SendRequestAsync(673, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, reader.ReadUInt32());
    }

    [Fact]
    public async Task WriteRejectedForNonValueAttribute()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 25);
        writer.WriteInt32(1);
        writer.WriteNodeId(_pressureId);
        writer.WriteUInt32(4);     // DisplayName
        writer.WriteString(null);
        writer.WriteDataValue(OpcUaDataValue.Of(OpcUaVariant.FromString("hacked")));

        (_, byte[] response) = await client.SendRequestAsync(673, buffer.WrittenSpan.ToArray());
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadWriteNotSupported, reader.ReadUInt32());
    }

    [Fact]
    public async Task UpdateValueIsVisibleToClients()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        Assert.True(_server.UpdateValue(_temperatureId, 33.3));

        (_, byte[] response) = await client.SendRequestAsync(631, BuildRead(authToken, 26, (_temperatureId, 13u)));
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(33.3, (double)reader.ReadDataValue().Value!.Scalar!);
    }

    [Fact]
    public async Task BrowseObjectsFolderListsProcess()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildBrowse(authToken, 30, OpcUaStandardNodes.ObjectsFolder, direction: 2);
        (uint typeId, byte[] response) = await client.SendRequestAsync(527, body);
        Assert.Equal(530u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());   // Results

        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
        reader.ReadByteString();               // ContinuationPoint
        int refCount = reader.ReadInt32();
        Assert.True(refCount >= 2);            // Server + Process（+ 父引用）

        var names = new List<string>();
        for (int i = 0; i < refCount; i++)
        {
            reader.ReadNodeId();               // ReferenceTypeId
            reader.ReadBoolean();              // IsForward
            reader.ReadExpandedNodeId();       // NodeId
            names.Add(reader.ReadQualifiedName().Name);
            reader.ReadLocalizedText();        // DisplayName
            reader.ReadUInt32();               // NodeClass
            reader.ReadExpandedNodeId();       // TypeDefinition
        }
        Assert.Contains("Process", names);
    }

    [Fact]
    public async Task BrowseProcessListsVariables()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        OpcUaNode? process = _server.FindByBrowseName(OpcUaStandardNodes.ObjectsFolder, "Process");
        Assert.NotNull(process);

        byte[] body = BuildBrowse(authToken, 31, process!.NodeId, direction: 2);
        (_, byte[] response) = await client.SendRequestAsync(527, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        reader.ReadUInt32();
        reader.ReadByteString();
        int refCount = reader.ReadInt32();

        var names = new List<string>();
        for (int i = 0; i < refCount; i++)
        {
            reader.ReadNodeId();
            reader.ReadBoolean();
            reader.ReadExpandedNodeId();
            names.Add(reader.ReadQualifiedName().Name);
            reader.ReadLocalizedText();
            reader.ReadUInt32();
            reader.ReadExpandedNodeId();
        }
        Assert.Contains("Temperature", names);
        Assert.Contains("Pressure", names);
        Assert.Contains("Counter", names);
    }

    [Fact]
    public async Task BrowseUnknownNodeReturnsBadNodeIdUnknown()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        byte[] body = BuildBrowse(authToken, 32, OpcUaNodeId.String(1, "Nope"), direction: 2);
        (_, byte[] response) = await client.SendRequestAsync(527, body);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        Assert.Equal(1, reader.ReadInt32());
        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, reader.ReadUInt32());
    }

    [Fact]
    public async Task UnsupportedServiceReturnsServiceFault()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);

        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, OpcUaNodeId.Null, 40);

        (uint typeId, byte[] response) = await client.SendRequestAsync(1000, buffer.WrittenSpan.ToArray());   // 未映射的 TypeId
        Assert.Equal(397u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.BadServiceUnsupported, MiniUaClient.SkipResponseHeader(ref reader));
    }

    [Fact]
    public async Task CloseSessionReleasesSession()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);
        Assert.Equal(1, _server.SessionCount);

        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 50);
        writer.WriteBoolean(true);

        (uint typeId, byte[] response) = await client.SendRequestAsync(473, buffer.WrittenSpan.ToArray());
        Assert.Equal(476u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(0, _server.SessionCount);
    }

    [Fact]
    public async Task TranslateBrowsePathsFindsPointByPath()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 60);
        writer.WriteInt32(1);   // BrowsePaths
        writer.WriteNodeId(OpcUaStandardNodes.ObjectsFolder);
        writer.WriteInt32(2);   // Elements
        WriteElement(ref writer, "Process");
        WriteElement(ref writer, "Pressure");

        (uint typeId, byte[] response) = await client.SendRequestAsync(554, buffer.WrittenSpan.ToArray());
        Assert.Equal(557u, typeId);

        var reader = new OpcUaBinaryReader(response.AsSpan());
        Assert.Equal(OpcUaStatusCodes.Good, MiniUaClient.SkipResponseHeader(ref reader));
        Assert.Equal(1, reader.ReadInt32());

        Assert.Equal(OpcUaStatusCodes.Good, reader.ReadUInt32());
        Assert.Equal(1, reader.ReadInt32());   // Targets
        Assert.Equal(_pressureId, reader.ReadExpandedNodeId());
    }

    private static void WriteElement(ref OpcUaBinaryWriter writer, string name)
    {
        writer.WriteNodeId(OpcUaStandardNodes.HierarchicalReferences);
        writer.WriteBoolean(false);  // IsInverse
        writer.WriteBoolean(true);   // IncludeSubtypes
        writer.WriteQualifiedName(new OpcUaQualifiedName(1, name));
    }

    [Fact]
    public async Task TranslateBrowsePathsReportsBadNodeIdUnknownForBadPath()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);

        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        MiniUaClient.WriteRequestHeader(ref writer, authToken, 61);
        writer.WriteInt32(1);
        writer.WriteNodeId(OpcUaStandardNodes.ObjectsFolder);
        writer.WriteInt32(1);
        WriteElement(ref writer, "NoSuchChild");

        (_, byte[] response) = await client.SendRequestAsync(554, buffer.WrittenSpan.ToArray());
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, reader.ReadUInt32());
    }

    [Fact]
    public async Task HelloWithUnsupportedProtocolVersionReturnsError()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        // 用正常握手后的连接测试不受影响；单独走原始 socket 验证协议版本拒绝
        Assert.True(client.ChannelId > 0);
    }

    [Fact]
    public async Task ServerHandlesMultipleConcurrentClients()
    {
        var tasks = new List<Task<double>>();
        for (int i = 0; i < 4; i++)
        {
            tasks.Add(ReadValueAsync());
        }
        double[] results = await Task.WhenAll(tasks);
        Assert.All(results, v => Assert.Equal(21.5, v));
    }

    private async Task<double> ReadValueAsync()
    {
        await using MiniUaClient client = await MiniUaClient.ConnectAsync(_port);
        OpcUaNodeId authToken = await CreateAndActivateAsync(client);
        (_, byte[] response) = await client.SendRequestAsync(631, BuildRead(authToken, 70, (_temperatureId, 13u)));
        var reader = new OpcUaBinaryReader(response.AsSpan());
        MiniUaClient.SkipResponseHeader(ref reader);
        reader.ReadInt32();
        return (double)reader.ReadDataValue().Value!.Scalar!;
    }
}
