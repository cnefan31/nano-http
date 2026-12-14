namespace NanoHttp.Internal;

/// <summary>
/// 常见请求头名的驻留表：字节与规范写法完全一致时返回驻留字面量，省掉一次字符串分配。
/// <para>
/// 只做「字节与规范名逐字节相同」的匹配：大小写与原样保持不变（客户端发
/// <c>host</c> 仍得到 <c>host</c>），因此不改变 <c>NanoRequest.Headers.Names</c> 的可见值。
/// 思路对齐 Kestrel 的 <c>HeaderNames</c>（它返回常量，不做大小写归一）。
/// </para>
/// </summary>
internal static class KnownHeaderNames
{
    public static string Get(ReadOnlySpan<byte> name)
    {
        switch (name.Length)
        {
            case 4:
                if (name.SequenceEqual("Host"u8)) return "Host";
                if (name.SequenceEqual("Date"u8)) return "Date";
                break;
            case 5:
                if (name.SequenceEqual("Range"u8)) return "Range";
                if (name.SequenceEqual("Allow"u8)) return "Allow";
                break;
            case 6:
                if (name.SequenceEqual("Accept"u8)) return "Accept";
                if (name.SequenceEqual("Cookie"u8)) return "Cookie";
                if (name.SequenceEqual("Origin"u8)) return "Origin";
                if (name.SequenceEqual("Expect"u8)) return "Expect";
                break;
            case 7:
                if (name.SequenceEqual("Referer"u8)) return "Referer";
                if (name.SequenceEqual("Upgrade"u8)) return "Upgrade";
                break;
            case 10:
                if (name.SequenceEqual("User-Agent"u8)) return "User-Agent";
                if (name.SequenceEqual("Connection"u8)) return "Connection";
                if (name.SequenceEqual("Keep-Alive"u8)) return "Keep-Alive";
                break;
            case 12:
                if (name.SequenceEqual("Content-Type"u8)) return "Content-Type";
                if (name.SequenceEqual("Cache-Control"u8)) return "Cache-Control";
                if (name.SequenceEqual("Authorization"u8)) return "Authorization";
                break;
            case 14:
                if (name.SequenceEqual("Content-Length"u8)) return "Content-Length";
                if (name.SequenceEqual("If-None-Match"u8)) return "If-None-Match";
                break;
            case 15:
                if (name.SequenceEqual("Accept-Encoding"u8)) return "Accept-Encoding";
                break;
            case 16:
                if (name.SequenceEqual("Accept-Language"u8)) return "Accept-Language";
                break;
            case 17:
                if (name.SequenceEqual("Sec-WebSocket-Key"u8)) return "Sec-WebSocket-Key";
                if (name.SequenceEqual("If-Modified-Since"u8)) return "If-Modified-Since";
                if (name.SequenceEqual("Transfer-Encoding"u8)) return "Transfer-Encoding";
                break;
            case 19:
                if (name.SequenceEqual("Content-Disposition"u8)) return "Content-Disposition";
                break;
            case 21:
                if (name.SequenceEqual("Sec-WebSocket-Version"u8)) return "Sec-WebSocket-Version";
                break;
            case 22:
                if (name.SequenceEqual("Sec-WebSocket-Protocol"u8)) return "Sec-WebSocket-Protocol";
                break;
        }

        return name.GetAsciiStringOrFallback();
    }

    private static string GetAsciiStringOrFallback(this ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Parsing.HttpUtilities.GetAsciiString(bytes);
        }
        catch (InvalidOperationException)
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
    }
}
