// Adapted from dotnet/aspnetcore v10.0.0
// (src/Servers/Kestrel/Core/src/Internal/Infrastructure/HttpUtilities.cs + HttpUtilities.Generated.cs)
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Modified for NanoHttp: trimmed to the helpers the parser/connection layer needs;
// ASP.NET Core HttpMethods constants inlined; no dependency on ASP.NET Core assemblies.

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace NanoHttp.Parsing;

/// <summary>HTTP 字节级工具函数：方法/版本/方案识别、ASCII 转换与转义。</summary>
internal static class HttpUtilities
{
    public const string HttpUriScheme = "http://";
    public const string HttpsUriScheme = "https://";

    private const ulong Mask7Chars = 0x00ff_ffff_ffff_ffff;
    private const ulong Mask8Chars = 0xffff_ffff_ffff_ffff;
    private const ulong Mask4Chars = 0x0000_0000_ffff_ffff;
    private const ulong Mask5Chars = 0x0000_00ff_ffff_ffff;
    private const ulong Mask6Chars = 0x0000_ffff_ffff_ffff;

    private static readonly ulong _httpSchemeLong = GetAsciiStringAsLong(HttpUriScheme + "\0");
    private static readonly ulong _httpsSchemeLong = GetAsciiStringAsLong(HttpsUriScheme);

    private const uint HttpGetMethodInt = 542393671; // "GET "
    private const ulong Http10VersionLong = 3471766442030158920; // "HTTP/1.0"
    private const ulong Http11VersionLong = 3543824036068086856; // "HTTP/1.1"

    private static readonly UTF8Encoding DefaultRequestHeaderEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly ulong _httpConnectMethodLong = GetAsciiStringAsLong("CONNECT ");
    private static readonly ulong _httpDeleteMethodLong = GetAsciiStringAsLong("DELETE \0");
    private static readonly ulong _httpHeadMethodLong = GetAsciiStringAsLong("HEAD \0\0\0");
    private static readonly ulong _httpPatchMethodLong = GetAsciiStringAsLong("PATCH \0\0");
    private static readonly ulong _httpPostMethodLong = GetAsciiStringAsLong("POST \0\0\0");
    private static readonly ulong _httpPutMethodLong = GetAsciiStringAsLong("PUT \0\0\0\0");
    private static readonly ulong _httpOptionsMethodLong = GetAsciiStringAsLong("OPTIONS ");
    private static readonly ulong _httpTraceMethodLong = GetAsciiStringAsLong("TRACE \0\0");

    private static readonly Tuple<ulong, ulong, HttpMethod, int>[] _knownMethods =
        new Tuple<ulong, ulong, HttpMethod, int>[17];

    // 下标必须与 HttpMethod 枚举序一致：Get=0, Put=1, Delete=2, Post=3, Head=4,
    // Trace=5, Patch=6, Connect=7, Options=8。
    private static readonly string[] _methodNames =
    [
        "GET", "PUT", "DELETE", "POST", "HEAD", "TRACE", "PATCH", "CONNECT", "OPTIONS",
    ];

