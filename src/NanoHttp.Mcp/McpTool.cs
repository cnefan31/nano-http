using System.Text.Json;

namespace NanoHttp.Mcp;

/// <summary>工具调用处理器的返回值。</summary>
public sealed class McpToolResult
{
    /// <summary>内容块列表（可为空）。</summary>
    public IReadOnlyList<McpContent> Content { get; init; } = [];

    /// <summary>结构化结果（JSON 文本，写入 <c>structuredContent</c>）；null 表示不输出。</summary>
    public string? StructuredContentJson { get; init; }

    /// <summary>是否为「工具执行错误」（模型可自纠，而非协议错误）。</summary>
    public bool IsError { get; init; }

    /// <summary>单个文本结果。</summary>
    public static McpToolResult Text(string text, bool isError = false) =>
        new() { Content = [McpContent.FromText(text)], IsError = isError };

    /// <summary>文本 + 结构化 JSON（<c>structuredContent</c> 原样输出；文本可作回退）。</summary>
    public static McpToolResult Structured(string json, string? text = null, bool isError = false) =>
        new()
        {
            Content = [McpContent.FromText(text ?? json)],
            StructuredContentJson = json,
            IsError = isError,
        };

    /// <summary>工具执行错误（<c>isError: true</c>，非 JSON-RPC 错误）。</summary>
    public static McpToolResult Error(string message) => Text(message, isError: true);

    /// <summary>多个内容块。</summary>
    public static McpToolResult FromContent(params McpContent[] content) => new() { Content = content };
}

/// <summary>工具返回的内容块（text / image / audio / resource_link / resource）。</summary>
public sealed class McpContent
{
    private readonly string _kind;
    private string _text = null!;
    private string? _data;
    private string? _mimeType;
    private string? _uri;
    private string? _name;
    private string? _description;
    private string? _resourceText;
    private string? _resourceBlob;

    private McpContent(string kind) => _kind = kind;

    /// <summary>文本内容块。</summary>
    public static McpContent FromText(string text) =>
        new("text") { _text = text };

    /// <summary>图片内容块（<paramref name="dataBase64"/> 已是 base64）。</summary>
    public static McpContent FromImage(string dataBase64, string mimeType) =>
        new("image") { _data = dataBase64, _mimeType = mimeType };

    /// <summary>音频内容块。</summary>
    public static McpContent FromAudio(string dataBase64, string mimeType) =>
        new("audio") { _data = dataBase64, _mimeType = mimeType };

    /// <summary>资源链接内容块。</summary>
    public static McpContent FromResourceLink(string uri, string name, string? description = null, string? mimeType = null) =>
        new("resource_link") { _uri = uri, _name = name, _description = description, _mimeType = mimeType };

    /// <summary>内嵌资源内容块（文本）。</summary>
    public static McpContent FromEmbeddedTextResource(string uri, string text, string? mimeType = null) =>
        new("resource") { _uri = uri, _resourceText = text, _mimeType = mimeType };

    /// <summary>内嵌资源内容块（二进制，base64）。</summary>
    public static McpContent FromEmbeddedBlobResource(string uri, string dataBase64, string? mimeType = null) =>
        new("resource") { _uri = uri, _resourceBlob = dataBase64, _mimeType = mimeType };

    /// <summary>内容类型（<c>type</c> 字段）。</summary>
    public string Type => _kind;

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type", _kind);
        switch (_kind)
        {
            case "text":
                writer.WriteString("text", _text ?? string.Empty);
                break;
            case "image":
            case "audio":
                writer.WriteString("data", _data ?? string.Empty);
                writer.WriteString("mimeType", _mimeType ?? "application/octet-stream");
                break;
            case "resource_link":
                writer.WriteString("uri", _uri ?? string.Empty);
                writer.WriteString("name", _name ?? string.Empty);
                if (_description is not null) writer.WriteString("description", _description);
                if (_mimeType is not null) writer.WriteString("mimeType", _mimeType);
                break;
            case "resource":
                writer.WritePropertyName("resource");
                writer.WriteStartObject();
                writer.WriteString("uri", _uri ?? string.Empty);
                if (_mimeType is not null) writer.WriteString("mimeType", _mimeType);
                if (_resourceBlob is not null) writer.WriteString("blob", _resourceBlob);
                else writer.WriteString("text", _resourceText ?? string.Empty);
                writer.WriteEndObject();
                break;
        }
        writer.WriteEndObject();
    }
}

