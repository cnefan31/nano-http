using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using NanoHttp.OpcUa.Encoding;
using NanoHttp.OpcUa.Services;
using NanoHttp.OpcUa.Transport;

namespace NanoHttp.OpcUa;

/// <summary>一条 UA-TCP 连接：读取帧、重组成消息、分发服务、写回响应。</summary>
internal sealed class UaConnection
{
    private readonly OpcUaServer _server;
    private readonly Stream _stream;
    private readonly CancellationToken _ct;

    /// <summary>接收缓冲：未消费的字节（可含下一帧的开头）始终保留在 <c>_buffer[0.._bufferCount)</c>。</summary>
    private readonly byte[] _buffer = new byte[8192];
    private int _bufferCount;

    private OpcUaServer.ChannelState? _channel;

    /// <summary>是否已完成 HEL 握手（决定用握手超时还是空闲超时）。</summary>
    private bool _helloReceived;

    /// <summary>本连接当前绑定的会话（服务处理器读写）。</summary>
    internal OpcUaServer.SessionState? Session { get; set; }

    /// <summary>服务端发出的 SequenceNumber（通道级自增，含 OPN 与 MSG）。</summary>
    private uint _outgoingSequence;

    /// <summary>客户端在 HEL 里通告的接收能力（分块上限）。</summary>
    private int _peerMaxChunkSize = 65536;
    private int _peerMaxMessageSize;

    /// <summary>正在重组的消息（多块 C 帧）。</summary>
    private readonly ArrayBufferWriter<byte> _reassembly = new();

    /// <summary>一条被拆成多块的消息状态。</summary>
    private bool _reassembling;
    private uint _reassemblyRequestId;
    private uint _reassemblyChannelId;
    private uint _reassemblyChunkCount;

    /// <summary>本连接唯一标识（用于日志/诊断）。</summary>
    private readonly long _connectionId;
    private static long s_nextConnectionId;

    public UaConnection(OpcUaServer server, Stream stream, CancellationToken ct)
    {
        _server = server;
        _stream = stream;
        _ct = ct;
        _connectionId = Interlocked.Increment(ref s_nextConnectionId);
    }

    /// <summary>本连接的诊断 ID。</summary>
    internal long ConnectionId => _connectionId;

    /// <summary>
    /// 写锁：读循环（同步响应）与订阅引擎（延迟 Publish 响应）都会写同一流，
    /// 必须串行，否则两条 MSG 帧会交错损坏。
    /// </summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>本连接的 Browse 续传点表（CP 十六进制 → 状态）。</summary>
    internal Dictionary<string, OpcUaContinuationPoint> ContinuationPoints { get; } = new();

    // ============ 延迟响应的异步写出通道 ============

