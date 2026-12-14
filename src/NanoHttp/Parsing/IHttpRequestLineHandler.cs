// Adapted from dotnet/aspnetcore v10.0.0 (src/Servers/Kestrel/Core/src/Internal/Http/IHttpRequestLineHandler.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: namespace and docs only.

using System.Runtime.CompilerServices;

namespace NanoHttp.Parsing;

/// <summary>解析器回调：接收请求行。</summary>
public interface IHttpRequestLineHandler
{
    /// <summary>收到请求行。<paramref name="startLine"/> 为可写的原始行切片，可按需原地做路径规范化。</summary>
    void OnStartLine(
        HttpVersionAndMethod versionAndMethod,
        TargetOffsetPathLength targetPath,
        Span<byte> startLine);
}

/// <summary>把 HTTP 方法与「方法名结束偏移」打包进一个 ulong，避免分配。</summary>
public struct HttpVersionAndMethod
{
    private ulong _versionAndMethod;

    public HttpVersionAndMethod(HttpMethod method, int methodEnd)
    {
        _versionAndMethod = ((ulong)(uint)methodEnd << 32) | ((ulong)method << 8);
    }

    public HttpVersion Version
    {
        get => (HttpVersion)(sbyte)(byte)_versionAndMethod;
        set => _versionAndMethod = (_versionAndMethod & ~0xFFul) | (byte)value;
    }

    public HttpMethod Method => (HttpMethod)(byte)(_versionAndMethod >> 8);

    public int MethodEnd => (int)(uint)(_versionAndMethod >> 32);
}

/// <summary>把「target 起始偏移 + 路径长度（符号位编码是否百分号编码）」打包进一个 ulong。</summary>
public readonly struct TargetOffsetPathLength
{
    private readonly ulong _targetOffsetPathLength;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TargetOffsetPathLength(int offset, int length, bool isEncoded)
    {
        if (isEncoded)
        {
            length = -length;
        }

        _targetOffsetPathLength = ((ulong)offset << 32) | (uint)length;
    }

    public int Offset
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(_targetOffsetPathLength >> 32);
    }

    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var length = (int)_targetOffsetPathLength;
            if (length < 0)
            {
                length = -length;
            }

            return length;
        }
    }

    public bool IsEncoded
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)_targetOffsetPathLength < 0;
    }
}
