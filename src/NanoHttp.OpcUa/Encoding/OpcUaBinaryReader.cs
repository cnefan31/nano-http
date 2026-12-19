using System.Buffers.Binary;

namespace NanoHttp.OpcUa.Encoding;

/// <summary>OPC UA 二进制数据不足以解码时抛出。</summary>
public sealed class OpcUaDecodeException : Exception
{
    /// <summary>用消息构造。</summary>
    public OpcUaDecodeException(string message) : base(message) { }
}

/// <summary>
/// OPC UA 二进制解码器（Part 6 §5.2），对输入长度做边界检查，非法输入抛 <see cref="OpcUaDecodeException"/>。
/// </summary>
public ref struct OpcUaBinaryReader
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;

    /// <summary>用字节段构造。</summary>
    public OpcUaBinaryReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    /// <summary>当前读取位置（可写，用于跳过 ExtensionObject 体）。</summary>
    public int Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > _buffer.Length)
            {
                throw new OpcUaDecodeException($"位置 {value} 越界（缓冲 {_buffer.Length}）。");
            }
            _position = value;
        }
    }

    /// <summary>剩余字节数。</summary>
    public int Remaining => _buffer.Length - _position;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || _position + count > _buffer.Length)
        {
            throw new OpcUaDecodeException($"缓冲区不足：需要 {count} 字节，剩余 {Remaining} 字节。");
        }
        ReadOnlySpan<byte> slice = _buffer.Slice(_position, count);
        _position += count;
        return slice;
    }

    /// <summary>读 Byte。</summary>
    public byte ReadByte() => Take(1)[0];

    /// <summary>读 Boolean。</summary>
    public bool ReadBoolean() => ReadByte() != 0;

    /// <summary>读 SByte。</summary>
    public sbyte ReadSByte() => unchecked((sbyte)ReadByte());

    /// <summary>读 Int16。</summary>
    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    /// <summary>读 UInt16。</summary>
    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    /// <summary>读 Int32。</summary>
    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    /// <summary>读 UInt32。</summary>
    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    /// <summary>读 Int64。</summary>
    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    /// <summary>读 UInt64。</summary>
    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    /// <summary>读 Float。</summary>
    public float ReadFloat() => BitConverter.Int32BitsToSingle(ReadInt32());

    /// <summary>读 Double。</summary>
    public double ReadDouble() => BitConverter.Int64BitsToDouble(ReadInt64());

    /// <summary>读 String（长度 -1 返回 null）。</summary>
    public string? ReadString()
    {
        int length = ReadInt32();
        if (length < 0) return null;
        if (length > Remaining)
        {
            throw new OpcUaDecodeException($"字符串长度 {length} 超出剩余字节 {Remaining}。");
        }
        ReadOnlySpan<byte> slice = Take(length);
        return length == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(slice);
    }

    /// <summary>读 ByteString（长度 -1 返回 null）。</summary>
    public byte[]? ReadByteString()
    {
        int length = ReadInt32();
        if (length < 0) return null;
        if (length > Remaining)
        {
            throw new OpcUaDecodeException($"ByteString 长度 {length} 超出剩余字节 {Remaining}。");
        }
        return Take(length).ToArray();
    }

    /// <summary>跳过 <paramref name="count"/> 字节。</summary>
    public void Skip(int count)
    {
        if (count < 0 || _position + count > _buffer.Length)
        {
            throw new OpcUaDecodeException($"跳过 {count} 字节失败：剩余 {Remaining}。");
        }
        _position += count;
    }

    /// <summary>读 UTC DateTime。</summary>
    public DateTime ReadDateTime() => OpcUaTime.FromFileTimeUtc(ReadInt64());

    /// <summary>读 Guid。</summary>
    public Guid ReadGuid() => new(Take(16));

    /// <summary>读 NodeId。</summary>
    public OpcUaNodeId ReadNodeId()
    {
        byte encoding = ReadByte();
        byte type = (byte)(encoding & 0x3F);
        OpcUaNodeId nodeId = type switch
        {
            0x00 => OpcUaNodeId.Numeric(0, ReadByte()),
            0x01 => OpcUaNodeId.Numeric(ReadByte(), ReadUInt16()),
            0x02 => OpcUaNodeId.Numeric(ReadUInt16(), ReadUInt32()),
            0x03 => OpcUaNodeId.String(ReadUInt16(), ReadString() ?? string.Empty),
            _ => throw new OpcUaDecodeException($"不支持的 NodeId 编码：0x{encoding:X2}。"),
        };
        // ExpandedNodeId 的命名空间 URI(0x80) / 服务器索引(0x40) 位：读掉并忽略。
        if ((encoding & 0x80) != 0) ReadString();
        if ((encoding & 0x40) != 0) ReadUInt32();
        return nodeId;
    }

    /// <summary>读 ExpandedNodeId（同 NodeId，但忽略命名空间 URI / 服务器索引）。</summary>
    public OpcUaNodeId ReadExpandedNodeId() => ReadNodeId();

    /// <summary>读 QualifiedName。</summary>
    public OpcUaQualifiedName ReadQualifiedName()
    {
        ushort namespaceIndex = ReadUInt16();
        string name = ReadString() ?? string.Empty;
        return new OpcUaQualifiedName(namespaceIndex, name);
    }

    /// <summary>读 LocalizedText。</summary>
    public OpcUaLocalizedText ReadLocalizedText()
    {
        // EncodingMask：bit0=Locale，bit1=Text（Part 6 §5.2.2.9），Locale 在前。
        byte mask = ReadByte();
        string? locale = (mask & 0x01) != 0 ? ReadString() : null;
        string text = (mask & 0x02) != 0 ? ReadString() ?? string.Empty : string.Empty;
        return new OpcUaLocalizedText(text, locale);
    }

    /// <summary>读空的 DiagnosticInfo（只支持 mask=0；有内容就跳过或抛）。</summary>
    public void SkipDiagnosticInfo()
    {
        byte mask = ReadByte();
        if (mask == 0) return;
        if ((mask & 0x01) != 0) ReadInt32();          // SymbolicId
        if ((mask & 0x02) != 0) ReadInt32();          // NamespaceUri
        if ((mask & 0x04) != 0) ReadInt32();          // Locale
        if ((mask & 0x08) != 0) ReadInt32();          // LocalizedText
        if ((mask & 0x10) != 0) ReadString();         // AdditionalInfo
        if ((mask & 0x20) != 0) ReadUInt32();         // InnerStatusCode
        if ((mask & 0x40) != 0) SkipDiagnosticInfo();
    }

    /// <summary>读 ExtensionObject 的 TypeId，返回是否带二进制体。</summary>
    public (OpcUaNodeId TypeId, bool HasBody, int BodyLength) ReadExtensionObjectHeader()
    {
        OpcUaNodeId typeId = ReadNodeId();
        byte encoding = ReadByte();
        if ((encoding & 0x01) != 0)
        {
            int length = ReadInt32();
            if (length < 0 || length > Remaining)
            {
                throw new OpcUaDecodeException($"ExtensionObject 体长度 {length} 非法。");
            }
            return (typeId, true, length);
        }
        return (typeId, false, 0);
    }

    /// <summary>
    /// 读 ExtensionObject 的匿名 IdentityToken（ActivateSession 用）。
    /// 不支持加密口令：只读 PolicyId。
    /// </summary>
    public string? ReadIdentityTokenPolicyId()
    {
        (OpcUaNodeId _, bool hasBody, int length) = ReadExtensionObjectHeader();
        if (!hasBody) return null;
        int end = _position + length;
        string? policyId = ReadString();
        _position = end;
        return policyId;
    }

    /// <summary>读 Variant。</summary>
    public OpcUaVariant ReadVariant()
    {
        byte encoding = ReadByte();
        OpcUaBuiltInType type = (OpcUaBuiltInType)(encoding & 0x3F);
        bool isArray = (encoding & 0x80) != 0;
        bool hasDimensions = (encoding & 0x40) != 0;

        OpcUaVariant variant;
        if (type == OpcUaBuiltInType.Null)
        {
            variant = OpcUaVariant.Null;
        }
        else if (isArray)
        {
            variant = ReadArray(type);
        }
        else
        {
            variant = ReadScalar(type);
        }

        if (hasDimensions)
        {
            int dims = ReadInt32();
            for (int i = 0; i < dims; i++) ReadInt32();
        }
        return variant;
    }

    private OpcUaVariant ReadScalar(OpcUaBuiltInType type) => type switch
    {
        OpcUaBuiltInType.Boolean => OpcUaVariant.FromBoolean(ReadBoolean()),
        OpcUaBuiltInType.SByte => OpcUaVariant.FromSByte(ReadSByte()),
        OpcUaBuiltInType.Byte => OpcUaVariant.FromByte(ReadByte()),
        OpcUaBuiltInType.Int16 => OpcUaVariant.FromInt16(ReadInt16()),
        OpcUaBuiltInType.UInt16 => OpcUaVariant.FromUInt16(ReadUInt16()),
        OpcUaBuiltInType.Int32 => OpcUaVariant.FromInt32(ReadInt32()),
        OpcUaBuiltInType.UInt32 => OpcUaVariant.FromUInt32(ReadUInt32()),
        OpcUaBuiltInType.Int64 => OpcUaVariant.FromInt64(ReadInt64()),
        OpcUaBuiltInType.UInt64 => OpcUaVariant.FromUInt64(ReadUInt64()),
        OpcUaBuiltInType.Float => OpcUaVariant.FromFloat(ReadFloat()),
        OpcUaBuiltInType.Double => OpcUaVariant.FromDouble(ReadDouble()),
        OpcUaBuiltInType.String => OpcUaVariant.FromString(ReadString()),
        OpcUaBuiltInType.DateTime => OpcUaVariant.FromDateTime(ReadDateTime()),
        OpcUaBuiltInType.Guid => OpcUaVariant.FromGuid(ReadGuid()),
        OpcUaBuiltInType.ByteString => OpcUaVariant.FromByteString(ReadByteString()),
        OpcUaBuiltInType.NodeId => OpcUaVariant.FromNodeId(ReadNodeId()),
        OpcUaBuiltInType.QualifiedName => OpcUaVariant.FromQualifiedName(ReadQualifiedName()),
        OpcUaBuiltInType.LocalizedText => OpcUaVariant.FromLocalizedText(ReadLocalizedText()),
        OpcUaBuiltInType.StatusCode => OpcUaVariant.FromStatusCode(ReadUInt32()),
        _ => throw new OpcUaDecodeException($"不支持的 Variant 标量类型：{type}。"),
    };

    private OpcUaVariant ReadArray(OpcUaBuiltInType type)
    {
        int length = ReadInt32();
        if (length < 0) return OpcUaVariant.Null;
        if (length > 1_000_000)
        {
            throw new OpcUaDecodeException($"数组长度 {length} 超限。");
        }

        switch (type)
        {
            case OpcUaBuiltInType.Boolean:
            {
                var values = new bool[length];
                for (int i = 0; i < length; i++) values[i] = ReadBoolean();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.SByte:
            {
                var values = new sbyte[length];
                for (int i = 0; i < length; i++) values[i] = ReadSByte();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Byte:
            {
                byte[] values = Take(length).ToArray();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Int16:
            {
                var values = new short[length];
                for (int i = 0; i < length; i++) values[i] = ReadInt16();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.UInt16:
            {
                var values = new ushort[length];
                for (int i = 0; i < length; i++) values[i] = ReadUInt16();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Int32:
            {
                var values = new int[length];
                for (int i = 0; i < length; i++) values[i] = ReadInt32();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.UInt32:
            {
                var values = new uint[length];
                for (int i = 0; i < length; i++) values[i] = ReadUInt32();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Int64:
            {
                var values = new long[length];
                for (int i = 0; i < length; i++) values[i] = ReadInt64();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.UInt64:
            {
                var values = new ulong[length];
                for (int i = 0; i < length; i++) values[i] = ReadUInt64();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Float:
            {
                var values = new float[length];
                for (int i = 0; i < length; i++) values[i] = ReadFloat();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.Double:
            {
                var values = new double[length];
                for (int i = 0; i < length; i++) values[i] = ReadDouble();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.String:
            {
                var values = new string?[length];
                for (int i = 0; i < length; i++) values[i] = ReadString();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.DateTime:
            {
                var values = new DateTime[length];
                for (int i = 0; i < length; i++) values[i] = ReadDateTime();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.ByteString:
            {
                var values = new byte[]?[length];
                for (int i = 0; i < length; i++) values[i] = ReadByteString();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.NodeId:
            {
                var values = new OpcUaNodeId[length];
                for (int i = 0; i < length; i++) values[i] = ReadNodeId();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.QualifiedName:
            {
                var values = new OpcUaQualifiedName[length];
                for (int i = 0; i < length; i++) values[i] = ReadQualifiedName();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.LocalizedText:
            {
                var values = new OpcUaLocalizedText[length];
                for (int i = 0; i < length; i++) values[i] = ReadLocalizedText();
                return OpcUaVariant.FromArray(type, values);
            }
            case OpcUaBuiltInType.StatusCode:
            {
                var values = new uint[length];
                for (int i = 0; i < length; i++) values[i] = ReadUInt32();
                return OpcUaVariant.FromArray(type, values);
            }
            default:
                throw new OpcUaDecodeException($"不支持的 Variant 数组类型：{type}。");
        }
    }

    /// <summary>读 DataValue。</summary>
    public OpcUaDataValue ReadDataValue()
    {
        byte mask = ReadByte();
        OpcUaVariant? value = null;
        uint statusCode = OpcUaStatusCodes.Good;
        DateTime? sourceTimestamp = null;
        DateTime? serverTimestamp = null;

        if ((mask & 0x01) != 0) value = ReadVariant();
        if ((mask & 0x02) != 0) statusCode = ReadUInt32();
        if ((mask & 0x04) != 0) sourceTimestamp = ReadDateTime();
        if ((mask & 0x08) != 0) serverTimestamp = ReadDateTime();
        if ((mask & 0x10) != 0) ReadUInt16();     // SourcePicoseconds
        if ((mask & 0x20) != 0) ReadUInt16();     // ServerPicoseconds

        return new OpcUaDataValue
        {
            Value = value,
            StatusCode = statusCode,
            SourceTimestamp = sourceTimestamp,
            ServerTimestamp = serverTimestamp,
        };
    }
}
