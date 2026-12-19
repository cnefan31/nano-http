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
