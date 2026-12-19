using System.Buffers;
using NanoHttp.OpcUa.Encoding;

namespace NanoHttp.OpcUa.Services;

/// <summary>OPC UA 服务分发：按 TypeId 解码请求、调用地址空间、写回响应体。</summary>
internal sealed class ServiceDispatcher
{
    private readonly UaConnection _connection;
    private readonly OpcUaServer _server;
    private readonly OpcUaAddressSpace _space;

    public ServiceDispatcher(UaConnection connection, OpcUaServer server)
    {
        _connection = connection;
        _server = server;
        _space = server.AddressSpace;
    }

    private OpcUaServer.SessionState? Session
    {
        get => _connection.Session;
        set => _connection.Session = value;
    }

    /// <summary>校验请求头里的 AuthenticationToken 是否属于已激活的本连接会话。</summary>
    private uint RequireSession(in RequestHeaderInfo header)
    {
        if (Session is null) return OpcUaStatusCodes.BadSessionIdInvalid;
        if (!Session.Activated) return OpcUaStatusCodes.BadSessionNotActivated;
        if (!Session.AuthenticationToken.Equals(header.AuthenticationToken))
        {
            return OpcUaStatusCodes.BadSessionIdInvalid;
        }
        Session.UpdatedAt = DateTime.UtcNow;   // 续期（超时回收靠它）
        return OpcUaStatusCodes.Good;
    }

    /// <summary>分发一个服务请求，返回响应体字节。解码失败一律回 ServiceFault，不炸连接。</summary>
    public byte[] Dispatch(OpcUaNodeId typeId, ReadOnlySpan<byte> body)
    {
        uint id = typeId.IsString ? 0 : typeId.NumericIdentifier;

        // 先拿到 RequestHandle，任何失败路径都要能回 ServiceFault（带正确的 handle）。
        uint requestHandle;
        try
        {
            var probe = new OpcUaBinaryReader(body);
            requestHandle = ReadRequestHeader(ref probe).RequestHandle;
        }
        catch (OpcUaDecodeException)
        {
            return FaultResponse(0, OpcUaStatusCodes.BadDecodingError);
        }

        try
        {
            return id switch
            {
                428 => HandleGetEndpoints(body),          // GetEndpointsRequest
                422 => HandleFindServers(body),           // FindServersRequest
                461 => HandleCreateSession(body),         // CreateSessionRequest
                467 => HandleActivateSession(body),       // ActivateSessionRequest
                473 => HandleCloseSession(body),          // CloseSessionRequest
                631 => HandleRead(body),                  // ReadRequest
                673 => HandleWrite(body),                 // WriteRequest
                527 => HandleBrowse(body),                // BrowseRequest
                533 => HandleBrowseNext(body),            // BrowseNextRequest
                554 => HandleTranslateBrowsePaths(body),  // TranslateBrowsePathsToNodeIdsRequest
                787 => HandleCreateSubscription(body),    // CreateSubscriptionRequest
                793 => HandleModifySubscription(body),    // ModifySubscriptionRequest
                799 => HandleSetPublishingMode(body),     // SetPublishingModeRequest
                847 => HandleDeleteSubscriptions(body),   // DeleteSubscriptionsRequest
                751 => HandleCreateMonitoredItems(body),  // CreateMonitoredItemsRequest
                763 => HandleModifyMonitoredItems(body),  // ModifyMonitoredItemsRequest
                781 => HandleDeleteMonitoredItems(body),  // DeleteMonitoredItemsRequest
                826 => HandlePublish(body),               // PublishRequest
                832 => HandleRepublish(body),             // RepublishRequest
                _ => FaultFromBody(body, OpcUaStatusCodes.BadServiceUnsupported),
            };
        }
        catch (OpcUaDecodeException)
        {
            return FaultResponse(requestHandle, OpcUaStatusCodes.BadDecodingError);
        }
    }


    // ============ 通用：请求头/响应头 ============

    private readonly record struct RequestHeaderInfo(OpcUaNodeId AuthenticationToken, uint RequestHandle);

    private static RequestHeaderInfo ReadRequestHeader(ref OpcUaBinaryReader reader)
    {
        OpcUaNodeId token = reader.ReadNodeId();
        reader.ReadDateTime();   // Timestamp
        uint handle = reader.ReadUInt32();
        reader.ReadUInt32();     // ReturnDiagnostics
        reader.ReadString();     // AuditEntryId
        reader.ReadUInt32();     // TimeoutHint
        (OpcUaNodeId _, bool hasBody, int bodyLength) = reader.ReadExtensionObjectHeader();
        if (hasBody) reader.Skip(bodyLength);
        return new RequestHeaderInfo(token, handle);
    }

    private static void WriteResponseHeader(ref OpcUaBinaryWriter writer, uint requestHandle, uint serviceResult)
    {
        writer.WriteDateTime(DateTime.UtcNow);
        writer.WriteUInt32(requestHandle);
        writer.WriteStatusCode(serviceResult);
        writer.WriteEmptyDiagnosticInfo();
        writer.WriteInt32(0);            // StringTable
        writer.WriteNodeId(OpcUaNodeId.Null);
        writer.WriteByte(0);             // 空 ExtensionObject
    }

