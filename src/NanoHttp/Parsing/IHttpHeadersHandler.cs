// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/IHttpHeadersHandler.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: HTTP/1 only; removed the two HPACK-specific OnStaticIndexedHeader overloads.

namespace NanoHttp.Parsing;

/// <summary>解析器回调：接收请求行与请求头。</summary>
public interface IHttpHeadersHandler
{
    /// <summary>收到一个完整的请求头。</summary>
    void OnHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value);

    /// <summary>请求头结束（遇到空行）。</summary>
    void OnHeadersComplete(bool endStream);
}