    static HttpUtilities()
    {
        SetKnownMethod(Mask4Chars, _httpPutMethodLong, HttpMethod.Put, 3);
        SetKnownMethod(Mask5Chars, _httpHeadMethodLong, HttpMethod.Head, 4);
        SetKnownMethod(Mask5Chars, _httpPostMethodLong, HttpMethod.Post, 4);
        SetKnownMethod(Mask6Chars, _httpPatchMethodLong, HttpMethod.Patch, 5);
        SetKnownMethod(Mask6Chars, _httpTraceMethodLong, HttpMethod.Trace, 5);
        SetKnownMethod(Mask7Chars, _httpDeleteMethodLong, HttpMethod.Delete, 6);
        SetKnownMethod(Mask8Chars, _httpConnectMethodLong, HttpMethod.Connect, 7);
        SetKnownMethod(Mask8Chars, _httpOptionsMethodLong, HttpMethod.Options, 7);
        FillKnownMethodsGaps();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetKnownMethod(ulong mask, ulong knownMethodUlong, HttpMethod knownMethod, int length)
    {
        _knownMethods[GetKnownMethodIndex(knownMethodUlong)] =
            new Tuple<ulong, ulong, HttpMethod, int>(mask, knownMethodUlong, knownMethod, length);
    }

    private static void FillKnownMethodsGaps()
    {
        var knownMethods = _knownMethods;
        var invalidHttpMethod = new Tuple<ulong, ulong, HttpMethod, int>(Mask8Chars, 0ul, HttpMethod.Custom, 0);
        for (int i = 0; i < knownMethods.Length; i++)
        {
            knownMethods[i] ??= invalidHttpMethod;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetKnownMethodIndex(ulong value)
    {
        const int magicNumer = 0x600000C;
        var tmp = (int)value & magicNumer;
        return ((tmp >> 2) | (tmp >> 23)) & 0xF;
    }

    private static ulong GetAsciiStringAsLong(string str)
    {
        Debug.Assert(str.Length == 8, "String must be exactly 8 (ASCII) characters long.");

        Span<byte> bytes = stackalloc byte[8];
        OperationStatus status = Ascii.FromUtf16(str, bytes, out _);
        Debug.Assert(status == OperationStatus.Done);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    /// <summary>识别已知 HTTP 方法（8 字节整数比较 + 完美哈希表），未知返回 <see cref="HttpMethod.Custom"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HttpMethod GetKnownMethod(this ReadOnlySpan<byte> span, out int methodLength)
    {
        methodLength = 0;
        if (sizeof(uint) <= span.Length)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(span) == HttpGetMethodInt)
            {
                methodLength = 3;
                return HttpMethod.Get;
            }
            else if (sizeof(ulong) <= span.Length)
            {
                var value = BinaryPrimitives.ReadUInt64LittleEndian(span);
                var index = GetKnownMethodIndex(value);
                var knownMethods = _knownMethods;
                if ((uint)index < (uint)knownMethods.Length)
                {
                    var knownMethod = knownMethods[index];
                    if (knownMethod != null && (value & knownMethod.Item1) == knownMethod.Item2)
                    {
                        methodLength = knownMethod.Item4;
                        return knownMethod.Item3;
                    }
                }
            }
        }

        return HttpMethod.Custom;
    }

    /// <summary>把字符串形式的方法名映射到枚举（未知返回 <see cref="HttpMethod.Custom"/>）。</summary>
    public static HttpMethod GetKnownMethod(string? value)
    {
        if (string.IsNullOrEmpty(value)) return HttpMethod.None;

        return value switch
        {
            "GET" => HttpMethod.Get,
            "HEAD" => HttpMethod.Head,
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "DELETE" => HttpMethod.Delete,
            "PATCH" => HttpMethod.Patch,
            "OPTIONS" => HttpMethod.Options,
            "TRACE" => HttpMethod.Trace,
            "CONNECT" => HttpMethod.Connect,
            _ => HttpMethod.Custom,
        };
    }

    /// <summary>取已知方法的标准名字符串；未知返回 null。</summary>
    public static string? MethodToString(HttpMethod method)
    {
        var index = (int)method;
        var names = _methodNames;
        return (uint)index < (uint)names.Length ? names[index] : null;
    }

    /// <summary>识别 HTTP/1.0 与 HTTP/1.1 版本字面量（8 字节比较）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HttpVersion GetKnownVersion(this ReadOnlySpan<byte> span)
    {
        if (BinaryPrimitives.TryReadUInt64LittleEndian(span, out var version))
        {
            if (version == Http11VersionLong) return HttpVersion.Http11;
            if (version == Http10VersionLong) return HttpVersion.Http10;
        }
        return HttpVersion.Unknown;
    }

    /// <summary>识别 <c>http://</c> 或 <c>https://</c> 方案前缀。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool GetKnownHttpScheme(this ReadOnlySpan<byte> span, out bool isHttps)
    {
        isHttps = false;
        if (BinaryPrimitives.TryReadUInt64LittleEndian(span, out var scheme))
        {
            if ((scheme & Mask7Chars) == _httpSchemeLong)
            {
                return true;
            }
            if (scheme == _httpsSchemeLong)
            {
                isHttps = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>ASCII 字节解码为字符串；含非 ASCII 时抛 <see cref="InvalidOperationException"/>。</summary>
    public static string GetAsciiString(this ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty) return string.Empty;

        return string.Create(span.Length, span, static (destination, source) =>
        {
            if (Ascii.ToUtf16(source, destination, out int written) != OperationStatus.Done)
            {
                throw new InvalidOperationException();
            }
            Debug.Assert(written == destination.Length);
        });
    }

    /// <summary>
    /// 头值解码：先试 ASCII，失败按 UTF-8 严格解码再失败抛异常。
    /// </summary>
    public static string GetAsciiOrUTF8String(this ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty) return string.Empty;

        string result = string.Create(span.Length, span, static (destination, source) =>
        {
            if (Ascii.ToUtf16(source, destination, out int written) != OperationStatus.Done)
            {
                destination[0] = '\0';
            }
            Debug.Assert(destination[0] == '\0' || written == destination.Length);
        });

        if (result[0] == '\0')
        {
            try
            {
                result = DefaultRequestHeaderEncoding.GetString(span);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidOperationException();
            }
        }

        return result;
    }

    /// <summary>把字节转成可安全放进异常消息/日志的转义文本。</summary>
    public static string GetAsciiStringEscaped(this ReadOnlySpan<byte> span, int maxChars)
    {
        var sb = new StringBuilder();

        for (var i = 0; i < Math.Min(span.Length, maxChars); i++)
        {
            var ch = span[i];
            sb.Append(ch < 0x20 || ch >= 0x7F ? $"\\x{ch:X2}" : ((char)ch).ToString());
        }

        if (span.Length > maxChars)
        {
            sb.Append("...");
        }

        return sb.ToString();
    }
}
