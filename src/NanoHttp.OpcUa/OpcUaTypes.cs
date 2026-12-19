using System.Globalization;

namespace NanoHttp.OpcUa;

/// <summary>OPC UA 内建类型（Variant 的类型编码，见 Part 6 §5.2.2.16）。</summary>
public enum OpcUaBuiltInType : byte
{
    /// <summary>空。</summary>
    Null = 0,

    /// <summary>布尔。</summary>
    Boolean = 1,

    /// <summary>有符号 8 位。</summary>
    SByte = 2,

    /// <summary>无符号 8 位。</summary>
    Byte = 3,

    /// <summary>有符号 16 位。</summary>
    Int16 = 4,

    /// <summary>无符号 16 位。</summary>
    UInt16 = 5,

    /// <summary>有符号 32 位。</summary>
    Int32 = 6,

    /// <summary>无符号 32 位。</summary>
    UInt32 = 7,

    /// <summary>有符号 64 位。</summary>
    Int64 = 8,

    /// <summary>无符号 64 位。</summary>
    UInt64 = 9,

    /// <summary>单精度浮点。</summary>
    Float = 10,

    /// <summary>双精度浮点。</summary>
    Double = 11,

    /// <summary>UTF-8 字符串。</summary>
    String = 12,

    /// <summary>UTC 时间。</summary>
    DateTime = 13,

    /// <summary>GUID。</summary>
    Guid = 14,

    /// <summary>字节串。</summary>
    ByteString = 15,

    /// <summary>XML 文本。</summary>
    XmlElement = 16,

    /// <summary>NodeId。</summary>
    NodeId = 17,

    /// <summary>ExpandedNodeId。</summary>
    ExpandedNodeId = 18,

    /// <summary>StatusCodes。</summary>
    StatusCode = 19,

    /// <summary>QualifiedName。</summary>
    QualifiedName = 20,

    /// <summary>LocalizedText。</summary>
    LocalizedText = 21,

    /// <summary>ExtensionObject。</summary>
    ExtensionObject = 22,
}

/// <summary>OPC UA 状态码（常用子集，见 Part 4 附录 A）。</summary>
public static class OpcUaStatusCodes
{
    /// <summary>Good。</summary>
    public const uint Good = 0x00000000;

    /// <summary>BadInternalError。</summary>
    public const uint BadInternalError = 0x80020000;

    /// <summary>BadServiceUnsupported。</summary>
    public const uint BadServiceUnsupported = 0x800B0000;

    /// <summary>BadNothingToDo。</summary>
    public const uint BadNothingToDo = 0x800F0000;

    /// <summary>BadTooManyOperations。</summary>
    public const uint BadTooManyOperations = 0x80100000;

    /// <summary>BadSecurityChecksFailed。</summary>
    public const uint BadSecurityChecksFailed = 0x80130000;

    /// <summary>BadUserAccessDenied。</summary>
    public const uint BadUserAccessDenied = 0x801F0000;

    /// <summary>BadIdentityTokenInvalid。</summary>
    public const uint BadIdentityTokenInvalid = 0x80200000;

    /// <summary>BadIdentityTokenRejected。</summary>
    public const uint BadIdentityTokenRejected = 0x80210000;

    /// <summary>BadSecureChannelIdInvalid。</summary>
    public const uint BadSecureChannelIdInvalid = 0x80220000;

    /// <summary>BadSessionIdInvalid。</summary>
    public const uint BadSessionIdInvalid = 0x80250000;

    /// <summary>BadSessionClosed。</summary>
    public const uint BadSessionClosed = 0x80260000;

    /// <summary>BadNodeIdInvalid。</summary>
    public const uint BadNodeIdInvalid = 0x80330000;

    /// <summary>BadNodeIdUnknown。</summary>
    public const uint BadNodeIdUnknown = 0x80340000;

    /// <summary>BadAttributeIdInvalid。</summary>
    public const uint BadAttributeIdInvalid = 0x80350000;

    /// <summary>BadIndexRangeInvalid。</summary>
    public const uint BadIndexRangeInvalid = 0x80360000;

