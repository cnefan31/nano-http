using NanoHttp.Mcp.Internal;

namespace NanoHttp.Mcp;

/// <summary>服务端可广播的通知类型。</summary>
public enum McpNotificationKind
{
    /// <summary>工具列表变化：<c>notifications/tools/list_changed</c>。</summary>
    ToolsListChanged = 0,

    /// <summary>提示词列表变化：<c>notifications/prompts/list_changed</c>。</summary>
    PromptsListChanged = 1,

    /// <summary>资源列表变化：<c>notifications/resources/list_changed</c>。</summary>
    ResourcesListChanged = 2,

    /// <summary>某个资源更新：<c>notifications/resources/updated</c>（带 uri）。</summary>
    ResourceUpdated = 3,
}

/// <summary>通知 JSON 构造（供传输层与订阅流使用）。</summary>
public static class McpNotifications
{
    /// <summary>取通知类型对应的方法名。</summary>
    public static string MethodName(McpNotificationKind kind) => kind switch
    {
        McpNotificationKind.ToolsListChanged => "notifications/tools/list_changed",
        McpNotificationKind.PromptsListChanged => "notifications/prompts/list_changed",
        McpNotificationKind.ResourcesListChanged => "notifications/resources/list_changed",
        McpNotificationKind.ResourceUpdated => "notifications/resources/updated",
        _ => "notifications/tools/list_changed",
    };

    /// <summary>
    /// 构造一条通知 JSON。<paramref name="subscriptionIdRaw"/> 为 null 表示不带订阅 ID
    /// （握手时代与 stdio 场景）。
    /// </summary>
    public static string Build(McpNotificationKind kind, string? subscriptionIdRaw = null, string? uri = null)
    {
        string method = MethodName(kind);
        bool hasMeta = subscriptionIdRaw is not null;
        bool hasUri = kind == McpNotificationKind.ResourceUpdated && uri is not null;

        return JsonOut.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", method);
            if (hasMeta || hasUri)
            {
                w.WritePropertyName("params");
                w.WriteStartObject();
                if (hasMeta)
                {
                    w.WritePropertyName("_meta");
                    w.WriteStartObject();
                    w.WritePropertyName(McpProtocol.MetaSubscriptionId);
                    w.WriteRawValue(subscriptionIdRaw!, skipInputValidation: true);
                    w.WriteEndObject();
                }
                if (hasUri) w.WriteString("uri", uri!);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    /// <summary>订阅确认通知（<c>subscriptions/listen</c> 恒为第一帧）。</summary>
    public static string Acknowledged(string subscriptionIdRaw, bool toolsListChanged, bool promptsListChanged,
        bool resourcesListChanged, IReadOnlyList<string> resourceSubscriptions) =>
        RpcWriter.Notification("notifications/subscriptions/acknowledged", w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("_meta");
            w.WriteStartObject();
            w.WritePropertyName(McpProtocol.MetaSubscriptionId);
            w.WriteRawValue(subscriptionIdRaw, skipInputValidation: true);
            w.WriteEndObject();

            w.WritePropertyName("notifications");
            w.WriteStartObject();
            if (toolsListChanged) w.WriteBoolean("toolsListChanged", true);
            if (promptsListChanged) w.WriteBoolean("promptsListChanged", true);
            if (resourcesListChanged) w.WriteBoolean("resourcesListChanged", true);
            if (resourceSubscriptions.Count > 0)
            {
                w.WritePropertyName("resourceSubscriptions");
                w.WriteStartArray();
                foreach (string uri in resourceSubscriptions) w.WriteStringValue(uri);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });

    /// <summary>订阅的优雅结束结果（服务端主动结束时发出）。</summary>
    public static string GracefulEnd(string idRaw, string subscriptionIdRaw) =>
        RpcWriter.Result(idRaw, w =>
        {
            w.WriteStartObject();
            w.WriteString("resultType", McpProtocol.ResultTypeComplete);
            w.WritePropertyName("_meta");
            w.WriteStartObject();
            w.WritePropertyName(McpProtocol.MetaSubscriptionId);
            w.WriteRawValue(subscriptionIdRaw, skipInputValidation: true);
            w.WriteEndObject();
            w.WriteEndObject();
        });
}
