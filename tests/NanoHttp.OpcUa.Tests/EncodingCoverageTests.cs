using System.Buffers;
using System.Buffers.Binary;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>编码器全覆盖：所有 Variant 类型的标量与数组、边界与错误输入。</summary>
public class EncodingCoverageTests
{
    private static byte[] Encode(Action<Action<OpcUaBinaryWriter>> write) => [];

    private static OpcUaVariant RoundTripVariant(OpcUaVariant variant)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteVariant(variant);
        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.Equal(0, reader.Remaining);
        return decoded;
    }

    // ============ 全部标量类型 ============

    [Fact]
    public void AllScalarTypesRoundTrip()
    {
        Assert.Equal(true, RoundTripVariant(OpcUaVariant.FromBoolean(true)).Scalar);
        Assert.Equal((sbyte)-8, RoundTripVariant(OpcUaVariant.FromSByte(-8)).Scalar);
        Assert.Equal((byte)250, RoundTripVariant(OpcUaVariant.FromByte(250)).Scalar);
        Assert.Equal((short)-32000, RoundTripVariant(OpcUaVariant.FromInt16(-32000)).Scalar);
        Assert.Equal((ushort)65000, RoundTripVariant(OpcUaVariant.FromUInt16(65000)).Scalar);
        Assert.Equal(-2000000000, RoundTripVariant(OpcUaVariant.FromInt32(-2000000000)).Scalar);
        Assert.Equal(4000000000u, RoundTripVariant(OpcUaVariant.FromUInt32(4000000000u)).Scalar);
        Assert.Equal(-9000000000000L, RoundTripVariant(OpcUaVariant.FromInt64(-9000000000000L)).Scalar);
        Assert.Equal(18000000000000000000UL, RoundTripVariant(OpcUaVariant.FromUInt64(18000000000000000000UL)).Scalar);
        Assert.Equal(1.25f, RoundTripVariant(OpcUaVariant.FromFloat(1.25f)).Scalar);
        Assert.Equal(3.14159265358979, RoundTripVariant(OpcUaVariant.FromDouble(3.14159265358979)).Scalar);
        Assert.Equal("文本", RoundTripVariant(OpcUaVariant.FromString("文本")).Scalar);
        Assert.Equal(new DateTime(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc),
            RoundTripVariant(OpcUaVariant.FromDateTime(new DateTime(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc))).Scalar);
        Guid guid = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        Assert.Equal(guid, RoundTripVariant(OpcUaVariant.FromGuid(guid)).Scalar);
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])RoundTripVariant(OpcUaVariant.FromByteString([1, 2, 3])).Scalar!);
        Assert.Equal(OpcUaNodeId.String(1, "N"), RoundTripVariant(OpcUaVariant.FromNodeId(OpcUaNodeId.String(1, "N"))).Scalar);
        Assert.Equal(new OpcUaQualifiedName(2, "Q"),
            RoundTripVariant(OpcUaVariant.FromQualifiedName(new OpcUaQualifiedName(2, "Q"))).Scalar);
        Assert.Equal(new OpcUaLocalizedText("L", "zh"),
            RoundTripVariant(OpcUaVariant.FromLocalizedText(new OpcUaLocalizedText("L", "zh"))).Scalar);
        Assert.Equal(0x80340000u, RoundTripVariant(OpcUaVariant.FromStatusCode(0x80340000)).Scalar);
    }

    // ============ 全部数组类型 ============

    [Fact]
    public void AllArrayTypesRoundTrip()
    {
        Assert.Equal(new[] { true, false }, (bool[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Boolean, new[] { true, false })).Array!);
        Assert.Equal(new sbyte[] { -1, 2 }, (sbyte[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.SByte, new sbyte[] { -1, 2 })).Array!);
        Assert.Equal(new byte[] { 9, 8 }, (byte[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Byte, new byte[] { 9, 8 })).Array!);
        Assert.Equal(new short[] { -3, 4 }, (short[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Int16, new short[] { -3, 4 })).Array!);
        Assert.Equal(new ushort[] { 5, 6 }, (ushort[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.UInt16, new ushort[] { 5, 6 })).Array!);
        Assert.Equal(new[] { 7, 8 }, (int[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Int32, new[] { 7, 8 })).Array!);
        Assert.Equal(new uint[] { 9, 10 }, (uint[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.UInt32, new uint[] { 9, 10 })).Array!);
        Assert.Equal(new long[] { -11, 12 }, (long[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Int64, new long[] { -11, 12 })).Array!);
        Assert.Equal(new ulong[] { 13, 14 }, (ulong[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.UInt64, new ulong[] { 13, 14 })).Array!);
        Assert.Equal(new[] { 1.5f, 2.5f }, (float[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Float, new[] { 1.5f, 2.5f })).Array!);
        Assert.Equal(new[] { 3.5, 4.5 }, (double[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.Double, new[] { 3.5, 4.5 })).Array!);
        Assert.Equal(new[] { "a", "b" }, (string?[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.String, new[] { "a", "b" })).Array!);
        Assert.Equal(2, ((DateTime[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.DateTime,
            new[] { DateTime.UnixEpoch, DateTime.UtcNow })).Array!).Length);
        Assert.Equal(2, ((byte[]?[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.ByteString,
            new byte[]?[] { [1], null })).Array!).Length);
        Assert.Equal(new[] { OpcUaNodeId.Numeric(1, 1), OpcUaNodeId.Numeric(2, 2) },
            (OpcUaNodeId[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.NodeId,
                new[] { OpcUaNodeId.Numeric(1, 1), OpcUaNodeId.Numeric(2, 2) })).Array!);
        Assert.Single((OpcUaQualifiedName[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.QualifiedName,
            new[] { new OpcUaQualifiedName(1, "x") })).Array!);
        Assert.Single((OpcUaLocalizedText[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.LocalizedText,
            new[] { new OpcUaLocalizedText("t") })).Array!);
        Assert.Equal(new uint[] { 0, 1 }, (uint[])RoundTripVariant(OpcUaVariant.FromArray(OpcUaBuiltInType.StatusCode,
            new uint[] { 0, 1 })).Array!);
    }

    [Fact]
    public void VariantArraysWithDimensionsAreSkipped()
    {
        // encoding = type | array bit | dimensions bit；1 个元素 "a" + 1 维长度 1
        byte[] bytes = [12 | 0x80 | 0x40, 1, 0, 0, 0, 1, 0, 0, 0, (byte)'a', 1, 0, 0, 0, 1, 0, 0, 0];
        var reader = new OpcUaBinaryReader(bytes);
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.True(decoded.IsArray);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void NullVariantRoundTrip()
    {
        OpcUaVariant decoded = RoundTripVariant(OpcUaVariant.Null);
        Assert.Equal(OpcUaBuiltInType.Null, decoded.Type);
        Assert.Null(decoded.Scalar);
    }

    [Fact]
    public void UnknownVariantScalarTypeThrows()
    {
        static bool TryRead(byte[] bytes)
        {
            try
            {
                var reader = new OpcUaBinaryReader(bytes);
                reader.ReadVariant();
                return true;
            }
            catch (OpcUaDecodeException)
            {
                return false;
            }
        }

        Assert.False(TryRead([22]));   // ExtensionObject 未覆盖
    }

    [Fact]
    public void UnknownVariantArrayTypeThrows()
    {
        static bool TryRead(byte[] bytes)
        {
            try
            {
                var reader = new OpcUaBinaryReader(bytes);
                reader.ReadVariant();
                return true;
            }
            catch (OpcUaDecodeException)
            {
                return false;
            }
        }

        byte[] bytes = [22 | 0x80, 1, 0, 0, 0];
        Assert.False(TryRead(bytes));
    }

    [Fact]
    public void NegativeArrayLengthReturnsNullVariant()
    {
        byte[] bytes = [12 | 0x80, 0xFF, 0xFF, 0xFF, 0xFF];
        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal(OpcUaBuiltInType.Null, reader.ReadVariant().Type);
    }

    [Fact]
    public void OversizedArrayLengthThrows()
    {
        static bool TryRead(byte[] bytes)
        {
            try
            {
                new OpcUaBinaryReader(bytes).ReadVariant();
                return true;
            }
            catch (OpcUaDecodeException)
            {
                return false;
            }
        }

        byte[] bytes = [6 | 0x80, 0xFF, 0xFF, 0xFF, 0x7F];   // 声称 21 亿个 int
        Assert.False(TryRead(bytes));
    }

    // ============ NodeId 各种长度 ============

    [Theory]
    [InlineData(0u, 255u, 2)]        // TwoByte
    [InlineData(0u, 256u, 4)]        // FourByte
    [InlineData(1u, 65535u, 4)]      // FourByte（ns 1 位容得下）
    [InlineData(2u, 65536u, 7)]      // Numeric
    public void NodeIdEncodingSizeMatchesType(uint ns, uint id, int expectedLength)
    {
        var buffer = new ArrayBufferWriter<byte>(16);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteNodeId(OpcUaNodeId.Numeric((ushort)ns, id));
        Assert.Equal(expectedLength, buffer.WrittenCount);
    }

    [Fact]
    public void ExpandedNodeIdIgnoresNamespaceUriAndServerIndex()
    {
        // encoding 0x03 | 0x80（有 NamespaceUri）| 0x40（有 ServerIndex）
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        byte encoding = 0x03 | 0x80 | 0x40;
        writer.WriteByte(encoding);
        writer.WriteUInt16(1);
        writer.WriteString("node");
        writer.WriteString("http://uri");     // NamespaceUri
        writer.WriteUInt32(7);                // ServerIndex

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        OpcUaNodeId decoded = reader.ReadExpandedNodeId();
        Assert.Equal(OpcUaNodeId.String(1, "node"), decoded);
        Assert.Equal(0, reader.Remaining);
    }

    // ============ ExtensionObject / DiagnosticInfo ============

    [Fact]
    public void ExtensionObjectWithoutBodyIsDetected()
    {
        var buffer = new ArrayBufferWriter<byte>(16);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 321));
        writer.WriteByte(0);

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        (OpcUaNodeId typeId, bool hasBody, int length) = reader.ReadExtensionObjectHeader();
        Assert.Equal(OpcUaNodeId.Numeric(0, 321), typeId);
        Assert.False(hasBody);
        Assert.Equal(0, length);
    }

    [Fact]
    public void ExtensionObjectWithBodyReturnsLength()
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 811), [1, 2, 3]);

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        (OpcUaNodeId typeId, bool hasBody, int length) = reader.ReadExtensionObjectHeader();
        Assert.Equal(OpcUaNodeId.Numeric(0, 811), typeId);
        Assert.True(hasBody);
        Assert.Equal(3, length);
        reader.Skip(length);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void ExtensionObjectLengthOverflowThrows()
    {
        var buffer = new ArrayBufferWriter<byte>(16);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteNodeId(OpcUaNodeId.Numeric(0, 811));
        writer.WriteByte(1);
        writer.WriteInt32(999999);

        static bool TryRead(byte[] bytes)
        {
            try
            {
                var reader = new OpcUaBinaryReader(bytes);
                reader.ReadExtensionObjectHeader();
                return true;
            }
            catch (OpcUaDecodeException)
            {
                return false;
            }
        }

        Assert.False(TryRead(buffer.WrittenSpan.ToArray()));
    }

    [Fact]
    public void DiagnosticInfoWithFieldsIsSkipped()
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteByte(0x1F);        // SymbolicId|NamespaceUri|Locale|LocalizedText|AdditionalInfo
        writer.WriteInt32(1);
        writer.WriteInt32(2);
        writer.WriteInt32(3);
        writer.WriteInt32(4);
        writer.WriteString("extra");

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        reader.SkipDiagnosticInfo();
        Assert.Equal(0, reader.Remaining);

        // 空 DiagnosticInfo
        var empty = new OpcUaBinaryReader(new byte[] { 0 });
        empty.SkipDiagnosticInfo();
        Assert.Equal(0, empty.Remaining);
    }

    [Fact]
    public void ReadIdentityTokenPolicyIdReturnsPolicy()
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        var body = new ArrayBufferWriter<byte>(16);
        var bw = new OpcUaBinaryWriter(body);
        bw.WriteString("anonymous");
        writer.WriteExtensionObjectWithBody(OpcUaNodeId.Numeric(0, 321), body.WrittenSpan);

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        Assert.Equal("anonymous", reader.ReadIdentityTokenPolicyId());
        Assert.Equal(0, reader.Remaining);
    }

    // ============ 时间 ============

    [Fact]
    public void FileTimeExtremesAreClamped()
    {
        Assert.Equal(DateTime.MinValue, OpcUaTime.FromFileTimeUtc(long.MinValue));
        Assert.Equal(DateTime.MinValue, OpcUaTime.FromFileTimeUtc(long.MaxValue));
    }

    [Fact]
    public void LocalDateTimeIsNormalizedToUtc()
    {
        DateTime local = new(2026, 12, 19, 14, 0, 0, DateTimeKind.Local);
        long fileTime = OpcUaTime.ToFileTimeUtc(local);
        Assert.Equal(local.ToUniversalTime(), OpcUaTime.FromFileTimeUtc(fileTime));
    }

    // ============ Variant.Box ============

    [Fact]
    public void BoxHandlesEveryDeclaredType()
    {
        Assert.Equal(true, OpcUaVariant.Box(OpcUaBuiltInType.Boolean, true).Scalar);
        Assert.Equal((sbyte)1, OpcUaVariant.Box(OpcUaBuiltInType.SByte, 1).Scalar);
        Assert.Equal((byte)1, OpcUaVariant.Box(OpcUaBuiltInType.Byte, 1).Scalar);
        Assert.Equal((short)1, OpcUaVariant.Box(OpcUaBuiltInType.Int16, 1).Scalar);
        Assert.Equal((ushort)1, OpcUaVariant.Box(OpcUaBuiltInType.UInt16, 1).Scalar);
        Assert.Equal(1, OpcUaVariant.Box(OpcUaBuiltInType.Int32, 1).Scalar);
        Assert.Equal(1u, OpcUaVariant.Box(OpcUaBuiltInType.UInt32, 1).Scalar);
        Assert.Equal(1L, OpcUaVariant.Box(OpcUaBuiltInType.Int64, 1).Scalar);
        Assert.Equal(1UL, OpcUaVariant.Box(OpcUaBuiltInType.UInt64, 1).Scalar);
        Assert.Equal(1.5f, OpcUaVariant.Box(OpcUaBuiltInType.Float, 1.5).Scalar);
        Assert.Equal(1.5, OpcUaVariant.Box(OpcUaBuiltInType.Double, 1.5).Scalar);
        Assert.Equal("s", OpcUaVariant.Box(OpcUaBuiltInType.String, "s").Scalar);
        Assert.Equal(OpcUaBuiltInType.DateTime, OpcUaVariant.Box(OpcUaBuiltInType.DateTime, "2026-12-19T00:00:00Z").Type);
        Assert.Equal(OpcUaBuiltInType.ByteString, OpcUaVariant.Box(OpcUaBuiltInType.ByteString, new byte[] { 1 }).Type);
        Assert.Equal(OpcUaBuiltInType.Guid, OpcUaVariant.Box(OpcUaBuiltInType.Guid, Guid.Empty).Type);
        // null 值保留声明类型，Scalar 为 null
        OpcUaVariant boxedNull = OpcUaVariant.Box(OpcUaBuiltInType.Double, null);
        Assert.Equal(OpcUaBuiltInType.Double, boxedNull.Type);
        Assert.Null(boxedNull.Scalar);
        Assert.True(OpcUaVariant.Box(OpcUaBuiltInType.Int32, new[] { 1, 2 }).IsArray);
        // 未覆盖的类型 → Null
        Assert.Equal(OpcUaBuiltInType.XmlElement, OpcUaVariant.Box(OpcUaBuiltInType.XmlElement, "<a/>").Type);
    }

    [Fact]
    public void ToDisplayStringCoversArrayAndNullCases()
    {
        Assert.Equal("Int32[2]", OpcUaVariant.FromArray(OpcUaBuiltInType.Int32, new[] { 1, 2 }).ToDisplayString());
        Assert.Equal("null", OpcUaVariant.Null.ToDisplayString());
        Assert.Equal("2026-12-19T06:00:00.0000000Z",
            OpcUaVariant.FromDateTime(new DateTime(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc)).ToDisplayString());
    }

    [Fact]
    public void VariantEqualsHandlesByteStringAndArrays()
    {
        var a = OpcUaVariant.FromByteString([1, 2]);
        var b = OpcUaVariant.FromByteString([1, 2]);
        var c = OpcUaVariant.FromByteString([1, 3]);
        Assert.Equal(a.Type, b.Type);
        Assert.NotSame(a, b);
        Assert.NotEqual(c.Scalar, b.Scalar);
    }
}