    /// <summary>BadNotWritable。</summary>
    public const uint BadNotWritable = 0x803B0000;

    /// <summary>BadOutOfRange。</summary>
    public const uint BadOutOfRange = 0x803C0000;

    /// <summary>BadTypeMismatch。</summary>
    public const uint BadTypeMismatch = 0x80740000;

    /// <summary>BadWriteNotSupported。</summary>
    public const uint BadWriteNotSupported = 0x80730000;

    /// <summary>BadTcpMessageTypeInvalid。</summary>
    public const uint BadTcpMessageTypeInvalid = 0x807E0000;

    /// <summary>BadTcpSecureChannelUnknown。</summary>
    public const uint BadTcpSecureChannelUnknown = 0x807F0000;

    /// <summary>BadTcpMessageTooLarge。</summary>
    public const uint BadTcpMessageTooLarge = 0x80800000;

    /// <summary>BadDecodingError。</summary>
    public const uint BadDecodingError = 0x80070000;

    /// <summary>BadBrowseDirectionInvalid。</summary>
    public const uint BadBrowseDirectionInvalid = 0x804D0000;

    /// <summary>BadReferenceTypeIdInvalid。</summary>
    public const uint BadReferenceTypeIdInvalid = 0x804C0000;

    /// <summary>BadProtocolVersionUnsupported。</summary>
    public const uint BadProtocolVersionUnsupported = 0x80BE0000;

    /// <summary>BadTimestampsToReturnInvalid。</summary>
    public const uint BadTimestampsToReturnInvalid = 0x802B0000;

    /// <summary>BadSubscriptionIdInvalid。</summary>
    public const uint BadSubscriptionIdInvalid = 0x80280000;

    /// <summary>BadMonitoredItemIdInvalid。</summary>
    public const uint BadMonitoredItemIdInvalid = 0x80420000;

    /// <summary>BadNoSubscription。</summary>
    public const uint BadNoSubscription = 0x80790000;

    /// <summary>BadMessageNotAvailable。</summary>
    public const uint BadMessageNotAvailable = 0x807B0000;

    /// <summary>BadTooManySubscriptions。</summary>
    public const uint BadTooManySubscriptions = 0x80770000;

    /// <summary>BadSequenceNumberUnknown。</summary>
    public const uint BadSequenceNumberUnknown = 0x807A0000;

    /// <summary>BadRequestTooLarge。</summary>
    public const uint BadRequestTooLarge = 0x80B80000;

    /// <summary>BadMonitoringModeInvalid。</summary>
    public const uint BadMonitoringModeInvalid = 0x80410000;

    /// <summary>BadSessionNotActivated。</summary>
    public const uint BadSessionNotActivated = 0x80270000;

    /// <summary>BadContinuationPointInvalid。</summary>
    public const uint BadContinuationPointInvalid = 0x804A0000;

    /// <summary>BadNodeClassInvalid。</summary>
    public const uint BadNodeClassInvalid = 0x805F0000;

    /// <summary>BadTooManyMonitoredItems。</summary>
    public const uint BadTooManyMonitoredItems = 0x80DB0000;

    /// <summary>BadTooManySessions（服务端会话数已到上限）。</summary>
    public const uint BadTooManySessions = 0x80560000;

    /// <summary>BadTooManyPublishRequests（挂起的 Publish 请求已到上限）。</summary>
    public const uint BadTooManyPublishRequests = 0x80780000;

    /// <summary>BadNoContinuationPoints（续传点已用完）。</summary>
    public const uint BadNoContinuationPoints = 0x804B0000;

    /// <summary>BadSecureChannelTokenUnknown（安全令牌已过期或不可识别）。</summary>
    public const uint BadSecureChannelTokenUnknown = 0x80870000;
}

/// <summary>本库会用到 OPC UA 标准节点 NodeId（命名空间 0）。</summary>
public static class OpcUaStandardNodes
{
    /// <summary>RootFolder（84）。</summary>
    public static readonly OpcUaNodeId RootFolder = OpcUaNodeId.Numeric(0, 84);