    // 有界 + DropOldest：订阅通知推送是异步泵，客户端不读时不能无限堆积（内存放大）。
    // 丢旧帧只会让客户端漏掉一次数据变化通知（订阅语义允许，下一次变化会补上）。
    private readonly System.Threading.Channels.Channel<(uint TokenId, uint RequestId, byte[] Body)> _deferred =
        System.Threading.Channels.Channel.CreateBounded<(uint, uint, byte[])>(
            new System.Threading.Channels.BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            });

    private Task? _deferredPump;

    /// <summary>把一条要延迟写出的响应排入本连接的写出队列（订阅引擎用，不阻塞调用方）。</summary>
    internal void EnqueueResponse(uint tokenId, uint requestId, byte[] body)
    {
        if (!_deferred.Writer.TryWrite((tokenId, requestId, body))) return;
        EnsureDeferredPump();
    }

    private void EnsureDeferredPump()
    {
        if (_deferredPump is not null && !_deferredPump.IsCompleted) return;
        _deferredPump = Task.Run(async () =>
        {
            try
            {
                while (await _deferred.Reader.WaitToReadAsync(_ct).ConfigureAwait(false))
                {
                    while (_deferred.Reader.TryRead(out (uint TokenId, uint RequestId, byte[] Body) item))
                    {
                        try
                        {
                            await WriteResponseMessageAsync(item.TokenId, item.RequestId, item.Body).ConfigureAwait(false);
                        }
                        catch (IOException) { return; }
                        catch (SocketException) { return; }
                        catch (ObjectDisposedException) { return; }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    /// <summary>强制中止连接（停机用）。</summary>
    internal void Abort()
    {
        try { _stream.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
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
                    await HandleOpenSecureChannelAsync(frame).ConfigureAwait(false);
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
        if (Session is not null)
        {
            _server.RemoveSession(Session.AuthenticationToken);
            Session = null;
        }
        _reassembling = false;
        _reassembly.Clear();
    }

    // ============ 帧读取（粘包安全） ============

    private UaMessageHeader _header;
    private byte[]? _frame;

    private async ValueTask<bool> TryReadFrameAsync()
    {
        // 先凑够 8 字节头
        while (_bufferCount < 8)
        {
            int read = await ReadWithTimeoutAsync(_buffer.AsMemory(_bufferCount, _buffer.Length - _bufferCount)).ConfigureAwait(false);
            if (read == 0) return false;
            _bufferCount += read;
        }

        if (!UaMessageHeader.TryParse(_buffer.AsSpan(0, 8), out UaMessageType type, out UaChunkType chunk, out int size))
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTypeInvalid, "无法解析帧头").ConfigureAwait(false);
            return false;
        }

        if (size < 8 || size > _server.Options.MaxMessageSize)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTooLarge, "消息过大").ConfigureAwait(false);
            return false;
        }

        int headerLength = type is UaMessageType.Hello or UaMessageType.Acknowledge or UaMessageType.Error ? 8 : 12;

        // 读满整帧：若缓冲放不下则先扩容（保留已有字节）。
        if (size > _buffer.Length)
        {
            byte[] bigger = new byte[size];
            Array.Copy(_buffer, bigger, _bufferCount);
            while (_bufferCount < size)
            {
                int read = await ReadWithTimeoutAsync(bigger.AsMemory(_bufferCount, size - _bufferCount)).ConfigureAwait(false);
                if (read == 0) return false;
                _bufferCount += read;
            }
            uint channelIdBig = headerLength == 12 ? BinaryPrimitives.ReadUInt32LittleEndian(bigger.AsSpan(8, 4)) : 0;
            _header = new UaMessageHeader { Type = type, Chunk = chunk, Size = size, ChannelId = channelIdBig };
            _frame = bigger[headerLength..size];
            // 若同一个 TCP 段里还有后续字节，把它们搬到 _buffer 开头（不支持跨 buffer 的残留）：
            _bufferCount = 0;
            return true;
        }

        while (_bufferCount < size)
        {
            int read = await ReadWithTimeoutAsync(_buffer.AsMemory(_bufferCount, _buffer.Length - _bufferCount)).ConfigureAwait(false);
            if (read == 0) return false;
            _bufferCount += read;
        }

        uint channelId = headerLength == 12 ? BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(8, 4)) : 0;
        _header = new UaMessageHeader { Type = type, Chunk = chunk, Size = size, ChannelId = channelId };
        _frame = _buffer[headerLength..size];

        // 关键：把剩余字节（下一帧的开头）搬到缓冲区前部，而不是丢弃。
        int leftover = _bufferCount - size;
        if (leftover > 0)
        {
            Array.Copy(_buffer, size, _buffer, 0, leftover);
        }
        _bufferCount = leftover;
        return true;
    }

    /// <summary>
    /// 带超时的单次读取：未收到 HEL 用 <c>HandshakeTimeoutMilliseconds</c>，收到之后用
    /// <c>IdleTimeoutMilliseconds</c>（0 = 不设超时）。超时返回 0，调用方按「连接结束」处理。
    /// </summary>
    private async ValueTask<int> ReadWithTimeoutAsync(Memory<byte> buffer)
    {
        int timeoutMs = _helloReceived
            ? _server.Options.IdleTimeoutMilliseconds
            : _server.Options.HandshakeTimeoutMilliseconds;
        if (timeoutMs <= 0)
        {
            return await _stream.ReadAsync(buffer, _ct).ConfigureAwait(false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await _stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
        {
            // 超时：静默关闭（对端已失联，回 ERR 也写不出去）。
            return 0;
        }
    }

    // ============ HEL / ACK ============

    private async ValueTask HandleHelloAsync()
    {
        var reader = new OpcUaBinaryReader(_frame.AsSpan());
        uint protocolVersion = reader.ReadUInt32();
        uint receiveBufferSize = reader.ReadUInt32();
        reader.ReadUInt32();   // SendBufferSize
        uint maxMessageSize = reader.ReadUInt32();
        uint maxChunkCount = reader.ReadUInt32();
        reader.ReadString();   // EndpointUrl

        if (protocolVersion != 0)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadProtocolVersionUnsupported, "仅支持 UA-TCP 协议版本 0").ConfigureAwait(false);
            return;
        }

        _helloReceived = true;

        // 记住对端能力（用于分块发送）。
        if (receiveBufferSize > 0)
        {
            int serverMaxChunk = _server.Options.MaxChunkSize > 0 ? _server.Options.MaxChunkSize : 65536;
            _peerMaxChunkSize = (int)Math.Min(receiveBufferSize, (uint)serverMaxChunk);
        }
        _peerMaxMessageSize = maxMessageSize > 0 ? (int)Math.Min(maxMessageSize, int.MaxValue) : 0;
        _ = maxChunkCount;

        var body = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteUInt32(0);                                     // ProtocolVersion
        writer.WriteUInt32(65536);                                 // ReceiveBufferSize
        writer.WriteUInt32(65536);                                 // SendBufferSize
        writer.WriteUInt32((uint)_server.Options.MaxMessageSize);   // MaxMessageSize
        writer.WriteUInt32(0);                                     // MaxChunkCount（0=无限制）

        await WriteFrameAsync(UaMessageType.Acknowledge, body.WrittenSpan.ToArray(), channelId: 0).ConfigureAwait(false);
    }

    // ============ OPN ============

    private async ValueTask HandleOpenSecureChannelAsync(byte[] frame)
    {
        var reader = new OpcUaBinaryReader(frame.AsSpan());
        string? policyUri = reader.ReadString();
        reader.ReadByteString();   // SenderCertificate
        reader.ReadByteString();   // ReceiverCertificateThumbprint
        reader.ReadUInt32();       // SequenceNumber
        uint requestId = reader.ReadUInt32();

        if (policyUri != _server.Options.SecurityPolicyUri)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecurityChecksFailed, $"不支持的安全策略：{policyUri}").ConfigureAwait(false);
            return;
        }

        reader.ReadNodeId();       // TypeId
        SkipRequestHeader(ref reader, out _, out uint requestHandle);
        reader.ReadUInt32();       // ClientProtocolVersion
        uint requestType = reader.ReadUInt32();     // 0=Issue, 1=Renew
        uint securityMode = reader.ReadUInt32();    // 1=None
        byte[]? clientNonce = reader.ReadByteString();
        reader.ReadUInt32();       // RequestedLifetime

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

        var body = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(body);
        writer.WriteString(_server.Options.SecurityPolicyUri);
        writer.WriteNullableByteString(null);   // SenderCertificate
        writer.WriteNullableByteString(null);   // ReceiverCertificateThumbprint
        writer.WriteUInt32(++_outgoingSequence);   // SequenceNumber
        writer.WriteUInt32(requestId);             // RequestId 回显

        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 449));   // OpenSecureChannelResponse
        WriteResponseHeader(ref writer, requestHandle, OpcUaStatusCodes.Good);
        writer.WriteUInt32(0);                  // ServerProtocolVersion
        writer.WriteUInt32(channel.ChannelId);
        writer.WriteUInt32(channel.TokenId);
        writer.WriteDateTime(channel.CreatedAt);
        writer.WriteUInt32(channel.RevisedLifetimeMs);
        writer.WriteByteString(clientNonce ?? []);   // ServerNonce（None 策略）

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

        // 分块重组：C（中间帧）累积，F（单帧/末帧）合并后处理；A（中止帧）丢弃。
        byte[] message;
        if (header.Chunk == UaChunkType.Abort)
        {
            _reassembling = false;
            _reassembly.Clear();
            return;
        }

        if (header.Chunk == UaChunkType.Intermediate)
        {
            // frame = SymmetricAlgorithmHeader{TokenId} + SequenceHeader{seq, reqId} + body part
            if (frame.Length < 12) return;
            uint chunkRequestId = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8, 4));
            if (_reassembling && chunkRequestId != _reassemblyRequestId)
            {
                // 交错请求不合法：丢弃旧的
                _reassembling = false;
                _reassembly.Clear();
            }
            if (!_reassembling)
            {
                _reassembling = true;
                _reassemblyRequestId = chunkRequestId;
                _reassemblyChannelId = header.ChannelId;
                _reassemblyChunkCount = 0;
                _reassembly.Clear();
                // 首块连 12 字节头一起留，重组体与单帧形状一致。
                _reassembly.Write(frame.AsSpan(0, 12));
            }
            _reassemblyChunkCount++;
            if (_reassemblyChunkCount > 4096)
            {
                _reassembling = false;
                _reassembly.Clear();
                await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTooLarge, "分块过多").ConfigureAwait(false);
                return;
            }
            _reassembly.Write(frame.AsSpan(12));
            if (_reassembly.WrittenCount > _server.Options.MaxMessageSize)
            {
                _reassembling = false;
                _reassembly.Clear();
                await WriteErrorAsync(OpcUaStatusCodes.BadTcpMessageTooLarge, "消息过大").ConfigureAwait(false);
                return;
            }
            return;
        }

        if (_reassembling)
        {
            // 末帧：拼接最后一块（丢掉它自己的 12 字节头）
            if (frame.Length < 12)
            {
                _reassembling = false;
                _reassembly.Clear();
                return;
            }
            uint chunkRequestId = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8, 4));
            if (chunkRequestId != _reassemblyRequestId)
            {
                _reassembling = false;
                _reassembly.Clear();
                return;
            }
            _reassembly.Write(frame.AsSpan(12));
            message = _reassembly.WrittenSpan.ToArray();
            _reassembling = false;
            _reassembly.Clear();
        }
        else
        {
            message = frame;
        }

        var reader = new OpcUaBinaryReader(message.AsSpan());
        uint tokenId = reader.ReadUInt32();
        reader.ReadUInt32();            // SequenceNumber
        uint requestId = reader.ReadUInt32();

        bool tokenValid = tokenId == _channel.TokenId
            || (tokenId == _channel.PreviousTokenId && DateTime.UtcNow <= _channel.PreviousTokenValidUntil);
        if (!tokenValid)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecureChannelTokenUnknown, "安全令牌无效或已过期").ConfigureAwait(false);
            return;
        }

        // 通道令牌过期：客户端必须先 Renew（OPN 请求）再用。生命周期由 CreatedAt + RevisedLifetimeMs 判定。
        if (_channel.RevisedLifetimeMs > 0
            && (DateTime.UtcNow - _channel.CreatedAt).TotalMilliseconds > _channel.RevisedLifetimeMs)
        {
            await WriteErrorAsync(OpcUaStatusCodes.BadSecureChannelTokenUnknown, "安全通道令牌已过期，需先续期").ConfigureAwait(false);
            return;
        }

        OpcUaNodeId typeId = reader.ReadNodeId();
        ReadOnlySpan<byte> body = message.AsSpan(reader.Position);

        _currentTokenId = tokenId;
        _currentRequestId = requestId;

        var dispatcher = new ServiceDispatcher(this, _server);
        byte[] responseBody = dispatcher.Dispatch(typeId, body);

        // 空数组 = 延迟响应（Publish 由订阅引擎稍后写出），此处不写。
        if (responseBody.Length == 0) return;

        await WriteResponseMessageAsync(tokenId, requestId, responseBody).ConfigureAwait(false);
    }

    private uint _currentTokenId;
    private uint _currentRequestId;

    /// <summary>本连接最近一次请求的 RequestId（供服务的延迟响应如 Publish 使用）。</summary>
    internal uint LastRequestId => _currentRequestId;

    /// <summary>本连接最近一次请求的 TokenId（延迟响应时写 SymmetricAlgorithmHeader）。</summary>
    internal uint LastTokenId => _currentTokenId;

    /// <summary>写一条 MSG 响应（自动按对端接收缓冲分块）。</summary>
    internal async ValueTask WriteResponseMessageAsync(uint tokenId, uint requestId, byte[] responseBody)
    {
        uint channelId = _channel?.ChannelId ?? 0;
        await WriteMessageChunksAsync(tokenId, requestId, responseBody, channelId).ConfigureAwait(false);
    }

    private async ValueTask WriteMessageChunksAsync(uint tokenId, uint requestId, byte[] body, uint channelId)
    {
        // 每块可用载荷 = 对端接收缓冲 - 12(头) - 4(tokenId) - 8(sequence header)
        int chunkSize = Math.Max(_peerMaxChunkSize, 1024);
        int perChunk = chunkSize - 12 - 4 - 8;
        if (perChunk < 256) perChunk = 256;

        await _writeLock.WaitAsync(_ct).ConfigureAwait(false);
        try
        {
            await WriteMessageChunksCoreAsync(tokenId, requestId, body, channelId, perChunk).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask WriteMessageChunksCoreAsync(uint tokenId, uint requestId, byte[] body, uint channelId, int perChunk)
    {
        int offset = 0;
        do
        {
            int take = Math.Min(perChunk, body.Length - offset);
            bool last = offset + take >= body.Length;

            var buffer = new ArrayBufferWriter<byte>(take + 24);
            var writer = new OpcUaBinaryWriter(buffer);
            // UA-TCP 头
            byte[] headerBytes = new byte[12];
            headerBytes[0] = (byte)'M';
            headerBytes[1] = (byte)'S';
            headerBytes[2] = (byte)'G';
            headerBytes[3] = last ? (byte)'F' : (byte)'C';
            BinaryPrimitives.WriteInt32LittleEndian(headerBytes.AsSpan(4), take + 24);
            BinaryPrimitives.WriteUInt32LittleEndian(headerBytes.AsSpan(8), channelId);

            Span<byte> span = buffer.GetSpan(headerBytes.Length);
            headerBytes.CopyTo(span);
            buffer.Advance(headerBytes.Length);

            writer = new OpcUaBinaryWriter(buffer);
            writer.WriteUInt32(tokenId);
            writer.WriteUInt32(++_outgoingSequence);
            writer.WriteUInt32(requestId);
            if (take > 0)
            {
                Span<byte> payload = buffer.GetSpan(take);
                body.AsSpan(offset, take).CopyTo(payload);
                buffer.Advance(take);
            }

            await _stream.WriteAsync(buffer.WrittenSpan.ToArray(), _ct).ConfigureAwait(false);
            offset += take;
        }
        while (offset < body.Length);

        await _stream.FlushAsync(_ct).ConfigureAwait(false);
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

        await _writeLock.WaitAsync(_ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(buffer.WrittenSpan.ToArray(), _ct).ConfigureAwait(false);
            await _stream.FlushAsync(_ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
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
