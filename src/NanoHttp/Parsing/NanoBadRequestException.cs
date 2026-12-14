// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/BadHttpRequestException.cs,
// KestrelBadHttpRequestException.cs). Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: single self-contained exception type, no ASP.NET Core dependencies.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace NanoHttp.Parsing;

/// <summary>
/// 请求格式非法。由解析层抛出，携带将写回客户端的 HTTP 状态码与拒绝原因。
/// </summary>
public sealed class NanoBadRequestException : Exception
{
    /// <summary>应回给客户端的状态码（400 / 408 / 413 / 414 / 431 / 505 等）。</summary>
    public int StatusCode { get; }

    /// <summary>拒绝原因。</summary>
    public RequestRejectionReason Reason { get; }

    public NanoBadRequestException(string message, int statusCode, RequestRejectionReason reason)
        : base(message)
    {
        StatusCode = statusCode;
        Reason = reason;
    }
}

/// <summary>把 <see cref="RequestRejectionReason"/> 映射为 <see cref="NanoBadRequestException"/>。</summary>
internal static class NanoBadRequestExceptionFactory
{
    private const int Status400 = 400;
    private const int Status405 = 405;
    private const int Status408 = 408;
    private const int Status413 = 413;
    private const int Status414 = 414;
    private const int Status431 = 431;
    private const int Status505 = 505;

    [StackTraceHidden]
    public static void Throw(RequestRejectionReason reason)
        => throw GetException(reason);

    [StackTraceHidden]
    public static void Throw(RequestRejectionReason reason, string detail)
        => throw GetException(reason, detail);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static NanoBadRequestException GetException(RequestRejectionReason reason)
    {
        (string message, int status) = reason switch
        {
            RequestRejectionReason.InvalidRequestHeadersNoCRLF => ("Invalid request headers: missing final CRLF in header lines.", Status400),
            RequestRejectionReason.InvalidRequestLine => ("Invalid request line.", Status400),
            RequestRejectionReason.MalformedRequestInvalidHeaders => ("Malformed request: invalid headers.", Status400),
            RequestRejectionReason.MultipleContentLengths => ("Multiple Content-Length headers were sent.", Status400),
            RequestRejectionReason.UnexpectedEndOfRequestContent => ("Unexpected end of request content.", Status400),
            RequestRejectionReason.BadChunkSuffix => ("Bad chunk suffix.", Status400),
            RequestRejectionReason.BadChunkSizeData => ("Bad chunk size data.", Status400),
            RequestRejectionReason.BadChunkExtension => ("Bad chunk extension.", Status400),
            RequestRejectionReason.ChunkedRequestIncomplete => ("Chunked request incomplete.", Status400),
            RequestRejectionReason.InvalidCharactersInHeaderName => ("Invalid characters in header name.", Status400),
            RequestRejectionReason.RequestLineTooLong => ("Request line too long.", Status414),
            RequestRejectionReason.HeadersExceedMaxTotalSize => ("Request headers too long.", Status431),
            RequestRejectionReason.TooManyHeaders => ("Request headers too many.", Status431),
            RequestRejectionReason.RequestBodyTooLarge => ("Request body too large.", Status413),
            RequestRejectionReason.RequestHeadersTimeout => ("Request headers timeout.", Status408),
            RequestRejectionReason.RequestBodyTimeout => ("Request body timeout.", Status408),
            RequestRejectionReason.OptionsMethodRequired => ("Method not allowed.", Status405),
            RequestRejectionReason.ConnectMethodRequired => ("Method not allowed.", Status405),
            RequestRejectionReason.MissingHostHeader => ("Missing Host header.", Status400),
            RequestRejectionReason.MultipleHostHeaders => ("Multiple Host headers.", Status400),
            RequestRejectionReason.InvalidHostHeader => ("Invalid Host header.", Status400),
            _ => ("Bad request.", Status400),
        };
        return new NanoBadRequestException(message, status, reason);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static NanoBadRequestException GetException(RequestRejectionReason reason, string detail)
    {
        (string message, int status) = reason switch
        {
            RequestRejectionReason.TlsOverHttpError => ("TLS handshake was received over plain HTTP.", Status400),
            RequestRejectionReason.InvalidRequestLine => ($"Invalid request line: '{detail}'", Status400),
            RequestRejectionReason.InvalidRequestTarget => ($"Invalid request target: '{detail}'", Status400),
            RequestRejectionReason.InvalidRequestHeader => ($"Invalid request header: '{detail}'", Status400),
            RequestRejectionReason.InvalidContentLength => ($"Invalid Content-Length: '{detail}'", Status400),
            RequestRejectionReason.UnrecognizedHTTPVersion => ($"Unrecognized HTTP version: '{detail}'", Status505),
            RequestRejectionReason.FinalTransferCodingNotChunked => ($"Transfer-Encoding of '{detail}' is not supported.", Status400),
            RequestRejectionReason.LengthRequiredHttp10 => ($"A Content-Length or Transfer-Encoding header is required for HTTP/1.0 {detail} requests.", Status400),
            RequestRejectionReason.InvalidHostHeader => ($"Invalid Host header: '{detail}'", Status400),
            RequestRejectionReason.RequestBodyTooLarge => ($"Request body too large. The max request body size is {detail} bytes.", Status413),
            _ => ("Bad request.", Status400),
        };
        return new NanoBadRequestException(message, status, reason);
    }
}