    /// <summary>ObjectsFolder（85）。</summary>
    public static readonly OpcUaNodeId ObjectsFolder = OpcUaNodeId.Numeric(0, 85);

    /// <summary>TypesFolder（86）。</summary>
    public static readonly OpcUaNodeId TypesFolder = OpcUaNodeId.Numeric(0, 86);

    /// <summary>ViewsFolder（87）。</summary>
    public static readonly OpcUaNodeId ViewsFolder = OpcUaNodeId.Numeric(0, 87);

    /// <summary>Server 对象（2253）。</summary>
    public static readonly OpcUaNodeId Server = OpcUaNodeId.Numeric(0, 2253);

    /// <summary>Server.ServerArray（2254）。</summary>
    public static readonly OpcUaNodeId ServerArray = OpcUaNodeId.Numeric(0, 2254);

    /// <summary>Server.NamespaceArray（2255）。</summary>
    public static readonly OpcUaNodeId NamespaceArray = OpcUaNodeId.Numeric(0, 2255);

    /// <summary>Server.ServerStatus（2256）。</summary>
    public static readonly OpcUaNodeId ServerStatus = OpcUaNodeId.Numeric(0, 2256);

    /// <summary>Server.ServerStatus.StartTime（2257）。</summary>
    public static readonly OpcUaNodeId ServerStatusStartTime = OpcUaNodeId.Numeric(0, 2257);

    /// <summary>Server.ServerStatus.CurrentTime（2258）。</summary>
    public static readonly OpcUaNodeId ServerStatusCurrentTime = OpcUaNodeId.Numeric(0, 2258);

    /// <summary>Server.ServerStatus.State（2259）。</summary>
    public static readonly OpcUaNodeId ServerStatusState = OpcUaNodeId.Numeric(0, 2259);

    /// <summary>Server.ServiceLevel（2267）。</summary>
    public static readonly OpcUaNodeId ServiceLevel = OpcUaNodeId.Numeric(0, 2267);

    /// <summary>FolderType（61）。</summary>
    public static readonly OpcUaNodeId FolderType = OpcUaNodeId.Numeric(0, 61);

    /// <summary>BaseObjectType（58）。</summary>
    public static readonly OpcUaNodeId BaseObjectType = OpcUaNodeId.Numeric(0, 58);

    /// <summary>BaseDataVariableType（63）。</summary>
    public static readonly OpcUaNodeId BaseDataVariableType = OpcUaNodeId.Numeric(0, 63);

    /// <summary>PropertyType（68）。</summary>
    public static readonly OpcUaNodeId PropertyType = OpcUaNodeId.Numeric(0, 68);

    /// <summary>References（31）。</summary>
    public static readonly OpcUaNodeId References = OpcUaNodeId.Numeric(0, 31);

    /// <summary>HierarchicalReferences（33）。</summary>
    public static readonly OpcUaNodeId HierarchicalReferences = OpcUaNodeId.Numeric(0, 33);

    /// <summary>Organizes（35）。</summary>
    public static readonly OpcUaNodeId Organizes = OpcUaNodeId.Numeric(0, 35);

    /// <summary>HasChild（34）。</summary>
    public static readonly OpcUaNodeId HasChild = OpcUaNodeId.Numeric(0, 34);

    /// <summary>HasTypeDefinition（40）。</summary>
    public static readonly OpcUaNodeId HasTypeDefinition = OpcUaNodeId.Numeric(0, 40);

    /// <summary>HasProperty（46）。</summary>
    public static readonly OpcUaNodeId HasProperty = OpcUaNodeId.Numeric(0, 46);

    /// <summary>HasComponent（47）。</summary>
    public static readonly OpcUaNodeId HasComponent = OpcUaNodeId.Numeric(0, 47);

