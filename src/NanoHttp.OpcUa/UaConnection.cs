using System.Buffers;
using System.Buffers.Binary;
using NanoHttp.OpcUa.Encoding;
using NanoHttp.OpcUa.Services;
using NanoHttp.OpcUa.Transport;

namespace NanoHttp.OpcUa;

/// <summary>一条 UA-TCP 连接：读取帧、分发服务、写回响应。</summary>
internal sealed class UaConnection
{
    private readonly OpcUaServer _server;
    private readonly Stream _stream;
    private readonly CancellationToken _ct;
    private readonly byte[] _buffer = new byte[8192];
    private int _bufferCount;

    private OpcUaServer.ChannelState? _channel;

    /// <summary>本连接当前绑定的会话（服务处理器读写）。</summary>
    internal OpcUaServer.SessionState? Session { get; set; }

    /// <summary>服务端发出的 SequenceNumber（通道级自增，含 OPN 与 MSG）。</summary>
    private uint _outgoingSequence;

    public UaConnection(OpcUaServer server, Stream stream, CancellationToken ct)
    {
        _server = server;
        _stream = stream;
        _ct = ct;
    }

    public async Task RunAsync()
    {
        while (!_ct.IsCancellationRequested)
        {
            if (!await TryReadFrameAsync().ConfigureAwait(false)) return;

            byte[] frame = _frame!;
            UaMessageHeader header = _header;

            switch (header.Type)
            {
                case UaMessageType.Hello:
                    await HandleHelloAsync().ConfigureAwait(false);
                    break;

                case UaMessageType.OpenSecureChannel:
                    await HandleOpenSecureChannelAsync(frame, header.ChannelId).ConfigureAwait(false);
                    break;

                case UaMessageType.Message:
                    await HandleMessageAsync(header, frame).ConfigureAwait(false);
                    break;

                case UaMessageType.CloseSecureChannel:
                    if (_channel is not null) _server.RemoveChannel(_channel.ChannelId);
                    _channel = null;
                    return;

                case UaMessageType.Acknowledge:
                    break;

                default:
                    await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTypeInvalid, "不支持的消息类型").ConfigureAwait(false);
                    return;
            }
        }
    }

    public void Cleanup()
    {
        if (_channel is not null) _server.RemoveChannel(_channel.ChannelId);
        if (Session is not null) _server.RemoveSession(Session.AuthenticationToken);
    }

    // ============ 帧读取 ============

    private UaMessageHeader _header;
    private byte[]? _frame;

    private async ValueTask<bool> TryReadFrameAsync()
    {
        while (_bufferCount < 8)
        {
            int read = await _stream.ReadAsync(_buffer.AsMemory(_bufferCount, _buffer.Length - _bufferCount), _ct).ConfigureAwait(false);
            if (read == 0) return false;
            _bufferCount += read;
        }

        if (!UaMessageHeader.TryParse(_buffer.AsSpan(0, 8), out UaMessageType type, out UaChunkType chunk, out int size))
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTypeInvalid, "无法解析帧头").ConfigureAwait(false);
            return false;
        }

        if (size > _server.Options.MaxMessageSize)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTooLarge, "消息过大").ConfigureAwait(false);
            return false;
        }

        int headerLength = type is UaMessageType.Hello or UaMessageType.Acknowledge or UaMessageType.Error ? 8 : 12;

        byte[] frameData;
        if (size <= _buffer.Length)
        {
            while (_bufferCount < size)
            {
                int read = await _stream.ReadAsync(_buffer.AsMemory(_bufferCount, _buffer.Length - _bufferCount), _ct).ConfigureAwait(false);
                if (read == 0) return false;
                _bufferCount += read;
            }
            uint channelIdSmall = headerLength == 12 ? BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(8, 4)) : 0;
            _header = new UaMessageHeader { Type = type, Chunk = chunk, Size = size, ChannelId = channelIdSmall };
            frameData = _buffer[headerLength..size];
            _bufferCount = 0;
        }
        else
        {
            // 超过一般缓冲区：改用一次性大数组读完
            byte[] big = new byte[size];
            Array.Copy(_buffer, big, _bufferCount);
            while (_bufferCount < size)
            {
                int read = await _stream.ReadAsync(big.AsMemory(_bufferCount, size - _bufferCount), _ct).ConfigureAwait(false);
                if (read == 0) return false;
                _bufferCount += read;
            }
            uint channelIdBig = headerLength == 12 ? BinaryPrimitives.ReadUInt32LittleEndian(big.AsSpan(8, 4)) : 0;
            _header = new UaMessageHeader { Type = type, Chunk = chunk, Size = size, ChannelId = channelIdBig };
            frameData = big[headerLength..];
            _bufferCount = 0;
        }

        _frame = frameData;
        return true;
    }

    // ============ HEL / ACK ============

    private async ValueTask HandleHelloAsync()
    {
        var reader = new OpcUaBinaryReader(_frame.AsSpan());
        uint protocolVersion = reader.ReadUInt32();
        reader.ReadUInt32();   // ReceiveBufferSize
        reader.ReadUInt32();   // SendBufferSize
        reader.ReadUInt32();   // MaxMessageSize
        reader.ReadUInt32();   // MaxChunkCount
        reader.ReadString();   // EndpointUrl

        if (protocolVersion != 0)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadProtocolVersionUnsupported, "仅支持 UA-TCP 协议版本 0").ConfigureAwait(false);
            return;
        }

        var body = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteUInt32(0);                                    // ProtocolVersion
        writer.WriteUInt32(65536);                                // ReceiveBufferSize
        writer.WriteUInt32(65536);                                // SendBufferSize
        writer.WriteUInt32((uint)_server.Options.MaxMessageSize);  // MaxMessageSize
        writer.WriteUInt32(0);                                    // MaxChunkCount（0=无限制）

        await WriteFrameAsync(UaMessageType.Acknowledge, body.WrittenSpan.ToArray(), channelId: 0).ConfigureAwait(false);
    }

    // ============ OPN ============

    private async ValueTask HandleOpenSecureChannelAsync(byte[] frame, uint channelIdFromHeader)
    {
        var reader = new OpcUaBinaryReader(frame.AsSpan());
        string? policyUri = reader.ReadString();
        reader.ReadByteString();   // SenderCertificate
        reader.ReadByteString();   // ReceiverCertificateThumbprint
        uint sequenceNumber = reader.ReadUInt32();
        uint requestId = reader.ReadUInt32();

        if (policyUri != _server.Options.SecurityPolicyUri)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecurityChecksFailed, $"不支持的安全策略：{policyUri}").ConfigureAwait(false);
            return;
        }

        OpcUaNodeId typeId = reader.ReadNodeId();
        SkipRequestHeader(ref reader, out _, out uint requestHandle);
        uint clientProtocolVersion = reader.ReadUInt32();
        uint requestType = reader.ReadUInt32();     // 0=Issue, 1=Renew
        uint securityMode = reader.ReadUInt32();    // 1=None
        byte[]? clientNonce = reader.ReadByteString();
        uint requestedLifetime = reader.ReadUInt32();

        if (securityMode != 1)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecurityChecksFailed, "仅支持 MessageSecurityMode.None").ConfigureAwait(false);
            return;
        }

        OpcUaServer.ChannelState channel;
        if (requestType == 1 && _channel is not null)
        {
            channel = _server.RenewChannel(_channel.ChannelId) ?? _server.CreateChannel(_server.BuildEndpointUrl());
        }
        else
        {
            if (_channel is not null) _server.RemoveChannel(_channel.ChannelId);
            channel = _server.CreateChannel(_server.BuildEndpointUrl());
        }
        _channel = channel;

        // 响应体：AsymmetricAlgorithmHeader + SequenceHeader + OpenSecureChannelResponse
        var body = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteString(_server.Options.SecurityPolicyUri);
        writer.WriteNullableByteString(null);   // SenderCertificate
        writer.WriteNullableByteString(null);   // ReceiverCertificateThumbprint
        writer.WriteUInt32(++_outgoingSequence);   // SequenceNumber（通道级自增，含 OPN）
        writer.WriteUInt32(requestId);             // RequestId（回显）

        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 449));   // OpenSecureChannelResponse_Encoding_DefaultBinary
        WriteResponseHeader(ref writer, requestHandle, OpcUaStatusCodes.Good);
        writer.WriteUInt32(0);                  // ServerProtocolVersion
        writer.WriteUInt32(channel.ChannelId);  // SecurityToken.ChannelId
        writer.WriteUInt32(channel.TokenId);    // SecurityToken.TokenId
        writer.WriteDateTime(channel.CreatedAt);
        writer.WriteUInt32(channel.RevisedLifetimeMs);
        writer.WriteByteString(clientNonce ?? []);   // ServerNonce（None 策略：长度可用）

        await WriteFrameAsync(UaMessageType.OpenSecureChannel, body.WrittenSpan.ToArray(), channel.ChannelId).ConfigureAwait(false);
    }

    // ============ MSG ============

    private async ValueTask HandleMessageAsync(UaMessageHeader header, byte[] frame)
    {
        if (_channel is null || header.ChannelId != _channel.ChannelId)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecureChannelIdInvalid, "安全通道无效").ConfigureAwait(false);
            return;
        }

        var reader = new OpcUaBinaryReader(frame.AsSpan());
        uint tokenId = reader.ReadUInt32();
        uint sequenceNumber = reader.ReadUInt32();
        uint requestId = reader.ReadUInt32();

        OpcUaNodeId typeId = reader.ReadNodeId();
        ReadOnlySpan<byte> body = frame.AsSpan(reader.Position);

        var dispatcher = new ServiceDispatcher(this, _server);
        byte[] responseBody = dispatcher.Dispatch(typeId, body);

        // MSG 响应：SymmetricAlgorithmHeader{TokenId} + SequenceHeader{Seq, RequestId} + 响应体
        var outBody = new ArrayBufferWriter<byte>(responseBody.Length + 16);
        var writer = new OpcUaBinaryWriter(outBody);
        writer.WriteUInt32(tokenId);
        writer.WriteUInt32(++_outgoingSequence);   // SequenceNumber（通道级自增）
        writer.WriteUInt32(requestId);            // RequestId 回显
        Span<byte> target = outBody.GetSpan(responseBody.Length);
        responseBody.CopyTo(target);
        outBody.Advance(responseBody.Length);

        await WriteFrameAsync(UaMessageType.Message, outBody.WrittenSpan.ToArray(), _channel.ChannelId).ConfigureAwait(false);
    }

    // ============ 写出辅助 ============

    private async ValueTask WriteFrameAsync(UaMessageType type, byte[] body, uint channelId)
    {
        var buffer = new ArrayBufferWriter<byte>(body.Length + 12);
        bool hasChannel = type is UaMessageType.OpenSecureChannel or UaMessageType.CloseSecureChannel or UaMessageType.Message;
        int headerLength = hasChannel ? 12 : 8;

        Span<byte> span = buffer.GetSpan(headerLength);
        string code = type switch
        {
            UaMessageType.Hello => "HEL",
            UaMessageType.Acknowledge => "ACK",
            UaMessageType.Error => "ERR",
            UaMessageType.OpenSecureChannel => "OPN",
            UaMessageType.CloseSecureChannel => "CLO",
            _ => "MSG",
        };
        span[0] = (byte)code[0];
        span[1] = (byte)code[1];
        span[2] = (byte)code[2];
        span[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), body.Length + headerLength);
        if (hasChannel) BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), channelId);
        buffer.Advance(headerLength);

        Span<byte> payload = buffer.GetSpan(body.Length);
        body.CopyTo(payload);
        buffer.Advance(body.Length);

        await _stream.WriteAsync(buffer.WrittenSpan.ToArray(), _ct).ConfigureAwait(false);
        await _stream.FlushAsync(_ct).ConfigureAwait(false);
    }

    private async ValueTask WriteErrorAsync(uint statusCode, string reason)
    {
        var body = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteStatusCode(statusCode);
        writer.WriteString(reason);
        await WriteFrameAsync(UaMessageType.Error, body.WrittenSpan.ToArray(), 0).ConfigureAwait(false);
    }

    // ============ RequestHeader / ResponseHeader ============

    internal static void SkipRequestHeader(ref OpcUaBinaryReader reader, out OpcUaNodeId authenticationToken, out uint requestHandle)
    {
        authenticationToken = reader.ReadNodeId();
        reader.ReadDateTime();      // Timestamp
        requestHandle = reader.ReadUInt32();
        reader.ReadUInt32();        // ReturnDiagnostics
        reader.ReadString();        // AuditEntryId
        reader.ReadUInt32();        // TimeoutHint
        (OpcUaNodeId _, bool hasBody, int bodyLength) = reader.ReadExtensionObjectHeader();
        if (hasBody) reader.Skip(bodyLength);
    }

    internal static void WriteResponseHeader(ref OpcUaBinaryWriter writer, uint requestHandle, uint serviceResult)
    {
        writer.WriteDateTime(DateTime.UtcNow);   // Timestamp
        writer.WriteUInt32(requestHandle);       // RequestHandle
        writer.WriteStatusCode(serviceResult);   // ServiceResult
        writer.WriteEmptyDiagnosticInfo();       // ServiceDiagnostics
        writer.WriteInt32(0);                    // StringTable
        writer.WriteNodeId(OpcUaNodeId.Null);    // AdditionalHeader：空 ExtensionObject
        writer.WriteByte(0);
    }
}
