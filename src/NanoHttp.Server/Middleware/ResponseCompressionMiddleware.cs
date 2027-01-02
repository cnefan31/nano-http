using System.IO.Compression;
using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Middleware;

/// <summary>响应压缩选项（issue #1 第 4 项）。</summary>
public sealed class CompressionOptions
{
    /// <summary>低于该字节数的响应不压缩（默认 1024）。</summary>
    public int MinBytes { get; set; } = 1024;

    /// <summary>是否启用 gzip（默认 true）。</summary>
    public bool EnableGzip { get; set; } = true;

    /// <summary>是否启用 Brotli（默认 true）。</summary>
    public bool EnableBrotli { get; set; } = true;

    /// <summary>压缩级别（默认 <see cref="CompressionLevel.Fastest"/>）。</summary>
    public CompressionLevel Level { get; set; } = CompressionLevel.Fastest;

    /// <summary>自定义「是否压缩该 Content-Type」判定；为 null 用内置白名单。</summary>
    public Func<string?, bool>? ShouldCompress { get; set; }

    /// <summary>内置可压缩 MIME 白名单：文本 / JSON / JS / SVG / WASM / XML，不含图片、音视频、字体与已压缩格式。</summary>
    internal static bool IsCompressibleContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;
        ReadOnlySpan<char> mime = contentType.AsSpan();
        int semi = mime.IndexOf(';');
        if (semi >= 0) mime = mime[..semi].Trim();