    /// <summary>取内建类型对应的标准 DataType 节点（ns=0）。</summary>
    public static OpcUaNodeId DataTypeOf(OpcUaBuiltInType type) => type switch
    {
        OpcUaBuiltInType.Boolean => OpcUaNodeId.Numeric(0, 1),
        OpcUaBuiltInType.SByte => OpcUaNodeId.Numeric(0, 2),
        OpcUaBuiltInType.Byte => OpcUaNodeId.Numeric(0, 3),
        OpcUaBuiltInType.Int16 => OpcUaNodeId.Numeric(0, 4),
        OpcUaBuiltInType.UInt16 => OpcUaNodeId.Numeric(0, 5),
        OpcUaBuiltInType.Int32 => OpcUaNodeId.Numeric(0, 6),
        OpcUaBuiltInType.UInt32 => OpcUaNodeId.Numeric(0, 7),
        OpcUaBuiltInType.Int64 => OpcUaNodeId.Numeric(0, 8),
        OpcUaBuiltInType.UInt64 => OpcUaNodeId.Numeric(0, 9),
        OpcUaBuiltInType.Float => OpcUaNodeId.Numeric(0, 10),
        OpcUaBuiltInType.Double => OpcUaNodeId.Numeric(0, 11),
        OpcUaBuiltInType.String => OpcUaNodeId.Numeric(0, 12),
        OpcUaBuiltInType.DateTime => OpcUaNodeId.Numeric(0, 13),
        OpcUaBuiltInType.Guid => OpcUaNodeId.Numeric(0, 14),
        OpcUaBuiltInType.ByteString => OpcUaNodeId.Numeric(0, 15),
        _ => OpcUaNodeId.Numeric(0, 24),   // BaseDataType
    };
}

/// <summary>OPC UA NodeId。支持数字与字符串两种标识。</summary>
public readonly struct OpcUaNodeId : IEquatable<OpcUaNodeId>
{
    /// <summary>命名空间索引。</summary>
    public ushort NamespaceIndex { get; }

    /// <summary>数字标识（<see cref="IsString"/> 为 true 时无意义）。</summary>
    public uint NumericIdentifier { get; }

    /// <summary>字符串标识（null 表示数字标识）。</summary>
    public string? StringId { get; }

    /// <summary>是否为字符串标识。</summary>
    public bool IsString => StringId is not null;

    /// <summary>空 NodeId（ns=0;i=0）。</summary>
    public static OpcUaNodeId Null => default;

    private OpcUaNodeId(ushort namespaceIndex, uint numeric, string? stringId)
    {
        NamespaceIndex = namespaceIndex;
        NumericIdentifier = numeric;
        StringId = stringId;
    }

    /// <summary>数字标识。</summary>
    public static OpcUaNodeId Numeric(ushort namespaceIndex, uint identifier) =>
        new(namespaceIndex, identifier, null);

    /// <summary>字符串标识。</summary>
    public static OpcUaNodeId String(ushort namespaceIndex, string identifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier);
        return new OpcUaNodeId(namespaceIndex, 0, identifier);
    }

    /// <summary>是否为 null（ns=0 且数字标识为 0，或字符串标识为空）。</summary>
    public bool IsNull => !IsString && NamespaceIndex == 0 && NumericIdentifier == 0;

    /// <inheritdoc/>
    public bool Equals(OpcUaNodeId other) =>
        NamespaceIndex == other.NamespaceIndex
        && string.Equals(StringId, other.StringId, StringComparison.Ordinal)
        && NumericIdentifier == other.NumericIdentifier;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is OpcUaNodeId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(NamespaceIndex, StringId is null ? NumericIdentifier : 0, StringId);

    /// <summary>==。</summary>
    public static bool operator ==(OpcUaNodeId left, OpcUaNodeId right) => left.Equals(right);

    /// <summary>!=。</summary>
    public static bool operator !=(OpcUaNodeId left, OpcUaNodeId right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() => IsString
        ? string.Create(CultureInfo.InvariantCulture, $"ns={NamespaceIndex};s={StringId}")
        : string.Create(CultureInfo.InvariantCulture, $"ns={NamespaceIndex};i={NumericIdentifier}");
}

/// <summary>OPC UA QualifiedName（命名空间索引 + 名字）。</summary>
/// <param name="NamespaceIndex">命名空间索引。</param>
/// <param name="Name">名字。</param>
public readonly record struct OpcUaQualifiedName(ushort NamespaceIndex, string Name);