    private static void SkipStringArray(ref OpcUaBinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count <= 0) return;
        for (int i = 0; i < count; i++) reader.ReadString();
    }

    private static void SkipApplicationDescription(ref OpcUaBinaryReader reader)
    {
        reader.ReadString();          // ApplicationUri
        reader.ReadString();          // ProductUri
        reader.ReadLocalizedText();   // ApplicationName
        reader.ReadUInt32();          // ApplicationType
        reader.ReadString();          // GatewayServerUri
        reader.ReadString();          // DiscoveryProfileUri
        SkipStringArray(ref reader);  // DiscoveryUrls
    }

    private byte[] FaultFromBody(ReadOnlySpan<byte> body, uint statusCode)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);
        var output = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 397));   // ServiceFault
        WriteResponseHeader(ref writer, header.RequestHandle, statusCode);
        return output.WrittenSpan.ToArray();
    }

    private static byte[] FaultResponse(uint requestHandle, uint statusCode)
    {
        var output = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 397));   // ServiceFault
        WriteResponseHeader(ref writer, requestHandle, statusCode);
        return output.WrittenSpan.ToArray();
    }

    // ============ 发现：GetEndpoints / FindServers ============

    private byte[] HandleGetEndpoints(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);
        reader.ReadString();           // EndpointUrl
        SkipStringArray(ref reader);   // LocaleIds
        SkipStringArray(ref reader);   // ProfileUris

        var output = new ArrayBufferWriter<byte>(512);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 431));   // GetEndpointsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(1);                              // Endpoints 数组长度
        WriteEndpointDescription(ref writer);
        return output.WrittenSpan.ToArray();
    }

    private void WriteEndpointDescription(ref OpcUaBinaryWriter writer)
    {
        writer.WriteString(_server.BuildEndpointUrl());
        WriteApplicationDescription(ref writer, isServer: true);
        writer.WriteNullableByteString(null);              // ServerCertificate
        writer.WriteUInt32(1);                             // SecurityMode = None
        writer.WriteString(_server.Options.SecurityPolicyUri);
        bool hasUserAuth = !string.IsNullOrEmpty(_server.Options.UserName);
        writer.WriteInt32(hasUserAuth ? 2 : 1);            // UserIdentityTokens
        if (hasUserAuth)
        {
            writer.WriteString("username");                // PolicyId
            writer.WriteUInt32(1);                         // TokenType = UserName
            writer.WriteString(null);                      // IssuedTokenType
            writer.WriteString(null);                      // IssuerEndpointUrl
            writer.WriteString(null);                      // SecurityPolicyUri（继承端点）
        }
        writer.WriteString("anonymous");                   // PolicyId
        writer.WriteUInt32(0);                             // TokenType = Anonymous
        writer.WriteString(null);                          // IssuedTokenType
        writer.WriteString(null);                          // IssuerEndpointUrl
        writer.WriteString(null);                          // SecurityPolicyUri（继承端点）
        writer.WriteString("http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary");
        writer.WriteByte(1);                               // SecurityLevel

        // 注意：EndpointDescription 的字段顺序按 Part 4 §7.14：
        // EndpointUrl, Server, ServerCertificate, SecurityMode, SecurityPolicyUri,
        // UserIdentityTokens, TransportProfileUri, SecurityLevel —— 上面顺序正确。
    }

    private void WriteApplicationDescription(ref OpcUaBinaryWriter writer, bool isServer)
    {
        writer.WriteString(_server.Options.ApplicationUri);
        writer.WriteString(_server.Options.ProductUri);
        writer.WriteLocalizedText(new OpcUaLocalizedText(_server.Options.ApplicationName));
        writer.WriteUInt32(isServer ? 0u : 1u);            // ApplicationType
        writer.WriteString(null);                          // GatewayServerUri
        writer.WriteString(null);                          // DiscoveryProfileUri
        writer.WriteInt32(1);
        writer.WriteString(_server.BuildEndpointUrl());    // DiscoveryUrls
    }

    private byte[] HandleFindServers(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);
        reader.ReadString();           // EndpointUrl
        SkipStringArray(ref reader);   // LocaleIds
        SkipStringArray(ref reader);   // ServerUris

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 425));   // FindServersResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(1);
        WriteApplicationDescription(ref writer, isServer: true);
        return output.WrittenSpan.ToArray();
    }

    // ============ 会话 ============

    private byte[] HandleCreateSession(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        SkipApplicationDescription(ref reader);   // ClientDescription
        reader.ReadString();                      // ServerUri
        reader.ReadString();                      // EndpointUrl
        reader.ReadString();                      // SessionName
        reader.ReadByteString();                  // ClientNonce
        reader.ReadByteString();                  // ClientCertificate
        // RequestedSessionTimeout 是 Duration（Part 6 §5.2.2.4 → Double，毫秒）。
        double requestedTimeout = reader.ReadDouble();
        reader.ReadUInt32();                      // MaxResponseMessageSize

        // 同一连接重复 CreateSession：旧会话先移除，否则旧会话留在 _sessions 里永不回收
        // （实测一条匿名连接 0.3s 可堆 5283 个会话、约 383 B/个）。
        if (Session is not null)
        {
            DropCurrentSession();
            Session = null;
        }

        OpcUaServer.SessionState? session = _server.CreateSession(null);
        if (session is null)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManySessions);
        }
        Session = session;

        double configured = _server.Options.SessionTimeoutMilliseconds;
        double revisedTimeout = requestedTimeout <= 0 ? configured : Math.Min(requestedTimeout, configured);

        var output = new ArrayBufferWriter<byte>(512);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 464));   // CreateSessionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);

        writer.WriteNodeId(session.SessionId);
        writer.WriteNodeId(session.AuthenticationToken);
        writer.WriteDouble(revisedTimeout);       // RevisedSessionTimeout 是 Duration(Double)
        writer.WriteByteString([]);                        // ServerNonce（None 策略：空）
        writer.WriteNullableByteString(null);              // ServerCertificate
        writer.WriteInt32(1);
        WriteEndpointDescription(ref writer);              // ServerEndpoints
        writer.WriteInt32(0);                              // ServerSoftwareCertificates
        writer.WriteString(null);                          // ServerSignature.Algorithm
        writer.WriteNullableByteString(null);              // ServerSignature.Signature
        writer.WriteUInt32((uint)_server.Options.MaxMessageSize);   // MaxRequestMessageSize
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleActivateSession(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        reader.ReadString();              // ClientSignature.Algorithm
        reader.ReadByteString();          // ClientSignature.Signature

        int certCount = reader.ReadInt32();
        for (int i = 0; i < certCount; i++)
        {
            reader.ReadByteString();      // SignedSoftwareCertificate.CertificateData
            reader.ReadByteString();      // Signature
        }

        SkipStringArray(ref reader);      // LocaleIds

        // UserIdentityToken：读 TypeId + 体，解出用户身份。
        (OpcUaNodeId tokenTypeId, bool tokenHasBody, int tokenLength) = reader.ReadExtensionObjectHeader();
        string? userName = null;
        string? password = null;

        if (tokenHasBody)
        {
            int end = reader.Position + tokenLength;
            try
            {
                if (tokenTypeId.IsString == false && tokenTypeId.NumericIdentifier == 324)   // UserNameIdentityToken
                {
                    // 按 Part 4 §7.40.4：PolicyId, UserName, Password, EncryptionAlgorithm。
                    // PolicyId 必须读掉，否则后面的字段整体错位（真实客户端如 asyncua 都带它）。
                    reader.ReadString();      // PolicyId
                    userName = reader.ReadString();
                    byte[]? passwordBytes = reader.ReadByteString();
                    password = passwordBytes is null ? null : System.Text.Encoding.UTF8.GetString(passwordBytes);
                    reader.ReadString();      // EncryptionAlgorithm
                }
                // 321=AnonymousIdentityToken：PolicyId 一个 String
            }
            catch (OpcUaDecodeException) { /* 忽略畸形 token，按匿名处理 */ }
            reader.Position = end;
        }

        reader.ReadString();              // UserTokenSignature.Algorithm
        reader.ReadByteString();          // UserTokenSignature.Signature

        if (Session is null)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSessionIdInvalid);
        }

        if (!Session.AuthenticationToken.Equals(header.AuthenticationToken))
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSessionIdInvalid);
        }

        if (!_server.ValidateUser(userName, password))
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadUserAccessDenied);
        }

        Session.Activated = true;
        Session.UserName = userName;
        Session.Connection = _connection;

        var output = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 470));   // ActivateSessionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteByteString([]);       // ServerNonce
        writer.WriteInt32(0);             // Results
        writer.WriteInt32(0);             // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    /// <summary>把本连接的当前会话从服务端会话表里摘掉（含订阅清理）。</summary>
    private void DropCurrentSession()
    {
        if (Session is null) return;
        foreach (OpcUaSubscription sub in Session.Subscriptions) sub.Deleted = true;
        Session.Subscriptions.Clear();
        Session.PendingPublishes.Clear();
        Session.Connection = null;
        _server.RemoveSession(Session.AuthenticationToken);
    }

    private byte[] HandleCloseSession(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);
        reader.ReadBoolean();             // DeleteSubscriptions

        DropCurrentSession();
        Session = null;

        var output = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 476));   // CloseSessionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        return output.WrittenSpan.ToArray();
    }

    // ============ Read ============

    private byte[] HandleRead(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        reader.ReadDouble();             // MaxAge
        uint timestampsToReturn = reader.ReadUInt32();
        int count = reader.ReadInt32();

        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint sessionStatus = RequireSession(header);
        if (sessionStatus != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, sessionStatus);

        if (timestampsToReturn > 3)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTimestampsToReturnInvalid);
        }

        _server.RefreshCurrentTime();

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 634));   // ReadResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);                          // Results 数组长度

        for (int i = 0; i < count; i++)
        {
            OpcUaNodeId nodeId = reader.ReadNodeId();
            uint attributeId = reader.ReadUInt32();
            reader.ReadString();          // IndexRange
            reader.ReadQualifiedName();   // DataEncoding

            OpcUaDataValue value = ReadAttribute(nodeId, attributeId, timestampsToReturn);
            writer.WriteDataValue(value);
        }

        writer.WriteInt32(0);             // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private OpcUaDataValue ReadAttribute(OpcUaNodeId nodeId, uint attributeId, uint timestampsToReturn)
    {
        if (attributeId == 13)   // Value
        {
            OpcUaNode? node = _space.TryGetNode(nodeId);
            if (node is null) return OpcUaDataValue.Bad(OpcUaStatusCodes.BadNodeIdUnknown);
            if (node.NodeClass != OpcUaNodeClass.Variable)
            {
                return OpcUaDataValue.Bad(OpcUaStatusCodes.BadAttributeIdInvalid);
            }
            if (node.Value is null) return OpcUaDataValue.Bad(OpcUaStatusCodes.BadNodeIdUnknown);

            return new OpcUaDataValue
            {
                Value = node.Value,
                StatusCode = OpcUaStatusCodes.Good,
                SourceTimestamp = timestampsToReturn is 0 or 2 ? node.Timestamp : null,
                ServerTimestamp = timestampsToReturn is 1 or 2 ? DateTime.UtcNow : null,
            };
        }

        OpcUaNode? target = _space.TryGetNode(nodeId);
        if (target is null) return OpcUaDataValue.Bad(OpcUaStatusCodes.BadNodeIdUnknown);

        return attributeId switch
        {
            1 => FromNodeId(target.NodeId),                                  // NodeId（Variant 类型 NodeId）
            2 => FromInt32((int)target.NodeClass),                           // NodeClass
            3 => FromQualifiedName(target.BrowseName),                       // BrowseName（QualifiedName）
            4 => FromLocalizedText(new OpcUaLocalizedText(target.DisplayName ?? target.BrowseName.Name)),  // DisplayName
            5 => FromLocalizedText(new OpcUaLocalizedText(target.Description ?? string.Empty)),            // Description
            13 => OpcUaDataValue.Bad(OpcUaStatusCodes.BadAttributeIdInvalid),
            14 => FromNodeId(OpcUaStandardNodes.DataTypeOf(target.DataType)),  // DataType（NodeId）
            15 => FromInt32(-1),                                             // ValueRank（标量）
            16 => FromInt32Array([]),                                        // ArrayDimensions
            17 => FromByte(AccessLevelOf(target)),                           // AccessLevel
            18 => FromByte(AccessLevelOf(target)),                           // UserAccessLevel
            19 => FromDouble(0),                                             // MinimumSamplingInterval
            20 => FromBoolean(false),                                        // Historizing
            _ => OpcUaDataValue.Bad(OpcUaStatusCodes.BadAttributeIdInvalid),
        };
    }

    /// <summary>AccessLevel：bit0=CurrentRead（1），bit1=CurrentWrite（2）。</summary>
    private static byte AccessLevelOf(OpcUaNode node)
    {
        if (node.NodeClass != OpcUaNodeClass.Variable) return 0;
        return (byte)(node.Writable ? 0x03 : 0x01);
    }

    private static OpcUaDataValue FromString(string value) => OpcUaDataValue.Of(OpcUaVariant.FromString(value));
    private static OpcUaDataValue FromInt32(int value) => OpcUaDataValue.Of(OpcUaVariant.FromInt32(value));
    private static OpcUaDataValue FromByte(byte value) => OpcUaDataValue.Of(OpcUaVariant.FromByte(value));
    private static OpcUaDataValue FromDouble(double value) => OpcUaDataValue.Of(OpcUaVariant.FromDouble(value));
    private static OpcUaDataValue FromBoolean(bool value) => OpcUaDataValue.Of(OpcUaVariant.FromBoolean(value));
    private static OpcUaDataValue FromInt32Array(int[] value) => OpcUaDataValue.Of(OpcUaVariant.FromArray(OpcUaBuiltInType.Int32, value));

    private static OpcUaDataValue FromNodeId(OpcUaNodeId nodeId) =>
        OpcUaDataValue.Of(OpcUaVariant.FromNodeId(nodeId));

    private static OpcUaDataValue FromQualifiedName(OpcUaQualifiedName name) =>
        OpcUaDataValue.Of(OpcUaVariant.FromQualifiedName(name));

    private static OpcUaDataValue FromLocalizedText(OpcUaLocalizedText text) =>
        OpcUaDataValue.Of(OpcUaVariant.FromLocalizedText(text));

    // ============ Write ============

    private byte[] HandleWrite(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint sessionStatus = RequireSession(header);
        if (sessionStatus != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, sessionStatus);

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 676));   // WriteResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            OpcUaNodeId nodeId = reader.ReadNodeId();
            uint attributeId = reader.ReadUInt32();
            reader.ReadString();          // IndexRange
            OpcUaDataValue value = reader.ReadDataValue();

            writer.WriteStatusCode(WriteAttribute(nodeId, attributeId, value));
        }

        writer.WriteInt32(0);             // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private uint WriteAttribute(OpcUaNodeId nodeId, uint attributeId, OpcUaDataValue value)
    {
        if (attributeId != 13) return OpcUaStatusCodes.BadWriteNotSupported;

        OpcUaNode? node = _space.TryGetNode(nodeId);
        if (node is null) return OpcUaStatusCodes.BadNodeIdUnknown;
        if (node.NodeClass != OpcUaNodeClass.Variable) return OpcUaStatusCodes.BadAttributeIdInvalid;
        if (!node.Writable) return OpcUaStatusCodes.BadNotWritable;
        if (value.Value is null) return OpcUaStatusCodes.BadTypeMismatch;
        if (value.Value.Type != node.DataType) return OpcUaStatusCodes.BadTypeMismatch;

        _space.SetValueInternal(node, value.Value, DateTime.UtcNow);
        _server.RaiseValueWrittenByClient(nodeId, value.Value);
        return OpcUaStatusCodes.Good;
    }

    // ============ Browse ============


    /// <summary>本连接有效的续传点（挂在连接上，跨请求存活）。</summary>
    private Dictionary<string, OpcUaContinuationPoint> _continuationPoints => _connection.ContinuationPoints;

    private byte[] HandleBrowse(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        // ViewDescription{ViewId NodeId, Timestamp DateTime, ViewVersion UInt32}
        reader.ReadNodeId();
        reader.ReadDateTime();
        reader.ReadUInt32();
        int requestedMaxReferences = reader.ReadInt32();

        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint sessionStatus = RequireSession(header);
        if (sessionStatus != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, sessionStatus);

        var output = new ArrayBufferWriter<byte>(512);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 530));   // BrowseResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);                          // Results 数组长度

        for (int i = 0; i < count; i++)
        {
            OpcUaNodeId nodeId = reader.ReadNodeId();
            uint browseDirection = reader.ReadUInt32();
            OpcUaNodeId referenceTypeId = reader.ReadNodeId();
            reader.ReadBoolean();     // IncludeSubtypes
            uint nodeClassMask = reader.ReadUInt32();
            reader.ReadUInt32();      // ResultMask

            WriteBrowseResult(ref writer, nodeId, browseDirection, referenceTypeId, nodeClassMask, requestedMaxReferences);
        }

        writer.WriteInt32(0);         // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    /// <summary>BrowseNext：按续传点返回剩余引用。</summary>
    private byte[] HandleBrowseNext(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        bool releaseContinuationPoints = reader.ReadBoolean();
        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint sessionStatus = RequireSession(header);
        if (sessionStatus != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, sessionStatus);

        var output = new ArrayBufferWriter<byte>(512);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 536));   // BrowseNextResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            byte[]? continuationPoint = reader.ReadByteString();
            string key = continuationPoint is null ? string.Empty : Convert.ToHexString(continuationPoint);

            if (string.IsNullOrEmpty(key) || !_continuationPoints.TryGetValue(key, out OpcUaContinuationPoint? state))
            {
                writer.WriteStatusCode(OpcUaStatusCodes.BadContinuationPointInvalid);
                writer.WriteByteString([]);
                writer.WriteInt32(0);
                continue;
            }

            if (releaseContinuationPoints)
            {
                _continuationPoints.Remove(key);
                writer.WriteStatusCode(OpcUaStatusCodes.Good);
                writer.WriteByteString([]);
                writer.WriteInt32(0);
                continue;
            }

            const int defaultPage = 1000;
            int take = Math.Min(defaultPage, state.Remaining.Count - state.Index);
            bool hasMore = state.Index + take < state.Remaining.Count;

            writer.WriteStatusCode(OpcUaStatusCodes.Good);
            if (hasMore)
            {
                writer.WriteByteString(continuationPoint!);
            }
            else
            {
                _continuationPoints.Remove(key);
                writer.WriteByteString([]);
            }

            writer.WriteInt32(take);
            for (int r = 0; r < take; r++)
            {
                OpcUaReference reference = state.Remaining[state.Index + r];
                WriteReferenceDescription(ref writer, reference);
            }

            state.Index += take;
        }

        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private static void WriteReferenceDescription(ref OpcUaBinaryWriter writer, OpcUaReference reference)
    {
        writer.WriteNodeId(reference.RefTypeId);
        writer.WriteBoolean(reference.IsForward);
        writer.WriteExpandedNodeId(reference.TargetId);
        writer.WriteQualifiedName(reference.BrowseName);
        writer.WriteLocalizedText(new OpcUaLocalizedText(reference.DisplayName));
        writer.WriteUInt32(reference.NodeClass);
        writer.WriteExpandedNodeId(reference.TypeDefinition);
    }

    private void WriteBrowseResult(
        ref OpcUaBinaryWriter writer,
        OpcUaNodeId nodeId,
        uint browseDirection,
        OpcUaNodeId referenceTypeId,
        uint nodeClassMask,
        int requestedMaxReferences)
    {
        OpcUaNode? node = _space.TryGetNode(nodeId);
        if (node is null)
        {
            writer.WriteStatusCode(OpcUaStatusCodes.BadNodeIdUnknown);
            writer.WriteByteString([]);     // ContinuationPoint
            writer.WriteInt32(0);           // References
            return;
        }

        if (browseDirection > 2)
        {
            writer.WriteStatusCode(OpcUaStatusCodes.BadBrowseDirectionInvalid);
            writer.WriteByteString([]);
            writer.WriteInt32(0);
            return;
        }

        bool forward = browseDirection != 1;   // 0=Both, 1=Inverse, 2=Forward

        // 收集子节点与父节点（含标准引用类型过滤）
        var refs = new List<(OpcUaNodeId RefTypeId, bool IsForward, OpcUaNode Target)>();
        if (forward)
        {
            foreach (OpcUaNode child in _space.GetChildren(nodeId))
            {
                bool isComponent = child.NodeClass == OpcUaNodeClass.Variable;
                OpcUaNodeId refType = isComponent ? OpcUaStandardNodes.HasComponent : OpcUaStandardNodes.Organizes;
                refs.Add((refType, true, child));
            }
        }
        if (browseDirection is 0 or 1)
        {
            OpcUaNodeId? parentId = node.Parent;
            if (parentId is not null && _space.TryGetNode(parentId.Value) is OpcUaNode parent)
            {
                OpcUaNodeId refType = OpcUaStandardNodes.Organizes;
                refs.Add((refType, false, parent));
            }
        }

        // 引用类型过滤：null / 0 / References(31) / HierarchicalReferences(33) / Organizes(35) / HasComponent(47)
        bool typeMatches(OpcUaNodeId refType)
        {
            if (referenceTypeId.IsNull || (!referenceTypeId.IsString && referenceTypeId.NumericIdentifier == 0)) return true;
            if (referenceTypeId.Equals(OpcUaStandardNodes.References)) return true;
            if (referenceTypeId.Equals(OpcUaStandardNodes.HierarchicalReferences)) return true;
            return referenceTypeId.Equals(refType);
        }

        var matched = new List<OpcUaReference>(refs.Count);
        foreach ((OpcUaNodeId refType, bool isForward, OpcUaNode target) in refs)
        {
            if (!typeMatches(refType)) continue;
            if (nodeClassMask != 0 && ((uint)target.NodeClass & nodeClassMask) == 0) continue;

            matched.Add(new OpcUaReference(
                refType,
                isForward,
                target.NodeId,
                target.BrowseName,
                target.DisplayName ?? target.BrowseName.Name,
                (uint)target.NodeClass,
                target.NodeClass == OpcUaNodeClass.Variable
                    ? OpcUaStandardNodes.BaseDataVariableType
                    : OpcUaStandardNodes.FolderType));
        }

        // 分页：0 表示由服务端决定（本库一页给完）；正数则按上限截断并生成续传点。
        int page = requestedMaxReferences > 0 ? requestedMaxReferences : matched.Count;
        int returned = Math.Min(page, matched.Count);
        bool needsContinuationPoint = returned < matched.Count;

        if (needsContinuationPoint
            && _continuationPoints.Count >= _server.Options.MaxContinuationPointsPerConnection)
        {
            // 续传点已用完：整条结果只回状态码，不发引用（不写 Good 再写 Bad，只写一次）。
            writer.WriteStatusCode(OpcUaStatusCodes.BadNoContinuationPoints);
            writer.WriteByteString([]);
            writer.WriteInt32(0);
            return;
        }

        writer.WriteStatusCode(OpcUaStatusCodes.Good);

        if (needsContinuationPoint)
        {
            string token = Guid.NewGuid().ToString("N");
            var state = new OpcUaContinuationPoint { Remaining = matched, Index = returned };
            _continuationPoints[token.ToUpperInvariant()] = state;
            writer.WriteByteString(Convert.FromHexString(token));
        }
        else
        {
            writer.WriteByteString([]);
        }

        writer.WriteInt32(returned);
        for (int i = 0; i < returned; i++)
        {
            WriteReferenceDescription(ref writer, matched[i]);
        }
    }

    // ============ TranslateBrowsePathsToNodeIds ============

    private byte[] HandleTranslateBrowsePaths(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint sessionStatus = RequireSession(header);
        if (sessionStatus != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, sessionStatus);

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 557));   // TranslateBrowsePathsToNodeIdsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            OpcUaNodeId startingNode = reader.ReadNodeId();

            int elementCount = reader.ReadInt32();
            var targets = new List<OpcUaNodeId>();
            OpcUaNodeId current = startingNode;
            bool ok = true;

            for (int e = 0; e < elementCount; e++)
            {
                reader.ReadNodeId();            // ReferenceTypeId
                bool isInverse = reader.ReadBoolean();
                reader.ReadBoolean();           // IncludeSubtypes
                OpcUaQualifiedName targetName = reader.ReadQualifiedName();
                _ = isInverse;

                OpcUaNode? next = null;
                foreach (OpcUaNode child in _space.GetChildren(current))
                {
                    if (string.Equals(child.BrowseName.Name, targetName.Name, StringComparison.Ordinal))
                    {
                        next = child;
                        break;
                    }
                }
                if (next is null) { ok = false; break; }
                current = next.NodeId;
            }

            if (ok && elementCount > 0)
            {
                writer.WriteStatusCode(OpcUaStatusCodes.Good);
                writer.WriteInt32(1);           // Targets
                writer.WriteExpandedNodeId(current);
                writer.WriteUInt32(0);          // RemainingPathIndex
            }
            else
            {
                writer.WriteStatusCode(OpcUaStatusCodes.BadNodeIdUnknown);
                writer.WriteInt32(0);
            }
        }

        writer.WriteInt32(0);             // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    // ============ 订阅（Part 4 §5.13） ============

    private OpcUaSubscription? FindSubscription(uint subscriptionId)
    {
        if (Session is null) return null;
        foreach (OpcUaSubscription sub in Session.Subscriptions)
        {
            if (sub.Id == subscriptionId && !sub.Deleted) return sub;
        }
        return null;
    }

    private byte[] HandleCreateSubscription(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        double requestedPublishingInterval = reader.ReadDouble();
        uint requestedLifetimeCount = reader.ReadUInt32();
        uint requestedMaxKeepAliveCount = reader.ReadUInt32();
        uint maxNotificationsPerPublish = reader.ReadUInt32();
        bool publishingEnabled = reader.ReadBoolean();
        byte priority = reader.ReadByte();

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        if (Session!.Subscriptions.Count >= _server.Options.MaxSubscriptionsPerSession)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManySubscriptions);
        }

        double interval = requestedPublishingInterval > 0 ? requestedPublishingInterval : 100;
        uint lifetime = requestedLifetimeCount > 0 ? requestedLifetimeCount : 60;
        uint keepAlive = requestedMaxKeepAliveCount > 0 ? requestedMaxKeepAliveCount : 10;
        if (keepAlive > lifetime) keepAlive = lifetime;

        var sub = new OpcUaSubscription
        {
            Id = _server.SubscriptionEngine!.NextSubscriptionId(),
            PublishingIntervalMs = interval,
            LifetimeCount = lifetime,
            MaxKeepAliveCount = keepAlive,
            MaxNotificationsPerPublish = maxNotificationsPerPublish,
            PublishingEnabled = publishingEnabled,
            Priority = priority,
            LastPublishAt = DateTime.UtcNow,
            LastSampleAt = DateTime.UtcNow,
        };
        Session.Subscriptions.Add(sub);

        var output = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 790));   // CreateSubscriptionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteUInt32(sub.Id);
        writer.WriteDouble(interval);
        writer.WriteUInt32(lifetime);
        writer.WriteUInt32(keepAlive);
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleModifySubscription(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        uint subscriptionId = reader.ReadUInt32();
        double requestedPublishingInterval = reader.ReadDouble();
        uint requestedLifetimeCount = reader.ReadUInt32();
        uint requestedMaxKeepAliveCount = reader.ReadUInt32();
        uint maxNotificationsPerPublish = reader.ReadUInt32();
        reader.ReadByte();   // Priority

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        OpcUaSubscription? sub = FindSubscription(subscriptionId);
        if (sub is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSubscriptionIdInvalid);

        if (requestedPublishingInterval > 0) sub.PublishingIntervalMs = requestedPublishingInterval;
        if (requestedLifetimeCount > 0) sub.LifetimeCount = requestedLifetimeCount;
        if (requestedMaxKeepAliveCount > 0) sub.MaxKeepAliveCount = requestedMaxKeepAliveCount;
        sub.MaxNotificationsPerPublish = maxNotificationsPerPublish;

        var output = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 796));   // ModifySubscriptionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteDouble(sub.PublishingIntervalMs);
        writer.WriteUInt32(sub.LifetimeCount);
        writer.WriteUInt32(sub.MaxKeepAliveCount);
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleSetPublishingMode(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        bool publishingEnabled = reader.ReadBoolean();
        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        var output = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 802));   // SetPublishingModeResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            uint subscriptionId = reader.ReadUInt32();
            OpcUaSubscription? sub = FindSubscription(subscriptionId);
            if (sub is null)
            {
                writer.WriteStatusCode(OpcUaStatusCodes.BadSubscriptionIdInvalid);
                continue;
            }
            sub.PublishingEnabled = publishingEnabled;
            writer.WriteStatusCode(OpcUaStatusCodes.Good);
        }

        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleDeleteSubscriptions(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        var output = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 850));   // DeleteSubscriptionsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            uint subscriptionId = reader.ReadUInt32();
            OpcUaSubscription? sub = FindSubscription(subscriptionId);
            if (sub is null)
            {
                writer.WriteStatusCode(OpcUaStatusCodes.BadSubscriptionIdInvalid);
                continue;
            }
            sub.Deleted = true;
            Session!.Subscriptions.Remove(sub);
            Session.PendingPublishes.RemoveAll(p => p.Acks.Any(a => a.SubscriptionId == subscriptionId));
            writer.WriteStatusCode(OpcUaStatusCodes.Good);
        }

        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleCreateMonitoredItems(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        uint subscriptionId = reader.ReadUInt32();
        reader.ReadUInt32();     // TimestampsToReturn
        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        OpcUaSubscription? sub = FindSubscription(subscriptionId);
        if (sub is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSubscriptionIdInvalid);

        var results = new List<(uint Status, uint Id, double Sampling, uint Queue)>(count);

        for (int i = 0; i < count; i++)
        {
            OpcUaNodeId nodeId = reader.ReadNodeId();
            uint attributeId = reader.ReadUInt32();
            reader.ReadString();          // IndexRange
            reader.ReadQualifiedName();   // DataEncoding
            uint monitoringMode = reader.ReadUInt32();
            uint clientHandle = reader.ReadUInt32();
            double samplingInterval = reader.ReadDouble();
            reader.ReadNodeId();          // Filter.TypeId
            reader.ReadByte();            // Filter encoding
            uint queueSize = reader.ReadUInt32();
            reader.ReadBoolean();         // DiscardOldest

            OpcUaNode? node = _server.AddressSpace.TryGetNode(nodeId);
            uint itemStatus;
            if (node is null) itemStatus = OpcUaStatusCodes.BadNodeIdUnknown;
            else if (attributeId != 13) itemStatus = OpcUaStatusCodes.BadAttributeIdInvalid;
            else if (node.NodeClass != OpcUaNodeClass.Variable) itemStatus = OpcUaStatusCodes.BadAttributeIdInvalid;
            else itemStatus = OpcUaStatusCodes.Good;

            if (itemStatus != OpcUaStatusCodes.Good)
            {
                results.Add((itemStatus, 0, 0, 0));
                continue;
            }

            if (sub.Items.Count >= _server.Options.MaxMonitoredItemsPerSubscription)
            {
                results.Add((OpcUaStatusCodes.BadTooManyMonitoredItems, 0, 0, 0));
                continue;
            }

            uint id = _server.SubscriptionEngine!.NextMonitoredItemId();
            double revisedSampling = samplingInterval > 0 ? samplingInterval : sub.PublishingIntervalMs;
            sub.Items.Add(new OpcUaMonitoredItem
            {
                Id = id,
                ClientHandle = clientHandle,
                NodeId = nodeId,
                AttributeId = attributeId,
                SamplingIntervalMs = revisedSampling,
                QueueSize = queueSize,
                MonitoringMode = monitoringMode,
            });
            results.Add((OpcUaStatusCodes.Good, id, revisedSampling, queueSize == 0 ? 1 : queueSize));
        }

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 754));   // CreateMonitoredItemsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(results.Count);
        foreach ((uint itemStatus, uint id, double sampling, uint queue) in results)
        {
            writer.WriteStatusCode(itemStatus);
            writer.WriteUInt32(id);
            writer.WriteDouble(sampling);
            writer.WriteUInt32(queue);
            writer.WriteEmptyExtensionObject();   // FilterResult
        }
        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleModifyMonitoredItems(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        uint subscriptionId = reader.ReadUInt32();
        reader.ReadUInt32();     // TimestampsToReturn
        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        OpcUaSubscription? sub = FindSubscription(subscriptionId);
        if (sub is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSubscriptionIdInvalid);

        var output = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 766));   // ModifyMonitoredItemsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            uint monitoredItemId = reader.ReadUInt32();
            reader.ReadUInt32();          // ClientHandle
            double samplingInterval = reader.ReadDouble();
            reader.ReadNodeId();          // Filter.TypeId
            reader.ReadByte();            // Filter encoding
            uint queueSize = reader.ReadUInt32();
            reader.ReadBoolean();         // DiscardOldest

            OpcUaMonitoredItem? item = null;
            foreach (OpcUaMonitoredItem candidate in sub.Items)
            {
                if (candidate.Id == monitoredItemId) { item = candidate; break; }
            }

            if (item is null)
            {
                writer.WriteStatusCode(OpcUaStatusCodes.BadMonitoredItemIdInvalid);
                writer.WriteUInt32(0);
                writer.WriteDouble(0);
                writer.WriteUInt32(0);
                writer.WriteEmptyExtensionObject();
                continue;
            }

            if (samplingInterval > 0) item.SamplingIntervalMs = samplingInterval;
            if (queueSize > 0) item.QueueSize = queueSize;
            item.LastValue = null;   // 强制重新上报

            writer.WriteStatusCode(OpcUaStatusCodes.Good);
            writer.WriteUInt32(item.Id);
            writer.WriteDouble(item.SamplingIntervalMs);
            writer.WriteUInt32(item.QueueSize == 0 ? 1 : item.QueueSize);
            writer.WriteEmptyExtensionObject();
        }

        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleDeleteMonitoredItems(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        uint subscriptionId = reader.ReadUInt32();
        int count = reader.ReadInt32();
        if (count < 0 || count > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        OpcUaSubscription? sub = FindSubscription(subscriptionId);
        if (sub is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSubscriptionIdInvalid);

        var output = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 784));   // DeleteMonitoredItemsResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteInt32(count);

        for (int i = 0; i < count; i++)
        {
            uint monitoredItemId = reader.ReadUInt32();
            int removed = sub.Items.RemoveAll(item => item.Id == monitoredItemId);
            writer.WriteStatusCode(removed > 0 ? OpcUaStatusCodes.Good : OpcUaStatusCodes.BadMonitoredItemIdInvalid);
        }

        writer.WriteInt32(0);   // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandlePublish(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        int ackCount = reader.ReadInt32();
        if (ackCount < 0 || ackCount > _server.Options.MaxOperationsPerRequest)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyOperations);
        }

        var acks = new List<(uint SubscriptionId, uint SequenceNumber)>(ackCount);
        for (int i = 0; i < ackCount; i++)
        {
            uint subscriptionId = reader.ReadUInt32();
            uint sequenceNumber = reader.ReadUInt32();
            acks.Add((subscriptionId, sequenceNumber));
        }

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        if (Session!.Subscriptions.Count == 0)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadNoSubscription);
        }

        // 挂起队列有上限：客户端只发 Publish 不消费会让列表无限长（内存放大）。
        if (Session.PendingPublishes.Count >= _server.Options.MaxPendingPublishRequests)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadTooManyPublishRequests);
        }

        // 挂起：由订阅引擎在数据变化或保活到期时写出响应。
        Session.PendingPublishes.Add(new OpcUaPendingPublish
        {
            RequestId = _connection.LastRequestId,
            RequestHandle = header.RequestHandle,
            TokenId = _connection.LastTokenId,
            Acks = acks,
        });

        // 返回 null 表示“本条不立即响应”（延迟写出）。
        return NoResponseSentinel;
    }

    /// <summary>表示延迟响应的哨兵（Publish 属于此类）。</summary>
    private static readonly byte[] NoResponseSentinel = [];

    private byte[] HandleRepublish(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);

        uint subscriptionId = reader.ReadUInt32();
        uint sequenceNumber = reader.ReadUInt32();

        uint status = RequireSession(header);
        if (status != OpcUaStatusCodes.Good) return FaultResponse(header.RequestHandle, status);

        OpcUaSubscription? sub = FindSubscription(subscriptionId);
        if (sub is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSubscriptionIdInvalid);

        OpcUaNotificationMessage? message = null;
        foreach (OpcUaNotificationMessage candidate in sub.Recent)
        {
            if (candidate.SequenceNumber == sequenceNumber) { message = candidate; break; }
        }
        if (message is null) return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadMessageNotAvailable);

        var output = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 835));   // RepublishResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        WriteNotificationMessage(ref writer, message, exactSequence: true);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>写一条 NotificationMessage（结构见 Part 4 §7.25）。</summary>
    private static void WriteNotificationMessage(ref OpcUaBinaryWriter writer, OpcUaNotificationMessage message, bool exactSequence)
    {
        _ = exactSequence;
        writer.WriteUInt32(message.SequenceNumber);
        writer.WriteDateTime(message.PublishTime);
        writer.WriteInt32(1);   // NotificationData：1 个 DataChangeNotification

        var body = new ArrayBufferWriter<byte>(128);
        var bodyWriter = new OpcUaBinaryWriter(body);
        bodyWriter.WriteInt32(message.Changes.Count);
        foreach ((uint clientHandle, OpcUaDataValue value) in message.Changes)
        {
            bodyWriter.WriteUInt32(clientHandle);
            bodyWriter.WriteDataValue(value);
        }
        bodyWriter.WriteInt32(0);   // DiagnosticInfos

        writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 811), body.WrittenSpan);
    }
}
