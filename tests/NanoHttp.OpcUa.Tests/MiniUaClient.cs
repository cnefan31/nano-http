using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;

namespace NanoHttp.OpcUa.Tests;

/// <summary>极简 UA-TCP 测试客户端：只实现本测试需要的握手与服务调用。</summary>
internal sealed class MiniUaClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private uint _tokenId;
    private uint _sequence = 1;
    private uint _requestId;

    private MiniUaClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    /// <summary>通道 ID（握手后可用）。</summary>
    public uint ChannelId { get; private set; }

    /// <summary>连接并完成 HEL / OPN 握手。</summary>
    public static async Task<MiniUaClient> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port).ConfigureAwait(false);
        var client = new MiniUaClient(tcp);
        await client.HandshakeAsync(port).ConfigureAwait(false);
        return client;
    }

    private async Task HandshakeAsync(int port)
    {
        string url = $"opc.tcp://127.0.0.1:{port}";

        var hel = new ArrayBufferWriter<byte>(64);
        var helWriter = new OpcUaBinaryWriter(hel);
        helWriter.WriteUInt32(0);       // ProtocolVersion
        helWriter.WriteUInt32(65536);   // ReceiveBufferSize
        helWriter.WriteUInt32(65536);   // SendBufferSize
        helWriter.WriteUInt32(0);       // MaxMessageSize
        helWriter.WriteUInt32(0);       // MaxChunkCount
        helWriter.WriteString(url);

        await SendAsync("HEL", "F", hel.WrittenSpan.ToArray(), channel: null).ConfigureAwait(false);
        (string Code, byte[] Body) ack = await ReceiveAsync().ConfigureAwait(false);
        if (ack.Code != "ACK") throw new IOException($"期望 ACK，收到 {ack.Code}");

        byte[] opnBody = BuildOpenSecureChannelRequest();
        await SendAsync("OPN", "F", opnBody, channel: 0).ConfigureAwait(false);
        (string opnCode, byte[] opnPayload) = await ReceiveAsync().ConfigureAwait(false);
        if (opnCode != "OPN")
        {
            throw new IOException($"期望 OPN，收到 {opnCode}：{System.Text.Encoding.UTF8.GetString(opnPayload)}");
        }

        var reader = new OpcUaBinaryReader(opnPayload.AsSpan());
        reader.ReadString();        // SecurityPolicyUri
        reader.ReadByteString();    // SenderCertificate
        reader.ReadByteString();    // ReceiverCertificateThumbprint
        reader.ReadUInt32();        // SequenceNumber
        reader.ReadUInt32();        // RequestId
        reader.ReadNodeId();        // TypeId = OpenSecureChannelResponse
        SkipResponseHeader(ref reader);

        reader.ReadUInt32();        // ServerProtocolVersion
        ChannelId = reader.ReadUInt32();   // SecurityToken.ChannelId
        _tokenId = reader.ReadUInt32();    // SecurityToken.TokenId
    }

    private static byte[] BuildOpenSecureChannelRequest()
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteString("http://opcfoundation.org/UA/SecurityPolicy#None");
        writer.WriteInt32(-1);   // SenderCertificate（null）
        writer.WriteInt32(-1);   // ReceiverCertificateThumbprint（null）
        writer.WriteUInt32(1);   // SequenceNumber
        writer.WriteUInt32(1);   // RequestId
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 446));   // OpenSecureChannelRequest
        WriteRequestHeader(ref writer, OpcUaNodeId.Null, 1);
        writer.WriteUInt32(0);       // ClientProtocolVersion
        writer.WriteUInt32(0);       // RequestType = Issue
        writer.WriteUInt32(1);       // SecurityMode = None
        writer.WriteInt32(0);        // ClientNonce（空）
        writer.WriteUInt32(3_600_000);   // RequestedLifetime
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>发送一条 MSG 请求，返回（响应 TypeId，响应体 reader 位置之后的数据）。</summary>
    public async Task<(uint TypeId, byte[] Body)> SendRequestAsync(uint requestTypeId, byte[] parameters)
    {
        var buffer = new ArrayBufferWriter<byte>(parameters.Length + 128);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteUInt32(_tokenId);
        writer.WriteUInt32(_sequence);
        writer.WriteUInt32(++_requestId);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, requestTypeId));

        Span<byte> payload = buffer.GetSpan(parameters.Length);
        parameters.CopyTo(payload);
        buffer.Advance(parameters.Length);

        await SendAsync("MSG", "F", buffer.WrittenSpan.ToArray(), ChannelId).ConfigureAwait(false);
        (string code, byte[] response) = await ReceiveAsync().ConfigureAwait(false);
        if (code == "ERR")
        {
            var errReader = new OpcUaBinaryReader(response.AsSpan());
            uint statusCode = errReader.ReadUInt32();
            string? reason = errReader.ReadString();
            throw new OpcUaDecodeException($"ERR 0x{statusCode:X8} {reason}");
        }

        var reader = new OpcUaBinaryReader(response.AsSpan());
        reader.ReadUInt32();   // TokenId
        reader.ReadUInt32();   // SequenceNumber
        reader.ReadUInt32();   // RequestId
        OpcUaNodeId responseTypeId = reader.ReadNodeId();
        return (responseTypeId.IsString ? 0u : responseTypeId.NumericIdentifier, response[reader.Position..]);
    }

    /// <summary>跳过 ResponseHeader，返回服务结果状态码。</summary>
    public static uint SkipResponseHeader(ref OpcUaBinaryReader reader)
    {
        reader.ReadDateTime();       // Timestamp
        reader.ReadUInt32();         // RequestHandle
        uint serviceResult = reader.ReadUInt32();
        reader.SkipDiagnosticInfo();
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++) reader.ReadString();
        reader.ReadNodeId();         // AdditionalHeader.TypeId
        reader.ReadByte();           // ExtensionObject encoding
        return serviceResult;
    }

    /// <summary>写一个空 RequestHeader。</summary>
    public static void WriteRequestHeader(ref OpcUaBinaryWriter writer, OpcUaNodeId authToken, uint handle)
    {
        writer.WriteNodeId(authToken);
        writer.WriteDateTime(DateTime.UtcNow);
        writer.WriteUInt32(handle);
        writer.WriteUInt32(0);       // ReturnDiagnostics
        writer.WriteString(null);    // AuditEntryId
        writer.WriteUInt32(5000);    // TimeoutHint
        writer.WriteNodeId(OpcUaNodeId.Null);   // AdditionalHeader
        writer.WriteByte(0);
    }

    private async Task<(string Code, byte[] Body)> ReceiveAsync()
    {
        byte[] head = await ReadExactAsync(8).ConfigureAwait(false);
        string code = $"{(char)head[0]}{(char)head[1]}{(char)head[2]}";
        int size = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
        byte[] rest = await ReadExactAsync(size - 8).ConfigureAwait(false);

        if (code is "MSG" or "OPN" or "CLO")
        {
            // 安全消息：前 4 字节是 ChannelId
            return (code, rest[4..]);
        }
        return (code, rest);
    }

    private async Task<byte[]> ReadExactAsync(int count)
    {
        byte[] buffer = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(read, count - read)).ConfigureAwait(false);
            if (n == 0) throw new IOException("连接被服务端关闭");
            read += n;
        }
        return buffer;
    }

    private async Task SendAsync(string code, string chunk, byte[] body, uint? channel)
    {
        bool hasChannel = code is "OPN" or "MSG" or "CLO";
        int headerLength = hasChannel ? 12 : 8;

        byte[] frame = new byte[headerLength + body.Length];
        frame[0] = (byte)code[0];
        frame[1] = (byte)code[1];
        frame[2] = (byte)code[2];
        frame[3] = (byte)chunk[0];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), frame.Length);
        if (hasChannel) BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), channel ?? 0);
        body.CopyTo(frame.AsSpan(headerLength));

        await _stream.WriteAsync(frame).ConfigureAwait(false);
        await _stream.FlushAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch (IOException) { }
        _tcp.Dispose();
    }
}
