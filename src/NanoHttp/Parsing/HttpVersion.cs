// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/HttpVersion.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: namespace only.

namespace NanoHttp.Parsing;

/// <summary>HTTP 版本枚举。</summary>
public enum HttpVersion : sbyte
{
    Unknown = -1,
    Http10 = 0,
    Http11 = 1,
    Http2 = 2,
    Http3 = 3,
}
