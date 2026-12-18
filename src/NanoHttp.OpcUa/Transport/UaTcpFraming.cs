using System.Buffers;
using System.Buffers.Binary;

namespace NanoHttp.OpcUa.Transport;

/// <summary>UA-TCP 消息类型（Part 6 §6.7.2）。</summary>
internal enum UaMessageType
{
    Hello,
    Acknowledge,
    Error,
    OpenSecureChannel,
    CloseSecureChannel,
    Message,
}

/// <summary>UA-TCP 分块类型。</summary>
internal enum UaChunkType
{
    /// <summary>单帧：F。</summary>
    Final,

    /// <summary>中间帧：C。</summary>
    Intermediate,

    /// <summary>中止帧：A。</summary>
    Abort,
}

/// <summary>
/// 一条 UA-TCP 消息头（Part 6 §6.7.2）。
/// HEL / ACK / ERR：8 字节（3 字符类型 + 1 字节分块 + UInt32 长度）。
/// OPN / CLO / MSG：再加 4 字节 channelId，共 12 字节。
/// </summary>
internal readonly struct UaMessageHeader
{
    /// <summary>帧类型（3 ASCII 字符）。</summary>
    public UaMessageType Type { get; init; }

    /// <summary>分块类型。</summary>
    public UaChunkType Chunk { get; init; }

    /// <summary>整个包的字节数（含头部）。</summary>
    public int Size { get; init; }

    /// <summary>安全通道 ID（仅 OPN/CLO/MSG）。</summary>
    public uint ChannelId { get; init; }

    /// <summary>头部长度。</summary>
    public int HeaderLength => Type is UaMessageType.Hello or UaMessageType.Acknowledge or UaMessageType.Error ? 8 : 12;

    /// <summary>尝试从缓冲区解析 8 字节头；返回 false 表示合法长度不足或类型不认识。</summary>
    public static bool TryParse(ReadOnlySpan<byte> header, out UaMessageType type, out UaChunkType chunk, out int size)
    {
        type = default;
        chunk = UaChunkType.Final;
        size = 0;

        if (header.Length < 8) return false;

        string code = $"{(char)header[0]}{(char)header[1]}{(char)header[2]}";
        switch (code)
        {
            case "HEL": type = UaMessageType.Hello; break;
            case "ACK": type = UaMessageType.Acknowledge; break;
            case "ERR": type = UaMessageType.Error; break;
            case "OPN": type = UaMessageType.OpenSecureChannel; break;
            case "CLO": type = UaMessageType.CloseSecureChannel; break;
            case "MSG": type = UaMessageType.Message; break;
            default: return false;
        }

        chunk = header[3] switch
        {
            (byte)'F' => UaChunkType.Final,
            (byte)'C' => UaChunkType.Intermediate,
            (byte)'A' => UaChunkType.Abort,
            _ => UaChunkType.Final,
        };

        size = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
        return size >= 8;
    }
}

/// <summary>UA-TCP 帧的读写辅助（消息头、错误帧）。</summary>
internal static class UaTcpFraming
{
    /// <summary>写一条消息头（8 或 12 字节）到 <paramref name="writer"/>。</summary>
    public static void WriteHeader(IBufferWriter<byte> writer, UaMessageType type, UaChunkType chunk, int bodyLength, uint channelId = 0)
    {
        Span<byte> span = writer.GetSpan(12);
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
        span[3] = (byte)(chunk switch
        {
            UaChunkType.Intermediate => 'C',
            UaChunkType.Abort => 'A',
            _ => 'F',
        });

        bool hasChannel = type is UaMessageType.OpenSecureChannel or UaMessageType.CloseSecureChannel or UaMessageType.Message;
        int headerLength = hasChannel ? 12 : 8;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), bodyLength + headerLength);
        if (hasChannel)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), channelId);
        }
        writer.Advance(headerLength);
    }

    /// <summary>构造一条 ERR 帧（错误码 + 原因）。</summary>
    public static byte[] BuildErrorFrame(uint statusCode, string reason)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(64);
        var writer = new Encoding.OpcUaBinaryWriter(buffer);
        // 先写头，稍后修正长度
        Span<byte> placeholder = buffer.GetSpan(8);
        buffer.Advance(8);
        writer.WriteStatusCode(statusCode);
        writer.WriteString(reason);
        // 把长度写回头部
        byte[] result = buffer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4, 4), result.Length);
        result[0] = (byte)'E';
        result[1] = (byte)'R';
        result[2] = (byte)'R';
        result[3] = (byte)'F';
        return result;
    }
}
