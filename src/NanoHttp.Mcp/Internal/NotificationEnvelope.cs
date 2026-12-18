using System.Text.Json;

namespace NanoHttp.Mcp.Internal;

/// <summary>MCP 通知的 JSON 写出（手写，无反射）。</summary>
internal static class NotificationEnvelope
{
    /// <summary><c>notifications/progress</c>。</summary>
    public static string Progress(string progressTokenId, double progress, double? total, string? message) =>
        RpcWriter.Notification("notifications/progress", w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("progressToken");
            w.WriteRawValue(progressTokenId, skipInputValidation: true);
            w.WriteNumber("progress", progress);
            if (total is double t) w.WriteNumber("total", t);
            if (message is not null) w.WriteString("message", message);
            w.WriteEndObject();
        });

    /// <summary><c>notifications/message</c>（日志）。</summary>
    public static string Log(McpLogLevel level, string logger, JsonElement? data) =>
        RpcWriter.Notification("notifications/message", w =>
        {
            w.WriteStartObject();
            w.WriteString("level", McpLogLevels.ToProtocol(level));
            w.WriteString("logger", logger);
            if (data is JsonElement d && d.ValueKind != JsonValueKind.Undefined)
            {
                w.WritePropertyName("data");
                w.WriteRawValue(d.GetRawText(), skipInputValidation: false);
            }
            else
            {
                w.WriteNull("data");
            }
            w.WriteEndObject();
        });

    /// <summary>按指定方法名写一条通用通知，params 用回调写。</summary>
    public static string ForSubscription(string method, string subscriptionIdRaw, Action<Utf8JsonWriter> writeBody) =>
        RpcWriter.Notification(method, w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("_meta");
            w.WriteStartObject();
            w.WritePropertyName(McpProtocol.MetaSubscriptionId);
            w.WriteRawValue(subscriptionIdRaw, skipInputValidation: true);
            w.WriteEndObject();
            writeBody(w);
            w.WriteEndObject();
        });

    /// <summary>不带订阅 ID 的现代通知（用于广播）。</summary>
    public static string ForModernSubscriptions(string method, string? uri) =>
        RpcWriter.Notification(method, w =>
        {
            if (uri is null) return;
            w.WriteStartObject();
            w.WriteString("uri", uri);
            w.WriteEndObject();
        });
}