/// <summary>工具调用上下文。</summary>
public sealed class McpToolContext
{
    /// <summary>调用参数（<c>params.arguments</c>；缺省为未定义 Element）。</summary>
    public required JsonElement Arguments { get; init; }

    /// <summary>取消令牌（客户端取消、连接断开或超时）。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>本次请求的协议版本（<c>null</c> 表示握手前/未知）。</summary>
    public string? ProtocolVersion { get; init; }

    /// <summary>客户端信息（若提供）。</summary>
    public McpClientInfo? ClientInfo { get; init; }

    /// <summary>工具名。</summary>
    public string ToolName { get; init; } = string.Empty;

    /// <summary>上报进度（握手时代经 <c>notifications/progress</c> 下发；只有在服务端可流式时才会真正发出）。</summary>
    public Func<double, double?, string?, CancellationToken, ValueTask>? Progress { get; init; }

    /// <summary>发送日志通知（受 <c>logging/setLevel</c> 阈值约束）。</summary>
    public Func<McpLogLevel, string, JsonElement?, CancellationToken, ValueTask>? Log { get; init; }

    /// <summary>读一个字符串参数。</summary>
    public string? GetString(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>读一个数值参数。</summary>
    public double? GetNumber(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    /// <summary>读一个布尔参数。</summary>
    public bool? GetBool(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out JsonElement v)
            && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;
}

/// <summary>工具处理器签名。</summary>
public delegate ValueTask<McpToolResult> McpToolHandler(McpToolContext context);

/// <summary>一个 MCP 工具的定义。</summary>
public sealed class McpTool
{
    /// <summary>工具名（1–128 字符，建议 <c>[A-Za-z0-9_.-]</c>）。</summary>
    public required string Name { get; init; }

    /// <summary>人类可读显示名。</summary>
    public string? Title { get; init; }

    /// <summary>工具说明（给模型看）。</summary>
    public string? Description { get; init; }

    /// <summary>
    /// 输入 JSON Schema（JSON 文本）。必须是一个 JSON Schema 对象；
    /// 缺省为 <c>{"type":"object","additionalProperties":false}</c>。
    /// </summary>
    public string InputSchemaJson { get; init; } = """{"type":"object","additionalProperties":false}""";

    /// <summary>输出 JSON Schema（JSON 文本，可选）。</summary>
    public string? OutputSchemaJson { get; init; }

    /// <summary>只读提示。对应 <c>annotations.readOnlyHint</c>。</summary>
    public bool? ReadOnlyHint { get; init; }

    /// <summary>破坏性提示。对应 <c>annotations.destructiveHint</c>。</summary>
    public bool? DestructiveHint { get; init; }

    /// <summary>幂等提示。对应 <c>annotations.idempotentHint</c>。</summary>
    public bool? IdempotentHint { get; init; }

    /// <summary>是否可能访问外部开放世界。对应 <c>annotations.openWorldHint</c>。</summary>
    public bool? OpenWorldHint { get; init; }

    /// <summary>处理器。</summary>
    public required McpToolHandler Handler { get; init; }

    internal void WriteDefinition(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        if (Description is not null) writer.WriteString("description", Description);
        writer.WritePropertyName("inputSchema");
        writer.WriteRawValue(InputSchemaJson, skipInputValidation: false);
        if (OutputSchemaJson is not null)
        {
            writer.WritePropertyName("outputSchema");
            writer.WriteRawValue(OutputSchemaJson, skipInputValidation: false);
        }

        bool anyAnnotation = ReadOnlyHint is not null || DestructiveHint is not null
            || IdempotentHint is not null || OpenWorldHint is not null;
        if (anyAnnotation)
        {
            writer.WritePropertyName("annotations");
            writer.WriteStartObject();
            if (ReadOnlyHint is bool ro) writer.WriteBoolean("readOnlyHint", ro);
            if (DestructiveHint is bool d) writer.WriteBoolean("destructiveHint", d);
            if (IdempotentHint is bool i) writer.WriteBoolean("idempotentHint", i);
            if (OpenWorldHint is bool o) writer.WriteBoolean("openWorldHint", o);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
