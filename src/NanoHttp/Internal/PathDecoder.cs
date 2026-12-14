using System.Text;
using NanoHttp.Parsing;

namespace NanoHttp.Internal;

/// <summary>
/// 请求路径解码：百分号解码（UTF-8）后去除点段（<c>.</c> / <c>..</c>）。
/// 与 Kestrel <c>PathDecoder</c> 语义对齐：非法转义序列原样保留，不抛异常。
/// </summary>
internal static class PathDecoder
{
    public static string Decode(ReadOnlySpan<byte> path, bool isEncoded, string target)
    {
        if (!isEncoded)
        {
            return path.Length == target.Length ? target : path.GetAsciiStringOrFallback();
        }

        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(path.Length + 1);
        try
        {
            int length = DecodeInPlace(buffer, path);

            if (!path.SequenceEqual(buffer.AsSpan(0, length)))
            {
                return Encoding.UTF8.GetString(buffer, 0, length);
            }

            return buffer.AsSpan(0, length).GetAsciiStringOrFallback();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string GetAsciiStringOrFallback(this ReadOnlySpan<byte> bytes)
    {
        // 未编码的路径按 ASCII 解释；非 ASCII 字节（极少见）按 UTF-8 兜底，避免抛异常。
        try
        {
            return HttpUtilities.GetAsciiString(bytes);
        }
        catch (InvalidOperationException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>百分号解码：解码结果比输入短或相等；返回新长度。</summary>
    private static int DecodeInPlace(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        int written = 0;
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];
            if (b == (byte)'%' && i + 2 < source.Length)
            {
                int hi = HexValue(source[i + 1]);
                int lo = HexValue(source[i + 2]);
                if (hi >= 0 && lo >= 0)
                {
                    destination[written++] = (byte)((hi << 4) | lo);
                    i += 2;
                    continue;
                }
            }
            destination[written++] = b;
        }

        return written;
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };
}
