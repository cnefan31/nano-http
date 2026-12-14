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

    public NanoHttp1ParsingHandler(
        RequestParseState state,
        Http.NanoHeaderCollection headers,
        NanoHttpLimits limits,
        bool validateHost)
    {
        _state = state;
        _headers = headers;
        _limits = limits;
        _validateHost = validateHost;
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
        _state.Target = target.GetAsciiString();

        ReadOnlySpan<byte> pathBytes = target[..targetPath.Length];
        _state.Path = PathDecoder.Decode(pathBytes, targetPath.IsEncoded, _state.Target);
        _state.QueryString = targetPath.Length >= target.Length ? string.Empty : target[targetPath.Length..].GetAsciiString();
    }

    public void OnHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        _state.HeaderCount++;
        if (_state.HeaderCount > _limits.MaxRequestHeaderCount)
        {
            NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.TooManyHeaders);
        }

        string nameText = KnownHeaderNames.Get(name);
        string valueText = value.GetAsciiOrUTF8String();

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
            _state.TransferEncodingValue = valueText;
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

        // Transfer-Encoding 的最终编码必须是 chunked（RFC 7230 §3.3.3）。
        if (_state.HasTransferEncoding)
        {
            string te = _state.TransferEncodingValue ?? string.Empty;
            string last = te;
            int comma = te.LastIndexOf(',');
            if (comma >= 0) last = te[(comma + 1)..];
            last = last.Trim();
            if (!last.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                NanoBadRequestExceptionFactory.Throw(RequestRejectionReason.FinalTransferCodingNotChunked, te);
            }
            _state.TransferEncodingChunked = true;

            // TE 与 CL 同时出现：以 TE 为准（与 Kestrel 一致），CL 不再用于定长。
            // 原始 CL 值移到 X-Content-Length，避免上层误用 CL（走私防线）。
            if (_state.ContentLength >= 0)
            {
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
