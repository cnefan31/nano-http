using System.Globalization;
using NanoHttp.Parsing;

namespace NanoHttp.Internal;

/// <summary>单个请求的解析中间状态：由 <see cref="HttpParser{TRequestHandler}"/> 的回调填充。</summary>
internal sealed class RequestParseState
{
    public HttpMethod MethodKind;
    public string Method = "GET";
    public HttpVersion Version = HttpVersion.Http11;
    public string Target = "/";
    public string Path = "/";
    public string QueryString = string.Empty;
    public string Host = string.Empty;
    public int HostCount;
    public long ContentLength = -1;
    public string? ContentLengthRaw;
    public bool HasTransferEncoding;
    public bool TransferEncodingChunked;
    public string? TransferEncodingValue;
    public int HeaderCount;
    public bool ExpectContinue;

    /// <summary>本次请求的原始 TE 与 CL 头是否同时存在（用于决定是否关闭 keep-alive，上游 PR #66671）。</summary>
    public bool HadBothContentLengthAndTransferEncoding;

    /// <summary>是否允许 origin-form / absolute-form 中出现字面量 <c>#</c>（默认 false，上游 PR #70578）。</summary>
    public bool AllowFragmentInRequestTarget { get; set; }

    // 「上一请求的 target 字符串」缓存（与 Kestrel 的 _parsedRawTarget/_parsedPath/_parsedQueryString 同思路）：
    // 同一条 keep-alive 连接上连续发同一个 target（如压测的 /api/health）时直接复用上一请求的
    // 三个字符串，省掉 3 次分配；只有字节完全相同且编码标志一致才复用。
    public string? PreviousTarget;
    public string? PreviousTargetPath;
    public string? PreviousTargetQuery;
    public bool PreviousTargetEncoded;

    public void Reset()
    {
        MethodKind = HttpMethod.Get;
        Method = "GET";
        Version = HttpVersion.Http11;
        Target = "/";
        Path = "/";
        QueryString = string.Empty;
        Host = string.Empty;
        HostCount = 0;
        ContentLength = -1;
        ContentLengthRaw = null;
        HasTransferEncoding = false;
        TransferEncodingChunked = false;
        TransferEncodingValue = null;
        HeaderCount = 0;
        ExpectContinue = false;
        HadBothContentLengthAndTransferEncoding = false;
    }
}

/// <summary>
/// 解析回调：把 <see cref="HttpParser{TRequestHandler}"/> 的输出落进 <see cref="RequestParseState"/>
/// 与请求的头集合。所有校验（头数、Content-Length、Host）都在这里做，对应 Kestrel 的
/// <c>Http1Connection.OnStartLine/OnHeader</c> 与 <c>EnsureHostHeaderExists</c>。
/// </summary>
internal struct NanoHttp1ParsingHandler : IHttpHeadersHandler, IHttpRequestLineHandler
{
    private readonly RequestParseState _state;
    private readonly Http.NanoHeaderCollection _headers;
    private readonly NanoHttpLimits _limits;
    private readonly bool _validateHost;

    // 连接级「上一请求的同名头值」缓存：与 Kestrel 的 ReuseHeaderValues 同思路。
    // 同一条 keep-alive 连接上，同一个头（如 User-Agent、Accept-Encoding）的值通常每个请求
    // 都一样；字节完全相同时直接复用上一请求的 string，省掉一次分配。
    // 只在「字节 -> ASCII 字符串」是恒等映射时才复用（非 ASCII 一律不复用）。
    private readonly string?[]? _previousValues;

    public NanoHttp1ParsingHandler(
        RequestParseState state,
        Http.NanoHeaderCollection headers,
        NanoHttpLimits limits,
        bool validateHost,
        string?[]? previousValues = null)
    {
        _state = state;
        _headers = headers;
        _limits = limits;
        _validateHost = validateHost;
        _previousValues = previousValues;
    }

    /// <summary>字节是否与字符串完全一致（仅 ASCII；非 ASCII 恒返回 false，因此不会误复用）。</summary>
    private static bool BytesEqualAsciiString(ReadOnlySpan<byte> bytes, string text)
    {
        if (bytes.Length != text.Length) return false;
        for (int i = 0; i < bytes.Length; i++)
        {
            char c = text[i];
            if (c > 0x7f || (byte)c != bytes[i]) return false;
        }
        return true;
    }

