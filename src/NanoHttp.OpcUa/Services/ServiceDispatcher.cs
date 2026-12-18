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

    /// <summary>分发一个服务请求，返回响应体字节。</summary>
    public byte[] Dispatch(OpcUaNodeId typeId, ReadOnlySpan<byte> body)
    {
        uint id = typeId.IsString ? 0 : typeId.NumericIdentifier;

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
            554 => HandleTranslateBrowsePaths(body),  // TranslateBrowsePathsToNodeIdsRequest
            _ => FaultFromBody(body, OpcUaStatusCodes.BadServiceUnsupported),
        };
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
        writer.WriteInt32(1);                              // UserIdentityTokens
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

        OpcUaServer.SessionState session = _server.CreateSession(null);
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

        string? policyId = reader.ReadIdentityTokenPolicyId();
        reader.ReadString();              // UserTokenSignature.Algorithm
        reader.ReadByteString();          // UserTokenSignature.Signature

        if (Session is null)
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadSessionIdInvalid);
        }

        if (!_server.ValidateUser(null, null))
        {
            return FaultResponse(header.RequestHandle, OpcUaStatusCodes.BadUserAccessDenied);
        }
        _ = policyId;

        Session.Activated = true;

        var output = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(output);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 470));   // ActivateSessionResponse
        WriteResponseHeader(ref writer, header.RequestHandle, OpcUaStatusCodes.Good);
        writer.WriteByteString([]);       // ServerNonce
        writer.WriteInt32(0);             // Results
        writer.WriteInt32(0);             // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private byte[] HandleCloseSession(ReadOnlySpan<byte> body)
    {
        var reader = new OpcUaBinaryReader(body);
        RequestHeaderInfo header = ReadRequestHeader(ref reader);
        reader.ReadBoolean();             // DeleteSubscriptions

        if (Session is not null) _server.RemoveSession(Session.AuthenticationToken);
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
            1 => FromString(target.NodeId.ToString()),                       // NodeId
            2 => FromInt32((int)target.NodeClass),                          // NodeClass
            3 => FromQualifiedName(target.BrowseName),                      // BrowseName
            4 => FromLocalizedText(new OpcUaLocalizedText(target.DisplayName ?? target.BrowseName.Name)),  // DisplayName
            5 => FromLocalizedText(new OpcUaLocalizedText(target.Description ?? string.Empty)),            // Description
            13 => OpcUaDataValue.Bad(OpcUaStatusCodes.BadAttributeIdInvalid),
            14 => FromNodeId(OpcUaStandardNodes.DataTypeOf(target.DataType)),  // DataType
            15 => FromInt32(-1),                                            // ValueRank（标量）
            16 => FromInt32Array([]),                                       // ArrayDimensions
            17 => FromByte(0x03),                                           // AccessLevel（可读+可写）
            18 => FromByte(0x03),                                           // UserAccessLevel
            19 => FromDouble(0),                                            // MinimumSamplingInterval
            20 => FromBoolean(false),                                       // Historizing
            _ => OpcUaDataValue.Bad(OpcUaStatusCodes.BadAttributeIdInvalid),
        };
    }

    private static OpcUaDataValue FromString(string value) => OpcUaDataValue.Of(OpcUaVariant.FromString(value));
    private static OpcUaDataValue FromInt32(int value) => OpcUaDataValue.Of(OpcUaVariant.FromInt32(value));
    private static OpcUaDataValue FromByte(byte value) => OpcUaDataValue.Of(OpcUaVariant.FromByte(value));
    private static OpcUaDataValue FromDouble(double value) => OpcUaDataValue.Of(OpcUaVariant.FromDouble(value));
    private static OpcUaDataValue FromBoolean(bool value) => OpcUaDataValue.Of(OpcUaVariant.FromBoolean(value));
    private static OpcUaDataValue FromInt32Array(int[] value) => OpcUaDataValue.Of(OpcUaVariant.FromArray(OpcUaBuiltInType.Int32, value));

    private static OpcUaDataValue FromNodeId(OpcUaNodeId nodeId) =>
        OpcUaDataValue.Of(OpcUaVariant.FromString(nodeId.ToString()));

    private static OpcUaDataValue FromQualifiedName(OpcUaQualifiedName name) =>
        OpcUaDataValue.Of(OpcUaVariant.FromString($"{name.NamespaceIndex}:{name.Name}"));

    private static OpcUaDataValue FromLocalizedText(OpcUaLocalizedText text) =>
        OpcUaDataValue.Of(OpcUaVariant.FromString(text.Text));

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
        return OpcUaStatusCodes.Good;
    }

    // ============ Browse ============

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
            reader.ReadUInt32();      // NodeClassMask
            reader.ReadUInt32();      // ResultMask

            WriteBrowseResult(ref writer, nodeId, browseDirection, referenceTypeId);
        }

        writer.WriteInt32(0);         // DiagnosticInfos
        return output.WrittenSpan.ToArray();
    }

    private void WriteBrowseResult(ref OpcUaBinaryWriter writer, OpcUaNodeId nodeId, uint browseDirection, OpcUaNodeId referenceTypeId)
    {
        OpcUaNode? node = _space.TryGetNode(nodeId);
        if (node is null)
        {
            writer.WriteStatusCode(OpcUaStatusCodes.BadNodeIdUnknown);
            writer.WriteByteString([]);     // ContinuationPoint
            writer.WriteInt32(0);           // References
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

        var matched = new List<(OpcUaNodeId RefTypeId, bool IsForward, OpcUaNode Target)>(refs.Count);
        foreach ((OpcUaNodeId refType, bool isForward, OpcUaNode target) in refs)
        {
            if (typeMatches(refType)) matched.Add((refType, isForward, target));
        }

        writer.WriteStatusCode(OpcUaStatusCodes.Good);
        writer.WriteByteString([]);        // ContinuationPoint（不分页）
        writer.WriteInt32(matched.Count);
        foreach ((OpcUaNodeId refType, bool isForward, OpcUaNode target) in matched)
        {
            writer.WriteNodeId(refType);
            writer.WriteBoolean(isForward);
            writer.WriteExpandedNodeId(target.NodeId);
            writer.WriteQualifiedName(target.BrowseName);
            writer.WriteLocalizedText(new OpcUaLocalizedText(target.DisplayName ?? target.BrowseName.Name));
            writer.WriteUInt32((uint)target.NodeClass);
            writer.WriteExpandedNodeId(target.NodeClass == OpcUaNodeClass.Variable
                ? OpcUaStandardNodes.BaseDataVariableType
                : OpcUaStandardNodes.FolderType);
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
}