/// <summary>OPC UA LocalizedText。</summary>
/// <param name="Text">文本。</param>
/// <param name="Locale">语言（可空）。</param>
public readonly record struct OpcUaLocalizedText(string Text, string? Locale = null);

/// <summary>
/// OPC UA Variant：一个带类型标签的值（标量或同质数组）。
/// 标量值是 CLR 基元；数组是基元数组（<c>double[]</c>、<c>string[]</c> 等）。
/// </summary>
public sealed class OpcUaVariant
{
    private readonly object? _value;
    private readonly Array? _array;

    private OpcUaVariant(OpcUaBuiltInType type, object? value, Array? array, bool isArray)
    {
        Type = type;
        _value = value;
        _array = array;
        IsArray = isArray;
    }

    /// <summary>Variant 类型。</summary>
    public OpcUaBuiltInType Type { get; }

    /// <summary>是否为数组。</summary>
    public bool IsArray { get; }

    /// <summary>空值。</summary>
    public static OpcUaVariant Null => new(OpcUaBuiltInType.Null, null, null, false);

    /// <summary>标量值（数组为 null）。</summary>
    public object? Scalar => _value;

    /// <summary>数组值（非数组为 null）。</summary>
    public Array? Array => _array;

    /// <summary>布尔。</summary>
    public static OpcUaVariant FromBoolean(bool value) => new(OpcUaBuiltInType.Boolean, value, null, false);

    /// <summary>SByte。</summary>
    public static OpcUaVariant FromSByte(sbyte value) => new(OpcUaBuiltInType.SByte, value, null, false);

    /// <summary>Byte。</summary>
    public static OpcUaVariant FromByte(byte value) => new(OpcUaBuiltInType.Byte, value, null, false);

    /// <summary>Int16。</summary>
    public static OpcUaVariant FromInt16(short value) => new(OpcUaBuiltInType.Int16, value, null, false);

    /// <summary>UInt16。</summary>
    public static OpcUaVariant FromUInt16(ushort value) => new(OpcUaBuiltInType.UInt16, value, null, false);

    /// <summary>Int32。</summary>
    public static OpcUaVariant FromInt32(int value) => new(OpcUaBuiltInType.Int32, value, null, false);

    /// <summary>UInt32。</summary>
    public static OpcUaVariant FromUInt32(uint value) => new(OpcUaBuiltInType.UInt32, value, null, false);

    /// <summary>Int64。</summary>
    public static OpcUaVariant FromInt64(long value) => new(OpcUaBuiltInType.Int64, value, null, false);

    /// <summary>UInt64。</summary>
    public static OpcUaVariant FromUInt64(ulong value) => new(OpcUaBuiltInType.UInt64, value, null, false);

    /// <summary>Float。</summary>
    public static OpcUaVariant FromFloat(float value) => new(OpcUaBuiltInType.Float, value, null, false);

    /// <summary>Double。</summary>
    public static OpcUaVariant FromDouble(double value) => new(OpcUaBuiltInType.Double, value, null, false);

    /// <summary>字符串。</summary>
    public static OpcUaVariant FromString(string? value) =>
        new(OpcUaBuiltInType.String, value, null, false);

    /// <summary>UTC 时间。</summary>
    public static OpcUaVariant FromDateTime(DateTime value) =>
        new(OpcUaBuiltInType.DateTime, value.ToUniversalTime(), null, false);

    /// <summary>字节串。</summary>
    public static OpcUaVariant FromByteString(byte[]? value) =>
        new(OpcUaBuiltInType.ByteString, value, null, false);

    /// <summary>GUID。</summary>
    public static OpcUaVariant FromGuid(Guid value) =>
        new(OpcUaBuiltInType.Guid, value, null, false);

    /// <summary>NodeId。</summary>
    public static OpcUaVariant FromNodeId(OpcUaNodeId value) =>
        new(OpcUaBuiltInType.NodeId, value, null, false);

