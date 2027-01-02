using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>
/// SSE（Server-Sent Events）写出与断连感知帮助类（issue #1 第 3 项）。
/// <para>
/// 响应头推荐由 <see cref="StartSseAsync"/> 设置；每条事件通过 <see cref="WriteSseAsync"/> 写出。
/// 返回 <c>false</c> 表示客户端已断开（或连接被取消），调用方应立即结束推送循环，
/// 不必再生成后续数据。断连信号来自 <see cref="NanoRequest.RequestAborted"/>（由连接读泵在 EOF 时取消）。
/// </para>
/// </summary>
public static class SseWriter
{
    /// <summary>设置 SSE 必需的响应头并立即写出响应头（进入 chunked 流式模式）。</summary>
    public static Task StartSseAsync(this NanoResponse response, CancellationToken ct = default)
    {
        response.ContentType = ContentTypes.EventStream;
        response.Headers["Cache-Control"] = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        return response.Body.FlushAsync(ct);
    }

    /// <summary>
    /// 写一条 SSE 事件。字段按 RFC 8895 / HTML EventSource 规范格式化：
    /// <c>id:</c>、<c>event:</c>、<c>retry:</c>、多行 <c>data:</c>，以空行结束。
    /// <para>返回 <c>true</c> 写出成功；<c>false</c> 客户端断开。</para>
    /// </summary>
    public static async Task<bool> WriteSseAsync(
        this NanoResponse response,
        string? data = null,
        string? @event = null,
        string? id = null,
        int? retry = null,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        if (id is not null) AppendField(sb, "id", id);
        if (@event is not null) AppendField(sb, "event", @event);
        if (retry is int ms) AppendField(sb, "retry", ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (data is not null) AppendField(sb, "data", data);
        sb.Append('\n');

        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        try
        {
            await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>写一行 SSE 注释（保活心跳，如 <c>: ping\n\n</c>）。返回 false 表示客户端断开。</summary>
    public static async Task<bool> WriteSseCommentAsync(
        this NanoResponse response, string comment, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(": " + (comment ?? string.Empty) + "\n\n");
        try
        {
            await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>客户端 reconnect 时携带的 <c>Last-Event-ID</c> 头；无则为 null。</summary>
    public static string? LastEventId(this NanoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? value = request.Headers["Last-Event-ID"];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>等待客户端断开（正常断开返回；若附加 <paramref name="ct"/> 取消则抛 <see cref="OperationCanceledException"/>）。</summary>
    public static Task WaitForDisconnectAsync(this NanoRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ct.CanBeCanceled
            ? WaitWithCancellationAsync(request.RequestAborted, ct)
            : WaitForTokenAsync(request.RequestAborted);
    }

    /// <summary>注册断连回调；返回可用于注销的 <see cref="CancellationTokenRegistration"/>。</summary>
    public static CancellationTokenRegistration RegisterDisconnect(this NanoRequest request, Action callback)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callback);
        return request.RequestAborted.Register(static state => ((Action)state!)(), callback);
    }

    private static async Task WaitForTokenAsync(CancellationToken disconnect)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, disconnect).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private static async Task WaitWithCancellationAsync(CancellationToken disconnect, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(disconnect, ct);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (disconnect.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // 客户端断开，正常返回
        }
    }

    private static void AppendField(StringBuilder sb, string name, string value)
    {
        sb.Append(name).Append(':').Append(' ');
        // data 字段允许多行，每行前都要加 "data:"
        string[] lines = value.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n').Append(name).Append(": ");
            string line = lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
            sb.Append(line);
        }
        sb.Append('\n');
    }
}