        if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return true;
        return mime.Equals("application/json", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/javascript", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/x-javascript", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/rss+xml", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/atom+xml", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("application/wasm", StringComparison.OrdinalIgnoreCase)
               || mime.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase)
               || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
               || mime.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 可选响应压缩中间件：按 <c>Accept-Encoding</c> 协商 br / gzip，流式压缩，
/// 与 ETag/304、Range 的交互规则明确：
/// <list type="bullet">
/// <item>带 <c>Range</c> 的请求跳过压缩（避免破坏 206 字节区间）。</item>
/// <item>响应体小于 <see cref="CompressionOptions.MinBytes"/> 时不压缩，头不改动。</item>
/// <item>一旦压缩，移除 <c>Content-Length</c>（改 chunked）、追加 <c>Vary: Accept-Encoding</c>，
/// 并给 ETag 追加 <c>-br</c> / <c>-gzip</c> 后缀，使不同编码表示的验证器不混淆。</item>
/// </list>
/// </summary>
public static class ResponseCompressionMiddleware
{
    /// <summary>协商结果：返回 "br" / "gzip" / null。</summary>
    public static string? Negotiate(string? acceptEncoding, CompressionOptions options)
    {
        if (string.IsNullOrEmpty(acceptEncoding)) return null;

        bool br = false, gzip = false, wildcard = false;
        foreach (string raw in acceptEncoding.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries);
            string token = parts[0].Trim();
            double q = 1.0;
            for (int i = 1; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (p.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(p[2..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                {
                    q = parsed;
                }
            }
            if (q <= 0) continue;
            if (token.Equals("br", StringComparison.OrdinalIgnoreCase)
                || token.Equals("brotli", StringComparison.OrdinalIgnoreCase)) br = true;
            else if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                     || token.Equals("x-gzip", StringComparison.OrdinalIgnoreCase)) gzip = true;
            else if (token == "*") wildcard = true;
        }

        if (options.EnableBrotli && (br || (wildcard && !gzip))) return "br";
        if (options.EnableGzip && (gzip || wildcard)) return "gzip";
        return null;
    }

    public static Task<bool> InvokeAsync(NanoRequest request, NanoResponse response, CompressionOptions options)
    {
        // Range 请求不压缩：206 的 Content-Range 基于未压缩字节区间
        if (request.Headers.Contains("Range")) return Task.FromResult(true);
        if (string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(true);
        if (response.Headers.Contains("Content-Encoding")) return Task.FromResult(true);
        if (response.StatusCode == 204 || response.StatusCode == 304) return Task.FromResult(true);

        string? encoding = Negotiate(request.Headers["Accept-Encoding"], options);
        if (encoding is null) return Task.FromResult(true);

        // 朴素的预判定（content-type 尚未设置时放行，由流在切换压缩时按最终 Content-Type 判定）
        if (response.ContentLength == 0) return Task.FromResult(true);

        var body = new CompressionBodyStream(response, options, encoding);
        response.BodyOverride = body;
        response.OnCompleteAsync = body.FinishAsync;
        return Task.FromResult(true);
    }
}

/// <summary>流式压缩响应体：先缓冲 minBytes，超限则切压缩，否则原样输出。</summary>
internal sealed class CompressionBodyStream : Stream
{
    private readonly NanoResponse _response;
    private readonly Stream _inner;
    private readonly CompressionOptions _options;
    private readonly string _encoding;
    private byte[]? _buffer;
    private int _buffered;
    private Stream? _compressor;
    private bool _finished;

    public CompressionBodyStream(NanoResponse response, CompressionOptions options, string encoding)
    {
        _response = response;
        _inner = response.Body;   // 在设置 BodyOverride 之前取原始流
        _options = options;
        _encoding = encoding;
        _buffer = new byte[Math.Max(256, Math.Min(options.MinBytes, 64 * 1024))];
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        if (buffer.IsEmpty) return;

        if (_compressor is not null)
        {
            await _compressor.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        int threshold = Math.Max(1, _options.MinBytes);
        if (_buffered + buffer.Length <= threshold && _buffered + buffer.Length <= _buffer!.Length)
        {
            buffer.Span.CopyTo(_buffer.AsSpan(_buffered));
            _buffered += buffer.Length;
            return;
        }

        // 达到阈值：检查最终 Content-Type 与状态码是否允许压缩
        string? contentType = _response.Headers["Content-Type"];
        bool allow = _options.ShouldCompress is not null
            ? _options.ShouldCompress(contentType)
            : CompressionOptions.IsCompressibleContentType(contentType);
        allow &= _response.StatusCode != 204 && _response.StatusCode != 304
                 && !_response.Headers.Contains("Content-Range")
                 && !_response.Headers.Contains("Content-Encoding");

        if (!allow)
        {
            // 纯透传：缓冲 + 本次 + 后续直接写原始响应体
            _compressor = new PassthroughStream(_inner);
        }
        else
        {
            PrepareCompressedHeaders();
            _compressor = _encoding == "br"
                ? new BrotliStream(_inner, _options.Level, leaveOpen: true)
                : new GZipStream(_inner, _options.Level, leaveOpen: true);
        }

        if (_buffered > 0)
        {
            await _compressor.WriteAsync(_buffer!.AsMemory(0, _buffered), cancellationToken).ConfigureAwait(false);
            _buffered = 0;
            _buffer = null;
        }
        await _compressor.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    private void PrepareCompressedHeaders()
    {
        // ContentLength 属性（而非仅头集合）决定定长/chunked，必须一并清空
        _response.Headers.Remove("Content-Length");
        _response.ContentLength = null;
        _response.Headers["Content-Encoding"] = _encoding;

        string? vary = _response.Headers["Vary"];
        if (string.IsNullOrEmpty(vary)) _response.Headers["Vary"] = "Accept-Encoding";
        else if (!vary.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
        {
            _response.Headers["Vary"] = vary + ", Accept-Encoding";
        }

        // 不同 content-coding 的表示要有不同验证器，避免 304 混淆
        string? etag = _response.Headers["ETag"];
        if (!string.IsNullOrEmpty(etag))
        {
            int close = etag.LastIndexOf('"');
            if (close > 0) _response.Headers["ETag"] = etag[..close] + "-" + _encoding + '"';
            else _response.Headers["ETag"] = "\"" + etag + "-" + _encoding + "\"";
        }
    }

    /// <summary>响应结束前调用，冲刷压缩尾块或写出缓冲。</summary>
    public async Task FinishAsync()
    {
        if (_finished) return;
        _finished = true;
        if (_compressor is not null)
        {
            await _compressor.DisposeAsync().ConfigureAwait(false);
            return;
        }
        if (_buffered > 0)
        {
            await _inner.WriteAsync(_buffer!.AsMemory(0, _buffered)).ConfigureAwait(false);
            _buffered = 0;
        }
    }

    protected override void Dispose(bool disposing)
    {
        _finished = true;
        base.Dispose(disposing);
    }
}

/// <summary>透传包装：把缓冲和后续写入直接转到原始响应体。</summary>
internal sealed class PassthroughStream(Stream inner) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.WriteAsync(buffer, cancellationToken);
}
