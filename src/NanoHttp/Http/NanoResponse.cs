using System.Text;

namespace NanoHttp.Http;

/// <summary>一次 HTTP 响应。处理器通过它写出状态码、头与正文。</summary>
public sealed class NanoResponse
{
    private readonly Internal.NanoConnection _connection;

    internal NanoResponse(Internal.NanoConnection connection) => _connection = connection;

    /// <summary>状态码，默认 200。</summary>
    public int StatusCode { get; set; } = 200;

    /// <summary>响应头集合（名字大小写不敏感）。</summary>
    public NanoHeaderCollection Headers { get; } = new();

    /// <summary>
    /// 响应体长度。null 表示未知：HTTP/1.1 自动用 chunked，HTTP/1.0 以关闭连接界定。
    /// </summary>
    public long? ContentLength { get; set; }

    /// <summary>Content-Type 头的便利属性。</summary>
    public string? ContentType
    {
        get => Headers["Content-Type"];
        set
        {
            if (value is null) Headers.Remove("Content-Type");
            else Headers["Content-Type"] = value;
        }
    }

    /// <summary>是否已开始写出响应（状态行已发出）。开始后状态码与头不可再改。</summary>
    public bool HasStarted => _connection.ResponseStarted;

    /// <summary>响应是否已结束。</summary>
    public bool IsCompleted { get; private set; }

    /// <summary>
    /// 响应体写入流。写入即开始响应（自动采用 Content-Length 或 chunked）。
    /// </summary>
    public Stream Body => BodyOverride ?? _connection.ResponseBodyStream;

    /// <summary>中间件可临时替换响应体流（如响应压缩）；请求结束后复位。</summary>
    internal Stream? BodyOverride { get; set; }

    /// <summary>响应完成前的钩子（用于结束压缩流等）；只执行一次。</summary>
    internal Func<Task>? OnCompleteAsync { get; set; }

    /// <summary>结束响应。若尚未写任何正文，会以已设的 StatusCode/Headers 写一个空响应。</summary>
    public async ValueTask CompleteAsync(CancellationToken ct = default)
    {
        if (IsCompleted) return;
        IsCompleted = true;
        Func<Task>? hook = OnCompleteAsync;
        OnCompleteAsync = null;
        if (hook is not null) await hook().ConfigureAwait(false);
        await _connection.CompleteResponseAsync(ct).ConfigureAwait(false);
    }

    /// <summary>立即中断连接，不发任何数据。用于异常兜底。</summary>
    public ValueTask AbortAsync()
    {
        IsCompleted = true;
        return _connection.AbortAsync();
    }

    internal void MarkCompleted() => IsCompleted = true;

    /// <summary>复位以便同一条 keep-alive 连接复用本对象（与 Kestrel 复用 HttpProtocol 同思路）。</summary>
    internal void Reset()
    {
        StatusCode = 200;
        Headers.Clear();
        ContentLength = null;
        IsCompleted = false;
    }

    /// <summary>写出文本响应并结束。状态码默认使用当前 <see cref="StatusCode"/>。</summary>
    public Task WriteAsync(
        string content,
        string? contentType = null,
        int? statusCode = null,
        CancellationToken ct = default)
    {
        if (statusCode is int s) StatusCode = s;
        Headers["Content-Type"] = contentType ?? Http.ContentTypes.Plain;

        string text = content ?? string.Empty;
        ContentLength = Encoding.UTF8.GetByteCount(text);
        return WriteStringCoreAsync(text, ct);
    }

    /// <summary>写出 JSON 响应并结束。调用方负责序列化。</summary>
    public Task WriteJsonAsync(string json, int? statusCode = null, CancellationToken ct = default)
        => WriteAsync(json, Http.ContentTypes.Json, statusCode, ct);

    /// <summary>写出 204 并结束。</summary>
    public Task WriteNoContentAsync()
    {
        StatusCode = 204;
        ContentLength = 0;
        return CompleteAsync().AsTask();
    }

    /// <summary>写出错误响应（纯文本）并结束。</summary>
    public Task WriteErrorAsync(int statusCode, string message, CancellationToken ct = default)
        => WriteAsync(message, Http.ContentTypes.Plain, statusCode, ct);

    /// <summary>添加或覆盖响应头。</summary>
    public void SetHeader(string name, string value) => Headers[name] = value;

    private async Task WriteStringCoreAsync(string text, CancellationToken ct)
    {
        if (text.Length > 0)
        {
            if (BodyOverride is not null)
            {
                await BodyOverride.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
            }
            else
            {
                // 热路径：直接把字符串编码送进连接的合并写缓冲，避免中间 byte[]。
                await _connection.WriteStringBodyAsync(text, ct).ConfigureAwait(false);
            }
        }
        await CompleteAsync(ct).ConfigureAwait(false);
    }
}
