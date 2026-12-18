using System.Buffers;
using System.Text;
using NanoHttp.OpcUa;
using NanoHttp.OpcUa.Encoding;
using Xunit;

namespace NanoHttp.OpcUa.Tests;

/// <summary>二进制编码往返测试（NodeId / Variant / DataValue / 时间）。</summary>
public class EncodingTests
{
    private static byte[] WriteNodeId(OpcUaNodeId nodeId)
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteNodeId(nodeId);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteVariant(OpcUaVariant variant)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteVariant(variant);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] WriteDataValue(OpcUaDataValue value)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteDataValue(value);
        return buffer.WrittenSpan.ToArray();
    }

    [Fact]
    public void NodeIdTwoByteRoundTrip()
    {
        OpcUaNodeId original = OpcUaNodeId.Numeric(0, 84);
        byte[] bytes = WriteNodeId(original);
        Assert.Equal(new byte[] { 0x00, 84 }, bytes);

        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal(original, reader.ReadNodeId());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void NodeIdFourByteRoundTrip()
    {
        OpcUaNodeId original = OpcUaNodeId.Numeric(1, 1000);
        byte[] bytes = WriteNodeId(original);
        Assert.Equal(0x01, bytes[0]);

        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal(original, reader.ReadNodeId());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void NodeIdNumericRoundTrip()
    {
        OpcUaNodeId original = OpcUaNodeId.Numeric(2, 70000);
        byte[] bytes = WriteNodeId(original);
        Assert.Equal(0x02, bytes[0]);

        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal(original, reader.ReadNodeId());
    }

    [Fact]
    public void NodeIdStringRoundTrip()
    {
        OpcUaNodeId original = OpcUaNodeId.String(1, "Temperature");
        byte[] bytes = WriteNodeId(original);
        Assert.Equal(0x03, bytes[0]);

        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal(original, reader.ReadNodeId());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void StringWithUtf8AndLengthPrefix()
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteString("温度℃");
        byte[] bytes = buffer.WrittenSpan.ToArray();

        // 长度 = UTF-8 字节数（3 + 3 + 3 = 9），不是字符数
        Assert.Equal(9, bytes[0..4].Length == 4 ? BitConverter.ToInt32(bytes, 0) : 0);

        var reader = new OpcUaBinaryReader(bytes);
        Assert.Equal("温度℃", reader.ReadString());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void StringNullRoundTrip()
    {
        var buffer = new ArrayBufferWriter<byte>(8);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteString(null);

        var reader = new OpcUaBinaryReader(buffer.WrittenSpan);
        Assert.Null(reader.ReadString());
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(OpcUaBuiltInType.Boolean)]
    [InlineData(OpcUaBuiltInType.SByte)]
    [InlineData(OpcUaBuiltInType.Byte)]
    [InlineData(OpcUaBuiltInType.Int16)]
    [InlineData(OpcUaBuiltInType.UInt16)]
    [InlineData(OpcUaBuiltInType.Int32)]
    [InlineData(OpcUaBuiltInType.UInt32)]
    [InlineData(OpcUaBuiltInType.Int64)]
    [InlineData(OpcUaBuiltInType.UInt64)]
    [InlineData(OpcUaBuiltInType.Float)]
    [InlineData(OpcUaBuiltInType.Double)]
    [InlineData(OpcUaBuiltInType.String)]
    public void VariantScalarRoundTrip(OpcUaBuiltInType type)
    {
        object value = type switch
        {
            OpcUaBuiltInType.Boolean => true,
            OpcUaBuiltInType.SByte => (sbyte)-5,
            OpcUaBuiltInType.Byte => (byte)200,
            OpcUaBuiltInType.Int16 => (short)-1000,
            OpcUaBuiltInType.UInt16 => (ushort)60000,
            OpcUaBuiltInType.Int32 => -100000,
            OpcUaBuiltInType.UInt32 => 4000000000u,
            OpcUaBuiltInType.Int64 => -9000000000L,
            OpcUaBuiltInType.UInt64 => 18000000000000000000UL,
            OpcUaBuiltInType.Float => 1.5f,
            OpcUaBuiltInType.Double => 3.14159,
            _ => "hello 世界",
        };

        string tag = type.ToString();
        OpcUaVariant original = OpcUaVariant.Box(type, value);
        byte[] bytes = WriteVariant(original);

        var reader = new OpcUaBinaryReader(bytes);
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.Equal(type, decoded.Type);
        Assert.False(decoded.IsArray);
        Assert.Equal(value, decoded.Scalar);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void VariantArraysRoundTrip()
    {
        OpcUaVariant doubles = OpcUaVariant.FromArray(OpcUaBuiltInType.Double, new[] { 1.5, 2.5, 3.5 });
        var reader = new OpcUaBinaryReader(WriteVariant(doubles));
        OpcUaVariant d = reader.ReadVariant();
        Assert.True(d.IsArray);
        Assert.Equal(new[] { 1.5, 2.5, 3.5 }, (double[])d.Array!);

        OpcUaVariant strings = OpcUaVariant.FromArray(OpcUaBuiltInType.String, new[] { "a", "b", "c" });
        reader = new OpcUaBinaryReader(WriteVariant(strings));
        OpcUaVariant s = reader.ReadVariant();
        Assert.True(s.IsArray);
        Assert.Equal(new[] { "a", "b", "c" }, (string?[])s.Array!);

        OpcUaVariant ints = OpcUaVariant.FromArray(OpcUaBuiltInType.Int32, new[] { 1, 2, 3 });
        reader = new OpcUaBinaryReader(WriteVariant(ints));
        OpcUaVariant i = reader.ReadVariant();
        Assert.Equal(new[] { 1, 2, 3 }, (int[])i.Array!);
    }

    [Fact]
    public void VariantEmptyArrayRoundTrip()
    {
        OpcUaVariant empty = OpcUaVariant.FromArray(OpcUaBuiltInType.String, Array.Empty<string>());
        var reader = new OpcUaBinaryReader(WriteVariant(empty));
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.True(decoded.IsArray);
        Assert.Empty((string?[])decoded.Array!);
    }

    [Fact]
    public void VariantDateTimeRoundTrip()
    {
        DateTime original = new(2026, 12, 19, 2, 30, 0, DateTimeKind.Utc);
        var reader = new OpcUaBinaryReader(WriteVariant(OpcUaVariant.FromDateTime(original)));
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.Equal(OpcUaBuiltInType.DateTime, decoded.Type);
        Assert.Equal(original, decoded.Scalar);
    }

    [Fact]
    public void VariantByteStringRoundTrip()
    {
        byte[] original = [1, 2, 3, 0xFF, 0x00];
        var reader = new OpcUaBinaryReader(WriteVariant(OpcUaVariant.FromByteString(original)));
        OpcUaVariant decoded = reader.ReadVariant();
        Assert.Equal(OpcUaBuiltInType.ByteString, decoded.Type);
        Assert.Equal(original, (byte[])decoded.Scalar!);
    }

    [Fact]
    public void DataValueWithTimestampRoundTrip()
    {
        DateTime timestamp = new(2026, 12, 19, 2, 30, 5, DateTimeKind.Utc);
        OpcUaDataValue original = OpcUaDataValue.Of(OpcUaVariant.FromDouble(42.5), timestamp);
        byte[] bytes = WriteDataValue(original);

        var reader = new OpcUaBinaryReader(bytes);
        OpcUaDataValue decoded = reader.ReadDataValue();
        Assert.Equal(OpcUaBuiltInType.Double, decoded.Value!.Type);
        Assert.Equal(42.5, (double)decoded.Value.Scalar!);
        Assert.Equal(timestamp, decoded.SourceTimestamp);
        Assert.Equal(OpcUaStatusCodes.Good, decoded.StatusCode);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void DataValueBadOnlyStatusCode()
    {
        OpcUaDataValue original = OpcUaDataValue.Bad(OpcUaStatusCodes.BadNodeIdUnknown);
        var reader = new OpcUaBinaryReader(WriteDataValue(original));
        OpcUaDataValue decoded = reader.ReadDataValue();
        Assert.Null(decoded.Value);
        Assert.Equal(OpcUaStatusCodes.BadNodeIdUnknown, decoded.StatusCode);
    }

    [Fact]
    public void LocalizedTextMaskBits()
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteLocalizedText(new OpcUaLocalizedText("Hello"));

        byte[] bytes = buffer.WrittenSpan.ToArray();
        Assert.Equal(0x02, bytes[0]);   // bit1 = Text

        var reader = new OpcUaBinaryReader(bytes);
        OpcUaLocalizedText decoded = reader.ReadLocalizedText();
        Assert.Equal("Hello", decoded.Text);
        Assert.Null(decoded.Locale);
    }

    [Fact]
    public void LocalizedTextWithLocale()
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var writer = new OpcUaBinaryWriter(buffer);
        writer.WriteLocalizedText(new OpcUaLocalizedText("Hello", "en"));
        byte[] bytes = buffer.WrittenSpan.ToArray();
        Assert.Equal(0x03, bytes[0]);   // bit0=Locale + bit1=Text

        var reader = new OpcUaBinaryReader(bytes);
        OpcUaLocalizedText decoded = reader.ReadLocalizedText();
        Assert.Equal("Hello", decoded.Text);
        Assert.Equal("en", decoded.Locale);
    }

    [Fact]
    public void DateTimeRoundTripThroughFileTime()
    {
        DateTime original = new(2026, 12, 19, 2, 30, 0, DateTimeKind.Utc);
        long fileTime = OpcUaTime.ToFileTimeUtc(original);
        Assert.Equal(original, OpcUaTime.FromFileTimeUtc(fileTime));
    }

    [Fact]
    public void TruncatedInputThrowsDecodeException()
    {
        // ref struct 不能进 lambda，用本地函数返回是否抛了异常。
        static bool TryReadNodeId(byte[] bytes, out Exception? error)
        {
            error = null;
            try
            {
                var reader = new OpcUaBinaryReader(bytes);
                reader.ReadNodeId();
                return false;
            }
            catch (Exception ex)
            {
                error = ex;
                return true;
            }
        }

        bool threw = TryReadNodeId([0x01, 0x01], out Exception? error);   // FourByte NodeId 但只有 2 字节
        Assert.True(threw);
        Assert.IsType<OpcUaDecodeException>(error);
    }

    [Fact]
    public void StringLengthOverflowThrows()
    {
        static bool TryReadString(byte[] bytes, out Exception? error)
        {
            error = null;
            try
            {
                var reader = new OpcUaBinaryReader(bytes);
                reader.ReadString();
                return false;
            }
            catch (Exception ex)
            {
                error = ex;
                return true;
            }
        }

        bool threw = TryReadString(BitConverter.GetBytes(int.MaxValue), out Exception? error);
        Assert.True(threw);
        Assert.IsType<OpcUaDecodeException>(error);
    }

    [Fact]
    public void NodeIdEqualityAndHash()
    {
        OpcUaNodeId a = OpcUaNodeId.Numeric(1, 1000);
        OpcUaNodeId b = OpcUaNodeId.Numeric(1, 1000);
        OpcUaNodeId c = OpcUaNodeId.Numeric(1, 1001);
        OpcUaNodeId d = OpcUaNodeId.String(1, "1000");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.NotEqual(a, d);
        Assert.True(a != c);
    }

    [Fact]
    public void NodeIdToStringFormat()
    {
        Assert.Equal("ns=1;i=1000", OpcUaNodeId.Numeric(1, 1000).ToString());
        Assert.Equal("ns=1;s=Temperature", OpcUaNodeId.String(1, "Temperature").ToString());
    }

    [Fact]
    public void VariantBoxHandlesArrays()
    {
        OpcUaVariant v = OpcUaVariant.Box(OpcUaBuiltInType.String, new[] { "x", "y" });
        Assert.True(v.IsArray);
        Assert.Equal(2, v.Array!.Length);

        OpcUaVariant bs = OpcUaVariant.Box(OpcUaBuiltInType.ByteString, new byte[] { 1, 2 });
        Assert.False(bs.IsArray);
        Assert.IsType<byte[]>(bs.Scalar);
    }

    [Fact]
    public void VariantToDisplayString()
    {
        Assert.Equal("42", OpcUaVariant.FromInt32(42).ToDisplayString());
        Assert.Equal("Double[3]", OpcUaVariant.FromArray(OpcUaBuiltInType.Double, new[] { 1.0, 2.0, 3.0 }).ToDisplayString());
        Assert.Equal("null", OpcUaVariant.Null.ToDisplayString());
    }
}
