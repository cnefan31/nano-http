using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>NanoResponse 的写入扩展（与 NanoServer 同名 API 对齐）。</summary>
public static class ResponseExtensions
{
    /// <summary>写出文本响应并结束。</summary>
    public static Task WriteAsync(
        this NanoResponse response,
        string content,
        string? contentType = null,
        int statusCode = 200,
        CancellationToken ct = default)
        => response.WriteAsync(content, contentType ?? ContentTypes.Plain, (int?)statusCode, ct);

    /// <summary>写出 JSON 响应并结束。调用方负责序列化。</summary>
    public static Task WriteJsonAsync(this NanoResponse response, string json, int statusCode = 200, CancellationToken ct = default)
        => response.WriteJsonAsync(json, statusCode, ct);

    /// <summary>写出 204 No Content 并结束。</summary>
    public static Task WriteNoContentAsync(this NanoResponse response) => response.WriteNoContentAsync();

    /// <summary>写出错误响应（纯文本）并结束。</summary>
    public static Task WriteErrorAsync(this NanoResponse response, int statusCode, string message, CancellationToken ct = default)
        => response.WriteErrorAsync(statusCode, message, ct);

    /// <summary>添加或覆盖响应头。</summary>
    public static void SetHeader(this NanoResponse response, string name, string value) => response.Headers[name] = value;
}
