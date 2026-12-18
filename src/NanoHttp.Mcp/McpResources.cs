using System.Text.Json;

namespace NanoHttp.Mcp;

/// <summary>一个 MCP 资源（<c>resources/list</c> 的条目）。</summary>
public sealed class McpResource
{
    /// <summary>资源 URI（必填，唯一）。</summary>
    public required string Uri { get; init; }

    /// <summary>程序化名字。</summary>
    public required string Name { get; init; }

    /// <summary>显示名。</summary>
    public string? Title { get; init; }

    /// <summary>说明。</summary>
    public string? Description { get; init; }

    /// <summary>MIME 类型。</summary>
    public string? MimeType { get; init; }

    /// <summary>字节大小（可选）。</summary>
    public long? Size { get; init; }

    internal void WriteDefinition(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("uri", Uri);
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        if (Description is not null) writer.WriteString("description", Description);
        if (MimeType is not null) writer.WriteString("mimeType", MimeType);
        if (Size is long size) writer.WriteNumber("size", size);
        writer.WriteEndObject();
    }
}

/// <summary>资源读取结果（<c>resources/read</c>）。</summary>
public sealed class McpResourceContent
{
    /// <summary>回显的 URI。</summary>
    public required string Uri { get; init; }

    /// <summary>MIME 类型。</summary>
    public string? MimeType { get; init; }

    /// <summary>文本内容（与 <see cref="BlobBase64"/> 互斥）。</summary>
    public string? Text { get; init; }

    /// <summary>二进制内容（base64 文本）。</summary>
    public string? BlobBase64 { get; init; }

    /// <summary>文本资源。</summary>
    public static McpResourceContent FromText(string uri, string text, string? mimeType = null) =>
        new() { Uri = uri, Text = text, MimeType = mimeType };

    /// <summary>二进制资源（传原始字节，本类负责 base64）。</summary>
    public static McpResourceContent FromBytes(string uri, byte[] bytes, string? mimeType = null) =>
        new() { Uri = uri, BlobBase64 = Convert.ToBase64String(bytes), MimeType = mimeType };

    /// <summary>二进制资源（传已 base64 的文本）。</summary>
    public static McpResourceContent FromBase64(string uri, string base64, string? mimeType = null) =>
        new() { Uri = uri, BlobBase64 = base64, MimeType = mimeType };

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("uri", Uri);
        if (MimeType is not null) writer.WriteString("mimeType", MimeType);
        if (BlobBase64 is not null) writer.WriteString("blob", BlobBase64);
        else writer.WriteString("text", Text ?? string.Empty);
        writer.WriteEndObject();
    }
}

/// <summary>资源读取处理器。</summary>
public delegate ValueTask<McpResourceContent> McpResourceHandler(string uri, CancellationToken cancellationToken);

/// <summary>资源模板（<c>resources/templates/list</c> 的条目，RFC 6570 URI 模板）。</summary>
public sealed class McpResourceTemplate
{
    /// <summary>URI 模板，如 <c>file:///{path}</c>。</summary>
    public required string UriTemplate { get; init; }

    /// <summary>名字。</summary>
    public required string Name { get; init; }

    /// <summary>显示名。</summary>
    public string? Title { get; init; }

    /// <summary>说明。</summary>
    public string? Description { get; init; }

    /// <summary>MIME 类型。</summary>
    public string? MimeType { get; init; }

    /// <summary>处理器：入参是展开后的完整 URI。</summary>
    public required McpResourceHandler Handler { get; init; }

    internal void WriteDefinition(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("uriTemplate", UriTemplate);
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        if (Description is not null) writer.WriteString("description", Description);
        if (MimeType is not null) writer.WriteString("mimeType", MimeType);
        writer.WriteEndObject();
    }
}

/// <summary>提示词参数定义。</summary>
public sealed class McpPromptArgument
{
    /// <summary>参数名。</summary>
    public required string Name { get; init; }

    /// <summary>显示名。</summary>
    public string? Title { get; init; }

    /// <summary>说明。</summary>
    public string? Description { get; init; }

    /// <summary>是否必填。</summary>
    public bool Required { get; init; }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        if (Description is not null) writer.WriteString("description", Description);
        if (Required) writer.WriteBoolean("required", true);
        writer.WriteEndObject();
    }
}

/// <summary>提示词消息（<c>prompts/get</c> 结果中的一条）。</summary>
public sealed class McpPromptMessage
{
    /// <summary>角色：<c>user</c> 或 <c>assistant</c>。</summary>
    public string Role { get; init; } = "user";

    /// <summary>内容块。</summary>
    public required McpContent Content { get; init; }

    /// <summary>文本消息的快捷构造。</summary>
    public static McpPromptMessage Text(string role, string text) =>
        new() { Role = role, Content = McpContent.FromText(text) };

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("role", Role);
        writer.WritePropertyName("content");
        Content.WriteTo(writer);
        writer.WriteEndObject();
    }
}

/// <summary>提示词获取结果。</summary>
public sealed class McpPromptResult
{
    /// <summary>一句话说明（可选）。</summary>
    public string? Description { get; init; }

    /// <summary>消息列表。</summary>
    public IReadOnlyList<McpPromptMessage> Messages { get; init; } = [];

    /// <summary>纯文本提示的快捷构造。</summary>
    public static McpPromptResult FromUserText(string text, string? description = null) =>
        new() { Description = description, Messages = [McpPromptMessage.Text("user", text)] };
}

/// <summary>提示词处理器签名：入参是调用参数。</summary>
public delegate ValueTask<McpPromptResult> McpPromptHandler(
    IReadOnlyDictionary<string, string> arguments,
    CancellationToken cancellationToken);

/// <summary>一个 MCP 提示词定义。</summary>
public sealed class McpPrompt
{
    /// <summary>提示词名。</summary>
    public required string Name { get; init; }

    /// <summary>显示名。</summary>
    public string? Title { get; init; }

    /// <summary>说明。</summary>
    public string? Description { get; init; }

    /// <summary>参数表。</summary>
    public IReadOnlyList<McpPromptArgument> Arguments { get; init; } = [];

    /// <summary>处理器。</summary>
    public required McpPromptHandler Handler { get; init; }

    internal void WriteDefinition(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        if (Description is not null) writer.WriteString("description", Description);
        if (Arguments.Count > 0)
        {
            writer.WritePropertyName("arguments");
            writer.WriteStartArray();
            foreach (McpPromptArgument argument in Arguments) argument.WriteTo(writer);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }
}

/// <summary>来自工具参数的结构化解析辅助：把 <see cref="JsonElement"/> 转成 <c>IReadOnlyDictionary</c>。</summary>
public static class McpArgumentExtensions
{
    /// <summary>把 <c>params.arguments</c> 解析为字符串字典（非字符串值 JSON 原文）。解析失败返回空字典。</summary>
    public static Dictionary<string, string> ToStringDictionary(this JsonElement arguments)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arguments.ValueKind != JsonValueKind.Object) return dict;
        foreach (JsonProperty property in arguments.EnumerateObject())
        {
            dict[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Null => string.Empty,
                _ => property.Value.GetRawText(),
            };
        }
        return dict;
    }
}