    public void OnStartLine(HttpVersionAndMethod versionAndMethod, TargetOffsetPathLength targetPath, Span<byte> startLine)
    {
        _state.MethodKind = versionAndMethod.Method;
        _state.Version = versionAndMethod.Version;

        _state.Method = versionAndMethod.Method switch
        {
            HttpMethod.Get => "GET",
            HttpMethod.Put => "PUT",
            HttpMethod.Delete => "DELETE",
            HttpMethod.Post => "POST",
            HttpMethod.Head => "HEAD",
            HttpMethod.Trace => "TRACE",
            HttpMethod.Patch => "PATCH",
            HttpMethod.Connect => "CONNECT",
            HttpMethod.Options => "OPTIONS",
            _ => startLine[..versionAndMethod.MethodEnd].GetAsciiString(),
        };

        ReadOnlySpan<byte> target = startLine[targetPath.Offset..];
        ReadOnlySpan<byte> pathBytes = target[..targetPath.Length];

        // 上游 PR #70578（v10.0.16）：字面量 '#' 不属于 origin-form / absolute-form 的
        // path-and-query 语法，代理与后端对 '#' 的切分不一致会绕路由/鉴权 → 直接 400。
        // 上游只在 origin-form / absolute-form 检查；CONNECT（authority-form）与 OPTIONS * 不查。
        // 必须放在 target 复用缓存判定之前，避免同 target 第二次请求绕过检查。
        if (!_state.AllowFragmentInRequestTarget
            && !_state.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase)
            && target.Contains((byte)'#')
            && !(target.Length == 1 && target[0] == (byte)'*'))
        {
            NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.InvalidRequestTarget, target.GetAsciiString());
        }

        // 复用判定：字节与上一次完全相同，且「是否含百分号编码」的标志也相同。
        // 只要 target 相同，三段的切分也就相同（targetPath.Length 一致），可整体复用。
        if (_state.PreviousTarget is string previous
            && previous.Length == target.Length
            && _state.PreviousTargetEncoded == targetPath.IsEncoded
            && BytesEqualAsciiString(target, previous))
        {
            _state.Target = previous;
            _state.Path = _state.PreviousTargetPath!;
            _state.QueryString = _state.PreviousTargetQuery!;
            return;
        }

        string targetText = target.GetAsciiString();
        string pathText = PathDecoder.Decode(pathBytes, targetPath.IsEncoded, targetText);
        string queryText = targetPath.Length >= target.Length
            ? string.Empty
            : target[targetPath.Length..].GetAsciiString();

        _state.Target = targetText;
        _state.Path = pathText;
        _state.QueryString = queryText;

        _state.PreviousTarget = targetText;
        _state.PreviousTargetPath = pathText;
        _state.PreviousTargetQuery = queryText;
        _state.PreviousTargetEncoded = targetPath.IsEncoded;
    }

    public void OnHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        _state.HeaderCount++;
        if (_state.HeaderCount > _limits.MaxRequestHeaderCount)
        {
            NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.TooManyHeaders);
        }

        int slot = _previousValues is null ? -1 : KnownHeaderNames.TryGetSlot(name);
        string nameText = slot >= 0 ? KnownHeaderNames.Names[slot] : KnownHeaderNames.Get(name);

        string valueText;
        if (slot >= 0 && _previousValues![slot] is string previous
            && BytesEqualAsciiString(value, previous))
        {
            // 与上一请求的同名头字节完全一致：复用那个字符串，不重新分配。
            valueText = previous;
        }
        else
        {
            valueText = value.GetAsciiOrUTF8String();
            if (slot >= 0) _previousValues![slot] = valueText;
        }

        if (nameText.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            // 只接受纯数字；出现第二个不同的 Content-Length 视为走私尝试，直接 400。
            long parsed = 0;
            if (valueText.Length == 0
                || !long.TryParse(valueText, NumberStyles.None, CultureInfo.InvariantCulture, out parsed)
                || parsed < 0)
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.InvalidContentLength, valueText);
            }
            if (_state.ContentLength >= 0 && _state.ContentLength != parsed)
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.MultipleContentLengths);
            }
            _state.ContentLength = parsed;
            _state.ContentLengthRaw = valueText;
        }
        else if (nameText.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
        {
            _state.HasTransferEncoding = true;
            // 多个 Transfer-Encoding 头按 RFC 9110 §5.3 逗号合并（对齐 Kestrel：
            // HttpRequestHeaders.HeaderTransferEncoding 由 StringValues 拼成 ", " 序列）。
            // 早期实现是「最后一个头生效」：`Transfer-Encoding: chunked` 后跟一个空值 TE 头
            // 会被判成 FinalTransferCodingNotChunked(400)，而 Kestrel 合并后仍以 chunked 收尾（200）。
            _state.TransferEncodingValue = _state.TransferEncodingValue is null
                ? valueText
                : _state.TransferEncodingValue + ", " + valueText;
        }
        else if (nameText.Equals("Host", StringComparison.OrdinalIgnoreCase))
        {
            _state.HostCount++;
            _state.Host = valueText;
        }
        else if (nameText.Equals("Expect", StringComparison.OrdinalIgnoreCase))
        {
            if (valueText.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
            {
                _state.ExpectContinue = true;
            }
        }

        _headers.Add(nameText, valueText);
    }

    public void OnHeadersComplete(bool endStream)
    {
        // HTTP/1.1 必须有且只有一个 Host（RFC 9112 §3.2）；HTTP/1.0 允许缺失。
        if (_validateHost)
        {
            if (_state.HostCount == 0)
            {
                if (_state.Version != HttpVersion.Http10)
                {
                    NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.MissingHostHeader);
                }
            }
            else if (_state.HostCount > 1)
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.MultipleHostHeaders);
            }
            else if (!HostValidator.IsValid(_state.Host))
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.InvalidHostHeader, _state.Host);
            }
        }

        // Transfer-Encoding 的最终编码必须是 chunked（RFC 9112 §6.3）。
        // 全部 TE 头已合并成一个逗号列表，取最后一个「非空」元素（对齐 Kestrel 的
        // HttpHeaders.GetFinalTransferCoding：跳过空项与空白）。
        if (_state.HasTransferEncoding)
        {
            string te = _state.TransferEncodingValue ?? string.Empty;
            string merged = te;
            ReadOnlySpan<char> span = merged.AsSpan();
            ReadOnlySpan<char> lastToken = ReadOnlySpan<char>.Empty;
            while (!span.IsEmpty)
            {
                int comma = span.IndexOf(',');
                ReadOnlySpan<char> piece = comma < 0 ? span : span[..comma];
                piece = piece.Trim();
                if (!piece.IsEmpty) lastToken = piece;
                span = comma < 0 ? ReadOnlySpan<char>.Empty : span[(comma + 1)..];
            }

            if (lastToken.IsEmpty || !lastToken.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.FinalTransferCodingNotChunked, te);
            }
            _state.TransferEncodingChunked = true;

            // TE 与 CL 同时出现：以 TE 为准（与 Kestrel 一致），CL 不再用于定长。
            // 原始 CL 值移到 X-Content-Length，避免上层误用 CL（走私防线）。
            if (_state.ContentLength >= 0)
            {
                _state.HadBothContentLengthAndTransferEncoding = true;
                _state.ContentLength = -1;
                if (_headers.Remove("Content-Length") && _state.ContentLengthRaw is not null)
                {
                    _headers.Add("X-Content-Length", _state.ContentLengthRaw);
                }
            }
        }
    }
}

