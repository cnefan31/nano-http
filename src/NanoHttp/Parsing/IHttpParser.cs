// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/IHttpParser.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: namespace and visibility.

using System.Buffers;

namespace NanoHttp.Parsing;

/// <summary>HTTP/1.1 增量解析器。</summary>
public interface IHttpParser<TRequestHandler> where TRequestHandler : IHttpHeadersHandler, IHttpRequestLineHandler
{
    /// <summary>尝试解析请求行；数据不足返回 false（可重入）。</summary>
    bool ParseRequestLine(TRequestHandler handler, ref SequenceReader<byte> reader);

    /// <summary>尝试解析请求头；遇到空行返回 true。</summary>
    bool ParseHeaders(TRequestHandler handler, ref SequenceReader<byte> reader);
}
