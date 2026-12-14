// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/HttpMethod.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: namespace only.

namespace NanoHttp.Parsing;

/// <summary>HTTP 方法枚举。未知方法为 <see cref="Custom"/>。</summary>
public enum HttpMethod : byte
{
    Get,
    Put,
    Delete,
    Post,
    Head,
    Trace,
    Patch,
    Connect,
    Options,
    Custom,
    None = byte.MaxValue,
}