/// <summary>Host 头语法校验（主机名 / IPv4 / IPv6 字面量 + 可选端口）。</summary>
internal static class HostValidator
{
    public static bool IsValid(string host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 255) return false;

        // 禁止空白与非法字符。
        foreach (char c in host)
        {
            if (c is ' ' or '\t' or '/' or '\\' or '#' or '?' or '@' or '\r' or '\n' or '\0') return false;
        }

        if (host[0] == '[')
        {
            int close = host.IndexOf(']');
            if (close < 0) return false;
            string inside = host[1..close];
            if (inside.Length == 0) return false;
            if (!System.Net.IPAddress.TryParse(inside, out System.Net.IPAddress? ip)
                || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return false;
            }
            if (close + 1 == host.Length) return true;
            return host[close + 1] == ':' && IsPort(host[(close + 2)..]);
        }

        int colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            // 裸 IPv6（无方括号）不接受；只允许 host:port。
            if (host.IndexOf(':') != colon) return false;
            if (!IsPort(host[(colon + 1)..])) return false;
            host = host[..colon];
        }

        if (host.Length == 0) return false;

        foreach (char c in host)
        {
            bool ok = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
                      or '.' or '-' or '_' or '~' or '!' or '$' or '&' or '\'' or '(' or ')' or '*'
                      or '+' or ',' or ';' or '=' or '%' or '"';
            if (!ok) return false;
        }
        return true;
    }

    private static bool IsPort(string port)
    {
        if (port.Length is 0 or > 5) return false;
        int value = 0;
        foreach (char c in port)
        {
            if (c is < '0' or > '9') return false;
            value = value * 10 + (c - '0');
        }
        return value <= 65535;
    }
}
