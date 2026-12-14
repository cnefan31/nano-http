// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/RequestRejectionReason.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: namespace only.

namespace NanoHttp.Parsing;

/// <summary>请求被拒绝的原因。用于映射状态码与错误消息。</summary>
public enum RequestRejectionReason
{
    TlsOverHttpError,
    UnrecognizedHTTPVersion,
    InvalidRequestLine,
    InvalidRequestHeader,
    InvalidRequestHeadersNoCRLF,
    MalformedRequestInvalidHeaders,
    InvalidContentLength,
    MultipleContentLengths,
    UnexpectedEndOfRequestContent,
    BadChunkSuffix,
    BadChunkSizeData,
    BadChunkExtension,
    ChunkedRequestIncomplete,
    InvalidRequestTarget,
    InvalidCharactersInHeaderName,
    RequestLineTooLong,
    HeadersExceedMaxTotalSize,
    TooManyHeaders,
    RequestBodyTooLarge,
    RequestHeadersTimeout,
    RequestBodyTimeout,
    FinalTransferCodingNotChunked,
    LengthRequiredHttp10,
    OptionsMethodRequired,
    ConnectMethodRequired,
    MissingHostHeader,
    MultipleHostHeaders,
    InvalidHostHeader,
}
