using System.Text.Json;

namespace NanoHttp.Mcp.Internal;

/// <summary>一条入站 JSON-RPC 信封的分类。</summary>
internal enum RpcKind
{
    /// <summary>请求（带 id，需要回响应）。</summary>
    Request,

    /// <summary>通知（无 id，不回响应）。</summary>
    Notification,

    /// <summary>响应（客户端回给服务端的 result/error；本库不主动发请求，接受并忽略）。</summary>
    Response,

    /// <summary>非法信封。</summary>
    Invalid,
}

/// <summary>解析后的 JSON-RPC 信封。</summary>
internal sealed class RpcEnvelope
{
    public RpcKind Kind { get; init; } = RpcKind.Invalid;

    /// <summary>请求 id 的原始 JSON 文本（数字或字符串），无 id 为 null。</summary>
    public string? IdRaw { get; init; }

    /// <summary>方法名（请求/通知）。</summary>
    public string? Method { get; init; }

    /// <summary>params 元素；缺省为 <see cref="JsonValueKind.Undefined"/>。</summary>
    public JsonElement Params { get; init; }

    /// <summary>非法信封时的错误码。</summary>
    public int ErrorCode { get; init; } = McpErrorCodes.InvalidRequest;

    /// <summary>非法信封时的错误描述。</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>JSON-RPC 2.0 信封解析（手写，无反射）。</summary>
internal static class RpcParser
{
    public static RpcEnvelope Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new RpcEnvelope { Kind = RpcKind.Invalid, ErrorMessage = "请求必须是 JSON 对象" };
        }

        if (!root.TryGetProperty("jsonrpc", out JsonElement version)
            || version.ValueKind != JsonValueKind.String
            || version.GetString() != "2.0")
        {
            // 有 id 就尽量回显，便于客户端关联。
            return new RpcEnvelope
            {
                Kind = RpcKind.Invalid,
                IdRaw = TryReadId(root),
                ErrorCode = McpErrorCodes.InvalidRequest,
                ErrorMessage = "jsonrpc 必须为 \"2.0\"",
            };
        }

        bool hasMethod = root.TryGetProperty("method", out JsonElement methodElement);
        bool hasId = root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind != JsonValueKind.Null;

        JsonElement parameters = root.TryGetProperty("params", out JsonElement p) ? p : default;

        if (hasMethod)
        {
            if (methodElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(methodElement.GetString()))
            {
                return new RpcEnvelope
                {
                    Kind = RpcKind.Invalid,
                    IdRaw = TryReadId(root),
                    ErrorMessage = "method 必须是非空字符串",
                };
            }

            string method = methodElement.GetString()!;

            if (hasId)
            {
                JsonValueKind idKind = idElement.ValueKind;
                if (idKind is not (JsonValueKind.String or JsonValueKind.Number))
                {
                    return new RpcEnvelope
                    {
                        Kind = RpcKind.Invalid,
                        ErrorMessage = "id 必须是字符串或数字（MCP 不允许 null）",
                    };
                }
                return new RpcEnvelope
                {
                    Kind = RpcKind.Request,
                    IdRaw = idElement.GetRawText(),
                    Method = method,
                    Params = parameters,
                };
            }

            return new RpcEnvelope
            {
                Kind = RpcKind.Notification,
                Method = method,
                Params = parameters,
            };
        }

        if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
        {
            return new RpcEnvelope { Kind = RpcKind.Response, IdRaw = TryReadId(root) };
        }

        return new RpcEnvelope
        {
            Kind = RpcKind.Invalid,
            IdRaw = TryReadId(root),
            ErrorMessage = "既不是请求也不是响应：缺 method 与 result/error",
        };
    }

    private static string? TryReadId(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("id", out JsonElement id)
            && id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            return id.GetRawText();
        }
        return null;
    }
}

/// <summary>JSON-RPC 2.0 响应/通知写出（手写，无反射）。</summary>
internal static class RpcWriter
{
    /// <summary>写一个 result 响应。</summary>
    public static string Result(string idRaw, Action<Utf8JsonWriter> writeResult) =>
        JsonOut.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            w.WriteRawValue(idRaw, skipInputValidation: true);
            w.WritePropertyName("result");
            writeResult(w);
            w.WriteEndObject();
        });

    /// <summary>写一个 error 响应。id 为 null 时写 <c>"id":null</c>。</summary>
    public static string Error(string? idRaw, int code, string message, Action<Utf8JsonWriter>? writeData = null) =>
        JsonOut.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            if (idRaw is null) w.WriteNull("id");
            else
            {
                w.WritePropertyName("id");
                w.WriteRawValue(idRaw, skipInputValidation: true);
            }
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            if (writeData is not null)
            {
                w.WritePropertyName("data");
                writeData(w);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });

    /// <summary>写一条 JSON-RPC 通知（无 id）。</summary>
    public static string Notification(string method, Action<Utf8JsonWriter>? writeParams = null) =>
        JsonOut.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", method);
            if (writeParams is not null)
            {
                w.WritePropertyName("params");
                writeParams(w);
            }
            w.WriteEndObject();
        });
}
