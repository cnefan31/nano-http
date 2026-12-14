using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>
/// 长连接分块推送。用于 SSE、日志流、音视频分片等需要服务端持续写出的场景。
/// <para>
/// 约定：调用方负责在业务结束时关闭响应。写入方法在客户端断开时静默返回，不抛异常打断业务循环。
/// </para>
/// </summary>
public static class ChunkWriter
{
    /// <summary>写入一段文本（不设 Content-Length，HTTP/1.1 自动 chunked）。</summary>
    public static async Task WriteTextAsync(this NanoResponse response, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return;
        await response.WriteBytesAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }

    /// <summary>写入原始字节。</summary>
    public static async Task WriteBytesAsync(this NanoResponse response, byte[] data, CancellationToken ct = default)
    {
        if (data is null || data.Length == 0) return;

        try
        {
            await response.Body.WriteAsync(data, ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 客户端已断开：静默结束本次写入。
        }
    }

    /// <summary>把来源流分块转发到响应，内存占用恒定为一个 buffer。</summary>
    public static async Task WriteStreamAsync(
        this NanoResponse response,
        Stream source,
        int bufferSize = 8192,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (bufferSize <= 0) bufferSize = 8192;

        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 同上：传输中断不向上抛。
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
