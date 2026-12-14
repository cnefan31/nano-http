namespace NanoHttp.Internal;

/// <summary>
/// 常见请求头名的驻留表：字节与规范写法完全一致时返回驻留字面量，省掉一次字符串分配。
/// <para>
/// 只做「字节与规范名逐字节相同」的匹配：大小写与原样保持不变（客户端发
/// <c>host</c> 仍得到 <c>host</c>），因此不改变 <c>NanoRequest.Headers.Names</c> 的可见值。
/// 思路对齐 Kestrel 的 <c>HeaderNames</c>（它返回常量，不做大小写归一）。
/// </para>
/// <para>
/// 同时给出槽位号（<see cref="TryGetSlot"/>）：连接层用它做「同值头字符串复用」，
/// 与 Kestrel 的 <c>ReuseHeaderValues</c>（HttpHeaders.Generated.cs）同思路。
/// </para>
/// </summary>
internal static class KnownHeaderNames
{
    // 槽位表：只覆盖固定的一小撮高频头，因此连接级的「上一请求头值」数组是定长的，不会无限增长。
    public static readonly string[] Names =
    [
        "Host",                // 0
        "User-Agent",          // 1
        "Content-Type",        // 2
        "Accept-Encoding",     // 3
        "Accept",              // 4
        "Cookie",              // 5
        "Connection",          // 6
        "Content-Length",      // 7
        "Transfer-Encoding",   // 8
        "Authorization",       // 9
        "Range",               // 10
        "Origin",              // 11
        "Referer",             // 12
        "Accept-Language",     // 13
        "Cache-Control",       // 14
        "Expect",              // 15
        "Upgrade",             // 16
        "If-None-Match",       // 17
        "If-Modified-Since",   // 18
        "Date",                // 19
        "Allow",               // 20
        "Keep-Alive",          // 21
        "Sec-WebSocket-Key",   // 22
        "Sec-WebSocket-Version", // 23
        "Sec-WebSocket-Protocol", // 24
        "Content-Disposition", // 25
    ];

    /// <summary>取驻留头名；不在表内返回新字符串。</summary>
    public static string Get(ReadOnlySpan<byte> name)
    {
        int slot = TryGetSlot(name);
        return slot >= 0 ? Names[slot] : GetAsciiStringOrFallback(name);
    }

    /// <summary>按字节精确匹配规范头名，返回槽位号；不在表内返回 -1。</summary>
    public static int TryGetSlot(ReadOnlySpan<byte> name)
    {
        switch (name.Length)
        {
            case 4:
                if (name.SequenceEqual("Host"u8)) return 0;
                if (name.SequenceEqual("Date"u8)) return 19;
                break;
            case 5:
                if (name.SequenceEqual("Range"u8)) return 10;
                if (name.SequenceEqual("Allow"u8)) return 20;
                break;
            case 6:
                if (name.SequenceEqual("Accept"u8)) return 4;
                if (name.SequenceEqual("Cookie"u8)) return 5;
                if (name.SequenceEqual("Origin"u8)) return 11;
                if (name.SequenceEqual("Expect"u8)) return 15;
                break;
            case 7:
                if (name.SequenceEqual("Referer"u8)) return 12;
                if (name.SequenceEqual("Upgrade"u8)) return 16;
                break;
            case 10:
                if (name.SequenceEqual("User-Agent"u8)) return 1;
                if (name.SequenceEqual("Connection"u8)) return 6;
                if (name.SequenceEqual("Keep-Alive"u8)) return 21;
                break;
            case 12:
                if (name.SequenceEqual("Content-Type"u8)) return 2;
                if (name.SequenceEqual("Cache-Control"u8)) return 14;
                if (name.SequenceEqual("Authorization"u8)) return 9;
                break;
            case 14:
                if (name.SequenceEqual("Content-Length"u8)) return 7;
                if (name.SequenceEqual("If-None-Match"u8)) return 17;
                break;
            case 15:
                if (name.SequenceEqual("Accept-Encoding"u8)) return 3;
                break;
            case 16:
                if (name.SequenceEqual("Accept-Language"u8)) return 13;
                break;
            case 17:
                if (name.SequenceEqual("Sec-WebSocket-Key"u8)) return 22;
                if (name.SequenceEqual("If-Modified-Since"u8)) return 18;
                if (name.SequenceEqual("Transfer-Encoding"u8)) return 8;
                break;
            case 19:
                if (name.SequenceEqual("Content-Disposition"u8)) return 25;
                break;
            case 21:
                if (name.SequenceEqual("Sec-WebSocket-Version"u8)) return 23;
                break;
            case 22:
                if (name.SequenceEqual("Sec-WebSocket-Protocol"u8)) return 24;
                break;
        }

        return -1;
    }

    private static string GetAsciiStringOrFallback(ReadOnlySpan<byte> bytes)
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
