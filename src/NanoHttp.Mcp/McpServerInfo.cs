using System.Text.Json;

namespace NanoHttp.Mcp;

/// <summary>MCP 服务端身份（<c>serverInfo</c> / <c>initialize</c> 结果 / <c>server/discover</c> 结果）。</summary>
public sealed record McpServerInfo(string Name, string Version)
{
    /// <summary>人类可读的显示名（可选）。</summary>
    public string? Title { get; init; }

    /// <summary>一句话描述（可选）。</summary>
    public string? Description { get; init; }

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Name);
        if (Title is not null) writer.WriteString("title", Title);
        writer.WriteString("version", Version);
        if (Description is not null) writer.WriteString("description", Description);
        writer.WriteEndObject();
    }
}

/// <summary>MCP 客户端身份（从 <c>initialize</c> 请求或 <c>_meta</c> 中解析）。</summary>
public sealed record McpClientInfo(string? Name, string? Version, string? Title = null);

/// <summary>客户端能力（只解析本库会用的布尔位，其余留作原始 JSON）。</summary>
public sealed class McpClientCapabilities
{
    /// <summary>客户端是否支持 roots（握手时代的 <c>roots</c> 能力）。</summary>
    public bool Roots { get; init; }

    /// <summary>客户端是否支持 sampling。</summary>
    public bool Sampling { get; init; }

    /// <summary>客户端是否支持 elicitation。</summary>
    public bool Elicitation { get; init; }

    /// <summary>能力对象的原始 JSON（<c>null</c> 表示客户端未提供）。</summary>
    public string? RawJson { get; init; }
}

/// <summary>通知日志级别（对应 RFC 5424 的 8 级，去掉 emergency 之外只支持 RFC 5424 词表）。</summary>
public enum McpLogLevel
{
    /// <summary>debug。</summary>
    Debug = 0,

    /// <summary>info。</summary>
    Info = 1,

    /// <summary>notice。</summary>
    Notice = 2,

    /// <summary>warning。</summary>
    Warning = 3,

    /// <summary>error。</summary>
    Error = 4,

    /// <summary>critical。</summary>
    Critical = 5,

    /// <summary>alert。</summary>
    Alert = 6,

    /// <summary>emergency。</summary>
    Emergency = 7,
}

/// <summary>MCP 日志级别词表与数值互转。</summary>
public static class McpLogLevels
{
    private static readonly string[] Names = ["debug", "info", "notice", "warning", "error", "critical", "alert", "emergency"];

    /// <summary>转协议词（小写）。</summary>
    public static string ToProtocol(McpLogLevel level) => Names[(int)level];

    /// <summary>从协议词解析；不认识返回 null。</summary>
    public static McpLogLevel? TryParse(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        for (int i = 0; i < Names.Length; i++)
        {
            if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase)) return (McpLogLevel)i;
        }
        return null;
    }

    /// <summary>上报是否应发送该级别（低于阈值的丢弃）。</summary>
    public static bool ShouldSend(McpLogLevel level, McpLogLevel threshold) => level >= threshold;
}