    /// <summary>QualifiedName。</summary>
    public static OpcUaVariant FromQualifiedName(OpcUaQualifiedName value) =>
        new(OpcUaBuiltInType.QualifiedName, value, null, false);

    /// <summary>LocalizedText。</summary>
    public static OpcUaVariant FromLocalizedText(OpcUaLocalizedText value) =>
        new(OpcUaBuiltInType.LocalizedText, value, null, false);

    /// <summary>StatusCode。</summary>
    public static OpcUaVariant FromStatusCode(uint value) =>
        new(OpcUaBuiltInType.StatusCode, value, null, false);

    /// <summary>数组（<paramref name="values"/> 的元素类型须与 <paramref name="type"/> 匹配）。</summary>
    public static OpcUaVariant FromArray(OpcUaBuiltInType type, Array values) =>
        new(type, null, values, true);

    /// <summary>空数组。</summary>
    public static OpcUaVariant NullValue(OpcUaBuiltInType type) => new(type, null, null, false);

    /// <summary>按点位声明类型把 CLR 值包成 Variant。</summary>
    public static OpcUaVariant Box(OpcUaBuiltInType type, object? value)
    {
        if (value is null) return NullValue(type);

        // 数组：按类型直接透传（string[] / double[] / int[] ...）。
        if (value is Array array && value is not byte[])
        {
            return new OpcUaVariant(type, null, array, isArray: true);
        }
        if (type == OpcUaBuiltInType.ByteString && value is byte[] bytesScalar)
        {
            return FromByteString(bytesScalar);
        }

        return type switch
        {
            OpcUaBuiltInType.Boolean => FromBoolean(Convert.ToBoolean(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.SByte => FromSByte(Convert.ToSByte(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Byte => FromByte(Convert.ToByte(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Int16 => FromInt16(Convert.ToInt16(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.UInt16 => FromUInt16(Convert.ToUInt16(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Int32 => FromInt32(Convert.ToInt32(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.UInt32 => FromUInt32(Convert.ToUInt32(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Int64 => FromInt64(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.UInt64 => FromUInt64(Convert.ToUInt64(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Float => FromFloat(Convert.ToSingle(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.Double => FromDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.String => FromString(value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture)),
            OpcUaBuiltInType.DateTime => FromDateTime(value is DateTime dt ? dt : DateTime.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)),
            OpcUaBuiltInType.ByteString => FromByteString(value as byte[] ?? (byte[])value),
            OpcUaBuiltInType.Guid => FromGuid(value is Guid g ? g : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!)),
            _ => NullValue(type),
        };
    }

    /// <summary>取标量值的字符串表示（日志/示例用）。</summary>
    public string ToDisplayString()
    {
        if (IsArray)
        {
            if (_array is null) return "null[]";
            return $"{Type}[{_array.Length}]";
        }
        if (_value is null) return "null";
        if (_value is DateTime dt) return dt.ToString("O", CultureInfo.InvariantCulture);
        return Convert.ToString(_value, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}

/// <summary>OPC UA DataValue：值 + 状态码 + 时间戳。</summary>
public sealed class OpcUaDataValue
{
    /// <summary>值（可空）。</summary>
    public OpcUaVariant? Value { get; init; }

    /// <summary>状态码（默认 Good）。</summary>
    public uint StatusCode { get; init; } = OpcUaStatusCodes.Good;

    /// <summary>源时间戳（UTC）。</summary>
    public DateTime? SourceTimestamp { get; init; }

    /// <summary>服务器时间戳（UTC）。</summary>
    public DateTime? ServerTimestamp { get; init; }

    /// <summary>以 Variant 构造 Good 值。</summary>
    public static OpcUaDataValue Of(OpcUaVariant value, DateTime? sourceTimestamp = null) => new()
    {
        Value = value,
        StatusCode = OpcUaStatusCodes.Good,
        SourceTimestamp = sourceTimestamp ?? DateTime.UtcNow,
    };

    /// <summary>错误 DataValue（仅状态码）。</summary>
    public static OpcUaDataValue Bad(uint statusCode) => new() { StatusCode = statusCode };
}
