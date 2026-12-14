// Adapted from dotnet/aspnetcore v10.0.0 (src/Shared/ServerInfrastructure/SequenceExtensions.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: only the ToSpan helper used on request-rejection paths.

using System.Buffers;

namespace NanoHttp.Parsing;

internal static class SequenceExtensions
{
    /// <summary>
    /// 把 <see cref="ReadOnlySequence{T}"/> 展开成连续的 span。
    /// 仅用于错误路径（构造拒绝消息），不热。单段时零拷贝，多段时复制到新数组。
    /// </summary>
    public static ReadOnlySpan<byte> ToSpan(this ReadOnlySequence<byte> buffer)
    {
        if (buffer.IsSingleSegment)
        {
            return buffer.FirstSpan;
        }

        return buffer.ToArray();
    }
}
