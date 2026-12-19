using System.Buffers;
using System.Buffers.Binary;

namespace NanoHttp.OpcUa.Encoding;

/// <summary>
/// OPC UA 二进制编码器（Part 6 §5.2）。
/// 写入 <see cref="IBufferWriter{T}"/>，无反射、无中间分配（小端序）。
/// </summary>
public struct OpcUaBinaryWriter
{
    private readonly IBufferWriter<byte> _output;

    /// <summary>用缓冲区写入器构造。</summary>
    public OpcUaBinaryWriter(IBufferWriter<byte> output) => _output = output;

    private Span<byte> GetSpan(int size) => _output.GetSpan(size);

    private void Advance(int count) => _output.Advance(count);

    /// <summary>写一个 byte。</summary>
    public void WriteByte(byte value)
    {
        Span<byte> span = GetSpan(1);
        span[0] = value;
        Advance(1);
    }

    /// <summary>写一个 bool（0/1 单字节）。</summary>
    public void WriteBoolean(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    /// <summary>写 SByte。</summary>
    public void WriteSByte(sbyte value) => WriteByte(unchecked((byte)value));

    /// <summary>写 Int16（小端）。</summary>
    public void WriteInt16(short value)
    {
        Span<byte> span = GetSpan(2);
        BinaryPrimitives.WriteInt16LittleEndian(span, value);
        Advance(2);
    }

    /// <summary>写 UInt16（小端）。</summary>
    public void WriteUInt16(ushort value)
    {
        Span<byte> span = GetSpan(2);
        BinaryPrimitives.WriteUInt16LittleEndian(span, value);
        Advance(2);
    }

    /// <summary>写 Int32（小端）。</summary>
    public void WriteInt32(int value)
    {
        Span<byte> span = GetSpan(4);
        BinaryPrimitives.WriteInt32LittleEndian(span, value);
        Advance(4);
    }

    /// <summary>写 UInt32（小端）。</summary>
    public void WriteUInt32(uint value)
    {
        Span<byte> span = GetSpan(4);
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        Advance(4);
    }

    /// <summary>写 Int64（小端）。</summary>
    public void WriteInt64(long value)
    {
        Span<byte> span = GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(span, value);
        Advance(8);
    }

    /// <summary>写 UInt64（小端）。</summary>
    public void WriteUInt64(ulong value)
    {
        Span<byte> span = GetSpan(8);
        BinaryPrimitives.WriteUInt64LittleEndian(span, value);
        Advance(8);
    }

    /// <summary>写 Float。</summary>
    public void WriteFloat(float value) => WriteInt32(BitConverter.SingleToInt32Bits(value));

    /// <summary>写 Double。</summary>
    public void WriteDouble(double value) => WriteInt64(BitConverter.DoubleToInt64Bits(value));

    /// <summary>写 String（Int32 长度 + UTF-8；null 写 -1）。</summary>
    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteInt32(-1);
            return;
        }
        // 必须先写长度再写字节：GetSpan 可能扩容缓冲区，顺序反了长度会落在字节之后。
        int byteCount = System.Text.Encoding.UTF8.GetByteCount(value);
        WriteInt32(byteCount);
        Span<byte> span = GetSpan(byteCount);
        int written = System.Text.Encoding.UTF8.GetBytes(value, span);
        Advance(written);
    }

    /// <summary>写 ByteString（Int32 长度 + 原始字节；null 写 -1）。</summary>
    public void WriteByteString(ReadOnlySpan<byte> value)
    {
        WriteInt32(value.Length);
        Span<byte> span = GetSpan(value.Length);
        value.CopyTo(span);
        Advance(value.Length);
    }

    /// <summary>写可空 ByteString。</summary>
    public void WriteNullableByteString(byte[]? value)
    {
        if (value is null)
        {
            WriteInt32(-1);
            return;
        }
        WriteByteString(value);
    }

    /// <summary>写 UTC DateTime（Int64，自 1601-01-01 起的 100ns 数）。</summary>
    public void WriteDateTime(DateTime value)
    {
        DateTime utc = value.ToUniversalTime();
        WriteInt64(OpcUaTime.ToFileTimeUtc(utc));
    }

    /// <summary>写 Guid（Data1/2/3 小端，Data4 原样）。</summary>
    public void WriteGuid(Guid value)
    {
        Span<byte> span = GetSpan(16);
        value.TryWriteBytes(span);
        Advance(16);
    }

    /// <summary>写 NodeId。</summary>
    public void WriteNodeId(OpcUaNodeId nodeId)
    {
        if (nodeId.IsString)
        {
            WriteByte(0x03);                                  // String 类型
            WriteUInt16(nodeId.NamespaceIndex);
            WriteString(nodeId.StringId);
            return;
        }
        if (nodeId.NamespaceIndex == 0 && nodeId.NumericIdentifier <= 255)
        {
            WriteByte(0x00);                                  // TwoByte
            WriteByte((byte)nodeId.NumericIdentifier);
            return;
        }
        if (nodeId.NamespaceIndex <= 255 && nodeId.NumericIdentifier <= 65535)
        {
            WriteByte(0x01);                                  // FourByte
            WriteByte((byte)nodeId.NamespaceIndex);
            WriteUInt16((ushort)nodeId.NumericIdentifier);
            return;
        }
        WriteByte(0x02);                                      // Numeric
        WriteUInt16(nodeId.NamespaceIndex);
        WriteUInt32(nodeId.NumericIdentifier);
    }

    /// <summary>写 ExpandedNodeId（与 NodeId 相同，缺省加命名空间 URI/服务器索引位）。</summary>
    public void WriteExpandedNodeId(OpcUaNodeId nodeId)
    {
        WriteNodeId(nodeId);
        // 无 NamespaceUri / ServerIndex 时 EncodingMask 不需要附加位，直接与 NodeId 一致。
    }

    /// <summary>写 QualifiedName。</summary>
    public void WriteQualifiedName(OpcUaQualifiedName name)
    {
        WriteUInt16(name.NamespaceIndex);
        WriteString(name.Name);
    }

    /// <summary>写 LocalizedText（EncodingMask: 0x02=Locale, 0x04=Text）。</summary>
    public void WriteLocalizedText(OpcUaLocalizedText text)
    {
        // EncodingMask：bit0=Locale，bit1=Text（Part 6 §5.2.2.9），Locale 在前。
        byte mask = 0;
        if (text.Locale is not null) mask |= 0x01;
        if (text.Text is not null) mask |= 0x02;
        WriteByte(mask);
        if ((mask & 0x01) != 0) WriteString(text.Locale);
        if ((mask & 0x02) != 0) WriteString(text.Text);
    }

    /// <summary>写一个带二进制体的 ExtensionObject（NodeId + encoding=1 + 长度 + 体）。</summary>
    public void WriteExtensionObjectWithBody(OpcUaNodeId typeId, ReadOnlySpan<byte> body)
    {
        WriteNodeId(typeId);
        WriteByte(1);                       // Encoding = HasBinaryBody
        WriteInt32(body.Length);
        Span<byte> span = GetSpan(body.Length);
        body.CopyTo(span);
        Advance(body.Length);
    }

    /// <summary>写一个空 ExtensionObject（NodeId=null + encoding=0）。</summary>
    public void WriteEmptyExtensionObject()
    {
        WriteNodeId(OpcUaNodeId.Null);
        WriteByte(0);
    }

    /// <summary>写空的 DiagnosticInfo（EncodingMask=0）。</summary>
    public void WriteEmptyDiagnosticInfo() => WriteByte(0);

    /// <summary>写 StatusCode（仅 32 位状态码，无符号位）。</summary>
    public void WriteStatusCode(uint statusCode) => WriteUInt32(statusCode);

    /// <summary>写 Variant。</summary>
    public void WriteVariant(OpcUaVariant variant)
    {
        byte encoding = (byte)((byte)variant.Type & 0x3F);
        if (variant.IsArray) encoding |= 0x80;   // 数组位

        WriteByte(encoding);

        switch (variant.Type)
        {
            case OpcUaBuiltInType.Null:
                return;

            case OpcUaBuiltInType.Boolean:
                if (variant.IsArray) WriteBooleanArray((bool[])variant.Array!);
                else WriteBoolean(variant.Scalar is bool b && b);
                return;

            case OpcUaBuiltInType.SByte:
                if (variant.IsArray) WriteSByteArray((sbyte[])variant.Array!);
                else WriteSByte(Convert.ToSByte(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Byte:
                if (variant.IsArray) WriteByteArray((byte[])variant.Array!);
                else WriteByte(Convert.ToByte(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Int16:
                if (variant.IsArray) WriteInt16Array((short[])variant.Array!);
                else WriteInt16(Convert.ToInt16(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.UInt16:
                if (variant.IsArray) WriteUInt16Array((ushort[])variant.Array!);
                else WriteUInt16(Convert.ToUInt16(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Int32:
                if (variant.IsArray) WriteInt32Array((int[])variant.Array!);
                else WriteInt32(Convert.ToInt32(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.UInt32:
                if (variant.IsArray) WriteUInt32Array((uint[])variant.Array!);
                else WriteUInt32(Convert.ToUInt32(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Int64:
                if (variant.IsArray) WriteInt64Array((long[])variant.Array!);
                else WriteInt64(Convert.ToInt64(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.UInt64:
                if (variant.IsArray) WriteUInt64Array((ulong[])variant.Array!);
                else WriteUInt64(Convert.ToUInt64(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Float:
                if (variant.IsArray) WriteFloatArray((float[])variant.Array!);
                else WriteFloat(Convert.ToSingle(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.Double:
                if (variant.IsArray) WriteDoubleArray((double[])variant.Array!);
                else WriteDouble(Convert.ToDouble(variant.Scalar, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case OpcUaBuiltInType.String:
                if (variant.IsArray) WriteStringArray((string?[])variant.Array!);
                else WriteString(variant.Scalar as string);
                return;

            case OpcUaBuiltInType.DateTime:
                if (variant.IsArray)
                {
                    var values = (DateTime[])variant.Array!;
                    WriteInt32(values.Length);
                    foreach (DateTime value in values) WriteDateTime(value);
                }
                else
                {
                    WriteDateTime(variant.Scalar is DateTime dt ? dt : DateTime.MinValue);
                }
                return;

            case OpcUaBuiltInType.Guid:
                if (variant.IsArray)
                {
                    var values = (Guid[])variant.Array!;
                    WriteInt32(values.Length);
                    foreach (Guid value in values) WriteGuid(value);
                }
                else
                {
                    WriteGuid(variant.Scalar is Guid g ? g : Guid.Empty);
                }
                return;

            case OpcUaBuiltInType.ByteString:
                if (variant.IsArray)
                {
                    var values = (byte[]?[])variant.Array!;
                    WriteInt32(values.Length);
                    foreach (byte[]? value in values) WriteNullableByteString(value);
                }
                else
                {
                    WriteNullableByteString(variant.Scalar as byte[]);
                }
                return;

            case OpcUaBuiltInType.NodeId:
                if (variant.IsArray)
                {
                    var values = (OpcUaNodeId[])variant.Array!;
                    WriteInt32(values.Length);
                    foreach (OpcUaNodeId value in values) WriteNodeId(value);
                }
                else
                {
                    WriteNodeId(variant.Scalar is OpcUaNodeId id ? id : OpcUaNodeId.Null);
                }
                return;

            case OpcUaBuiltInType.QualifiedName:
                if (variant.IsArray)
                {
                    var names = (OpcUaQualifiedName[])variant.Array!;
                    WriteInt32(names.Length);
                    foreach (OpcUaQualifiedName name in names) WriteQualifiedName(name);
                }
                else
                {
                    WriteQualifiedName(variant.Scalar is OpcUaQualifiedName qn ? qn : default);
                }
                return;

            case OpcUaBuiltInType.LocalizedText:
                if (variant.IsArray)
                {
                    var texts = (OpcUaLocalizedText[])variant.Array!;
                    WriteInt32(texts.Length);
                    foreach (OpcUaLocalizedText text in texts) WriteLocalizedText(text);
                }
                else
                {
                    WriteLocalizedText(variant.Scalar is OpcUaLocalizedText lt ? lt : new OpcUaLocalizedText(string.Empty));
                }
                return;

            case OpcUaBuiltInType.StatusCode:
                if (variant.IsArray)
                {
                    var codes = (uint[])variant.Array!;
                    WriteInt32(codes.Length);
                    foreach (uint code in codes) WriteStatusCode(code);
                }
                else
                {
                    WriteStatusCode(variant.Scalar is uint sc ? sc : 0u);
                }
                return;

            default:
                // 其余类型（XmlElement / ExpandedNodeId / ExtensionObject ...）本库不覆盖，写 Null。
                return;
        }
    }

    private void WriteBooleanArray(bool[] values)
    {
        WriteInt32(values.Length);
        foreach (bool value in values) WriteBoolean(value);
    }

    private void WriteSByteArray(sbyte[] values)
    {
        WriteInt32(values.Length);
        foreach (sbyte value in values) WriteSByte(value);
    }

    private void WriteByteArray(byte[] values)
    {
        WriteInt32(values.Length);
        foreach (byte value in values) WriteByte(value);
    }

    private void WriteInt16Array(short[] values)
    {
        WriteInt32(values.Length);
        foreach (short value in values) WriteInt16(value);
    }

    private void WriteUInt16Array(ushort[] values)
    {
        WriteInt32(values.Length);
        foreach (ushort value in values) WriteUInt16(value);
    }

    private void WriteInt32Array(int[] values)
    {
        WriteInt32(values.Length);
        foreach (int value in values) WriteInt32(value);
    }

    private void WriteUInt32Array(uint[] values)
    {
        WriteInt32(values.Length);
        foreach (uint value in values) WriteUInt32(value);
    }

    private void WriteInt64Array(long[] values)
    {
        WriteInt32(values.Length);
        foreach (long value in values) WriteInt64(value);
    }

    private void WriteUInt64Array(ulong[] values)
    {
        WriteInt32(values.Length);
        foreach (ulong value in values) WriteUInt64(value);
    }

    private void WriteFloatArray(float[] values)
    {
        WriteInt32(values.Length);
        foreach (float value in values) WriteFloat(value);
    }

    private void WriteDoubleArray(double[] values)
    {
        WriteInt32(values.Length);
        foreach (double value in values) WriteDouble(value);
    }

    private void WriteStringArray(string?[] values)
    {
        WriteInt32(values.Length);
        foreach (string? value in values) WriteString(value);
    }

    /// <summary>写 DataValue。</summary>
    public void WriteDataValue(OpcUaDataValue value)
    {
        byte mask = 0;
        if (value.Value is not null) mask |= 0x01;
        if (value.StatusCode != OpcUaStatusCodes.Good) mask |= 0x02;
        if (value.SourceTimestamp is not null) mask |= 0x04;
        if (value.ServerTimestamp is not null) mask |= 0x08;

        WriteByte(mask);
        if ((mask & 0x01) != 0) WriteVariant(value.Value!);
        if ((mask & 0x02) != 0) WriteStatusCode(value.StatusCode);
        if ((mask & 0x04) != 0) WriteDateTime(value.SourceTimestamp!.Value);
        if ((mask & 0x08) != 0) WriteDateTime(value.ServerTimestamp!.Value);
    }
}

/// <summary>OPC UA / Windows FILETIME 时间换算。</summary>
public static class OpcUaTime
{
    private static readonly long EpochDeltaTicks = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>把 UTC DateTime 转成 OPC UA 的 100ns 计数（自 1601-01-01）。</summary>
    public static long ToFileTimeUtc(DateTime utc) => utc.ToUniversalTime().Ticks - EpochDeltaTicks;

    /// <summary>把 OPC UA 的 100ns 计数转回 UTC DateTime。</summary>
    public static DateTime FromFileTimeUtc(long fileTimeUtc)
    {
        long ticks = fileTimeUtc + EpochDeltaTicks;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return DateTime.MinValue;
        return new DateTime(ticks, DateTimeKind.Utc);
    }
}
