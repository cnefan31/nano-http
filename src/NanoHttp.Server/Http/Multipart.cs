using System.Buffers;
using System.Globalization;
using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>multipart/form-data 解析限额。</summary>
public sealed class NanoMultipartOptions
{
    /// <summary>单个 part 的最大字节数（默认 64 MB）。</summary>
    public long MaxPartSize { get; set; } = 64L * 1024 * 1024;

    /// <summary>最多 part 数（默认 64）。</summary>
    public int MaxParts { get; set; } = 64;

    /// <summary>整个 multipart 请求体允许读取的最大字节数（默认 128 MB）。</summary>
    public long MaxTotalSize { get; set; } = 128L * 1024 * 1024;

    /// <summary>单个 part 头部最大字节数（默认 16 KB）。</summary>
    public int MaxHeaderBytes { get; set; } = 16 * 1024;

    /// <summary>boundary 最大长度（RFC 2046 上限 70）。</summary>
    public int MaxBoundaryLength { get; set; } = 70;
}

/// <summary>一个 multipart part（字段或文件）。</summary>
public sealed class NanoMultipartPart
{
    private readonly Stream _stream;

    internal NanoMultipartPart(string name, string? fileName, string? contentType, Stream stream)
    {
        Name = name;
        FileName = fileName;
        ContentType = contentType;
        _stream = stream;
    }

    /// <summary>表单字段名（<c>Content-Disposition.name</c>）。</summary>
    public string Name { get; }

    /// <summary>文件名；普通字段为 null。</summary>
    public string? FileName { get; }

    /// <summary>part 的 Content-Type；缺省 null。</summary>
    public string? ContentType { get; }

    /// <summary>是否文件部分（带 <c>filename</c> 参数）。</summary>
    public bool IsFile => FileName is not null;

    /// <summary>流式读取 part 内容；读到本 part 的分隔符即结束，绝不会越过边界污染下一个 part。</summary>
    public Stream InputStream => _stream;

    /// <summary>把 part 内容读成 UTF-8 字符串（适用于普通字段，大文件请用 <see cref="InputStream"/>）。</summary>
    public async ValueTask<string> ReadAsStringAsync(CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await _stream.CopyToAsync(ms, 81920, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>把 part 内容复制到目标流（零反射，恒定内存）。</summary>
    public Task CopyToAsync(Stream destination, CancellationToken ct = default)
        => _stream.CopyToAsync(destination, 81920, ct);
}

/// <summary>
/// 流式 multipart/form-data 解析器。按需逐个产出 part，不把整个请求体读进内存。
/// <para>
/// 限额由 <see cref="NanoMultipartOptions"/> 控制，超限抛 <see cref="InvalidDataException"/>；
/// 业务层可捕获并回 413。boundary 按 RFC 2046 校验，畸形输入不会越界读或死循环。
/// </para>
/// </summary>
public sealed class NanoMultipartForm : IAsyncDisposable
{
    private readonly MultipartScanner _scanner;
    private readonly NanoMultipartOptions _options;
    private bool _disposed;

    internal NanoMultipartForm(Stream input, string boundary, NanoMultipartOptions options)
    {
        _options = options;
        _scanner = new MultipartScanner(input, boundary, options);
    }

    /// <summary>顺序读取所有 part。调用方必须完整读完当前 part 的 <see cref="NanoMultipartPart.InputStream"/>
    /// 再迭代下一个（未读完的部分会被自动排空以保证边界对齐）。</summary>
    public async IAsyncEnumerable<NanoMultipartPart> ReadPartsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int count = 0;
        while (true)
        {
            if (++count > _options.MaxParts)
            {
                throw new InvalidDataException($"multipart part 数超过上限 {_options.MaxParts}");
            }

            MultipartPartHeader? header = await _scanner.ReadNextPartHeaderAsync(ct).ConfigureAwait(false);
            if (header is null) yield break;

            var partStream = new PartStream(_scanner, ct);
            var h = header.Value;
            yield return new NanoMultipartPart(h.Name, h.FileName, h.ContentType, partStream);

            // 若调用方没有把本 part 读到底，自动排空到分隔符，保证下一次迭代边界对齐。
            await partStream.DrainAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _scanner.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>解析 multipart 的扩展入口。</summary>
public static class MultipartRequestExtensions
{
    /// <summary>
    /// 从 <c>Content-Type: multipart/form-data; boundary=...</c> 创建流式解析器。
    /// 非 multipart 类型抛 <see cref="InvalidDataException"/>；缺少/非法 boundary 同样抛。
    /// </summary>
    public static NanoMultipartForm ParseMultipart(this NanoRequest request, NanoMultipartOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        options ??= new NanoMultipartOptions();

        string? contentType = request.ContentType;
        if (contentType is null ||
            !contentType.StartsWith(ContentTypes.MultipartFormData, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("请求不是 multipart/form-data");
        }

        string? boundary = ExtractBoundary(contentType);
        if (boundary is null || !IsValidBoundary(boundary, options.MaxBoundaryLength))
        {
            throw new InvalidDataException("multipart boundary 缺失或非法");
        }

        return new NanoMultipartForm(request.InputStream, boundary, options);
    }

    /// <summary>从 Content-Type 中提取 boundary 参数（支持带引号与大小写不敏感）。</summary>
    public static string? ExtractBoundary(string contentType)
    {
        ReadOnlySpan<char> span = contentType.AsSpan();
        int semi = span.IndexOf(';');
        if (semi < 0) return null;
        span = span[(semi + 1)..];

        while (!span.IsEmpty)
        {
            // 跳过空白与分号
            int start = 0;
            while (start < span.Length && (span[start] == ' ' || span[start] == '\t' || span[start] == ';')) start++;
            span = span[start..];
            if (span.IsEmpty) break;

            int eq = span.IndexOf('=');
            if (eq < 0) break;
            ReadOnlySpan<char> key = span[..eq].Trim();
            ReadOnlySpan<char> rest = span[(eq + 1)..].TrimStart();

            string? value;
            if (!rest.IsEmpty && rest[0] == '"')
            {
                int close = rest[1..].IndexOf('"');
                if (close < 0) return null;
                value = rest[1..(close + 1)].ToString();
                span = rest[(close + 2)..];
            }
            else
            {
                int nextSemi = rest.IndexOf(';');
                ReadOnlySpan<char> raw = nextSemi < 0 ? rest : rest[..nextSemi];
                value = raw.Trim().ToString();
                span = nextSemi < 0 ? ReadOnlySpan<char>.Empty : rest[(nextSemi + 1)..];
            }

            if (key.Equals("boundary".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }
        return null;
    }

    /// <summary>RFC 2046 §5.1.1 boundary 校验：1–70 个 bchars，末尾不得为空格。</summary>
    internal static bool IsValidBoundary(string boundary, int maxLength)
    {
        if (boundary.Length == 0 || boundary.Length > maxLength || maxLength > 70) return false;
        if (boundary[^1] == ' ') return false;
        foreach (char c in boundary)
        {
            bool ok = c is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
                      or '\'' or '(' or ')' or '+' or '_' or ',' or '-' or '.' or '/' or ':' or '=' or '?' or ' ';
            if (!ok) return false;
        }
        return true;
    }
}

internal readonly struct MultipartPartHeader
{
    public required string Name { get; init; }
    public string? FileName { get; init; }
    public string? ContentType { get; init; }
}

/// <summary>
/// 流式扫描器：在输入流上按 <c>--boundary</c> 切分，保留 overlap 以处理跨读块的边界，
/// 同时累计总字节数 enforcing <see cref="NanoMultipartOptions.MaxTotalSize"/>。
/// </summary>
internal sealed class MultipartScanner : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly byte[] _firstDelimiter;   // "--boundary"
    private readonly byte[] _delimiter;        // "\r\n--boundary"
    private readonly NanoMultipartOptions _options;
    private byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;
    private bool _eof;
    private long _totalRead;
    private bool _started;

    public long PartLimit => _options.MaxPartSize;

    public MultipartScanner(Stream input, string boundary, NanoMultipartOptions options)
    {
        _input = input;
        _options = options;
        _firstDelimiter = Encoding.ASCII.GetBytes("--" + boundary);
        _delimiter = Encoding.ASCII.GetBytes("\r\n--" + boundary);
    }

    /// <summary>读取下一个 part 头；返回 null 表示遇到 "--" 结束符。</summary>
    public async ValueTask<MultipartPartHeader?> ReadNextPartHeaderAsync(CancellationToken ct)
    {
        if (!_started)
        {
            _started = true;
            // 首行必须是 "--boundary"（允许前置 CRLF 容错？RFC 不允许，直接要求首分隔符）
            int token = await EnsureAsync(_firstDelimiter.Length + 2, ct).ConfigureAwait(false);
            if (token < _firstDelimiter.Length ||
                !_buffer.AsSpan(_start, _firstDelimiter.Length).SequenceEqual(_firstDelimiter))
            {
                throw new InvalidDataException("multipart 缺少起始 boundary");
            }
            _start += _firstDelimiter.Length;
            if (!await IsTerminatorOrNewLineAsync(ct).ConfigureAwait(false)) return null;
        }
        else
        {
            // 上一个 part 结束时 _start 已指向 --boundary 之后，检查是否 "--" 或 "\r\n"
            if (!await IsTerminatorOrNewLineAsync(ct).ConfigureAwait(false)) return null;
        }

        // 读取头部直到 "\r\n\r\n"
        while (true)
        {
            int available = _end - _start;
            if (available > _options.MaxHeaderBytes)
            {
                throw new InvalidDataException($"multipart part 头超过上限 {_options.MaxHeaderBytes}");
            }

            int end = _buffer.AsSpan(_start, available).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                string text = Encoding.UTF8.GetString(_buffer, _start, end);
                _start += end + 4;
                return ParsePartHeader(text);
            }
            if (_eof) throw new InvalidDataException("multipart part 头未闭合");

            await FillAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>判断当前 boundary 后是 "--"（终止）还是 "\r\n"（下一 part）。</summary>
    private async ValueTask<bool> IsTerminatorOrNewLineAsync(CancellationToken ct)
    {
        await EnsureAsync(2, ct).ConfigureAwait(false);
        if (_end - _start >= 2 && _buffer[_start] == (byte)'-' && _buffer[_start + 1] == (byte)'-')
        {
            return false;
        }
        if (_end - _start >= 2 && _buffer[_start] == (byte)'\r' && _buffer[_start + 1] == (byte)'\n')
        {
            _start += 2;
            return true;
        }
        throw new InvalidDataException("multipart boundary 后既不是 '--' 也不是 CRLF");
    }

    private static MultipartPartHeader ParsePartHeader(string headerText)
    {
        string? name = null;
        string? fileName = null;
        string? contentType = null;

        foreach (string rawLine in headerText.Split("\r\n", StringSplitOptions.None))
        {
            if (rawLine.Length == 0) continue;
            if (rawLine[0] is ' ' or '\t') continue; // 折叠行：本解析器不关注扩展头

            int colon = rawLine.IndexOf(':');
            if (colon <= 0) throw new InvalidDataException("multipart part 头格式错误");
            string key = rawLine[..colon].Trim();
            string value = rawLine[(colon + 1)..].Trim();

            if (key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                if (!value.StartsWith("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("multipart part 必须是 form-data 类型");
                }
                (name, fileName) = ParseDispositionParameters(value["form-data".Length..]);
            }
            else if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = value;
            }
        }

        if (string.IsNullOrEmpty(name)) throw new InvalidDataException("multipart part 缺少 name 参数");
        return new MultipartPartHeader { Name = name, FileName = fileName, ContentType = contentType };
    }

    private static (string? Name, string? FileName) ParseDispositionParameters(string rest)
    {
        string? name = null;
        string? fileName = null;
        int i = 0;
        while (i < rest.Length)
        {
            while (i < rest.Length && (rest[i] == ';' || rest[i] == ' ' || rest[i] == '\t')) i++;
            if (i >= rest.Length) break;

            int eq = rest.IndexOf('=', i);
            if (eq < 0) break;
            string key = rest[i..eq].Trim();
            i = eq + 1;

            string value;
            if (i < rest.Length && rest[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < rest.Length)
                {
                    char c = rest[i++];
                    if (c == '\\' && i < rest.Length)
                    {
                        sb.Append(rest[i++]);
                        continue;
                    }
                    if (c == '"') { closed = true; break; }
                    sb.Append(c);
                }
                if (!closed) throw new InvalidDataException("multipart 参数引号未闭合");
                value = sb.ToString();
            }
            else
            {
                int semi = rest.IndexOf(';', i);
                value = (semi < 0 ? rest[i..] : rest[i..semi]).Trim();
                i = semi < 0 ? rest.Length : semi;
            }

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) name = value;
            else if (key.Equals("filename", StringComparison.OrdinalIgnoreCase)) fileName = value;
        }
        return (name, fileName);
    }

    /// <summary>
    /// 从当前 part 的数据区读出一段字节；返回 0 表示已到达合法结束分隔符
    /// （"\r\n--boundary" 后必须紧跟 "\r\n" 或 "--"，否则按普通数据处理）。
    /// </summary>
    public async ValueTask<int> ReadPartAsync(Memory<byte> destination, CancellationToken ct)
    {
        if (destination.Length == 0) return 0;

        while (true)
        {
            await EnsureAsync(Math.Min(_delimiter.Length, _buffer.Length), ct).ConfigureAwait(false);

            int sep = FindValidDelimiter(_start);
            if (sep == -2)
            {
                // 候选分隔符尾部跨缓冲边界，需再读
                await FillAsync(ct).ConfigureAwait(false);
                continue;
            }
            if (sep >= 0)
            {
                int take = Math.Min(destination.Length, sep);
                if (take > 0)
                {
                    _buffer.AsSpan(_start, take).CopyTo(destination.Span);
                    _start += take;
                }
                return take;
            }

            // 没有合法分隔符：只输出确认不属于任何候选分隔符的前缀，
            // 保留末尾 delimiter.Length - 1 字节 + 候选长度，避免跨读块切断。
            int keep = Math.Max(_delimiter.Length - 1, LastCandidateOffset(_start));
            int safe = _eof ? _end - _start : Math.Max(0, (_end - _start) - keep);
            int count = Math.Min(destination.Length, safe);
            if (count > 0)
            {
                _buffer.AsSpan(_start, count).CopyTo(destination.Span);
                _start += count;
                return count;
            }
            if (_eof) return 0;

            await FillAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 查找从 from 起的第一个合法结束分隔符。
    /// 返回 -1 未找到；-2 表示找到候选但尾部不足待读；>=0 为相对 from 的偏移。
    /// </summary>
    private int FindValidDelimiter(int from)
    {
        ReadOnlySpan<byte> span = _buffer.AsSpan(from, _end - from);
        int searchFrom = 0;
        while (true)
        {
            int idx = span[searchFrom..].IndexOf(_delimiter);
            if (idx < 0) return -1;
            int abs = searchFrom + idx;
            int after = abs + _delimiter.Length;
            if (span.Length - after < 2)
            {
                return _eof ? -1 : -2;
            }
            byte c1 = span[after];
            byte c2 = span[after + 1];
            if ((c1 == (byte)'-' && c2 == (byte)'-') || (c1 == (byte)'\r' && c2 == (byte)'\n'))
            {
                return abs;
            }
            // 假分隔符（如 "\r\n--Bnd123-not-a-boundary"）：跳过继续找
            searchFrom = abs + 1;
        }
    }

    /// <summary>最后一个 "\r\n--boundary" 候选的起始偏移（相对 from），用于保留待判定字节。</summary>
    private int LastCandidateOffset(int from)
    {
        ReadOnlySpan<byte> span = _buffer.AsSpan(from, _end - from);
        int last = -1;
        int pos = 0;
        while (true)
        {
            int idx = span[pos..].IndexOf(_delimiter);
            if (idx < 0) break;
            int abs = pos + idx;
            last = abs;
            pos = abs + 1;
        }
        return last < 0 ? 0 : last;
    }

    /// <summary>到达 part 结束分隔符时调用：消费掉 "\r\n--boundary"，使 _start 指向终止符或下一 CRLF。</summary>
    public void ConsumePartDelimiter()
    {
        if (FindValidDelimiter(_start) != 0)
        {
            throw new InvalidDataException("multipart part 未以合法 boundary 结束");
        }
        _start += _delimiter.Length;
    }

    private async ValueTask<int> EnsureAsync(int needed, CancellationToken ct)
    {
        if (needed > _buffer.Length)
        {
            int newSize = Math.Max(needed, _buffer.Length * 2);
            Array.Resize(ref _buffer, newSize);
        }
        while (_end - _start < needed && !_eof)
        {
            await FillAsync(ct).ConfigureAwait(false);
        }
        return _end - _start;
    }

    private async ValueTask FillAsync(CancellationToken ct)
    {
        if (_eof) return;

        // 压缩未消费字节到缓冲前部
        int leftover = _end - _start;
        if (leftover > 0 && _start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, leftover);
        }
        _start = 0;
        _end = leftover;

        if (_end >= _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }

        int read = await _input.ReadAsync(_buffer.AsMemory(_end, _buffer.Length - _end), ct).ConfigureAwait(false);
        if (read == 0) { _eof = true; return; }
        _end += read;
        _totalRead += read;
        if (_totalRead > _options.MaxTotalSize)
        {
            throw new InvalidDataException($"multipart 请求体超过上限 {_options.MaxTotalSize} 字节");
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>单个 part 的只读流：把读取限制在结束 boundary 之前，并强制 part 字节上限。</summary>
internal sealed class PartStream : Stream
{
    private readonly MultipartScanner _scanner;
    private readonly CancellationToken _ct;
    private readonly long _partLimit;
    private long _partRead;
    private bool _ended;

    public PartStream(MultipartScanner scanner, CancellationToken ct)
    {
        _scanner = scanner;
        _ct = ct;
        _partLimit = scanner.PartLimit;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_ended, this);
        CancellationTokenSource? linkedCts = _ct.CanBeCanceled && ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_ct, ct)
            : null;
        CancellationToken linked = linkedCts?.Token ?? (_ct.CanBeCanceled ? _ct : ct);
        try
        {
            int n = await _scanner.ReadPartAsync(buffer, linked).ConfigureAwait(false);
            if (n == 0)
            {
                _scanner.ConsumePartDelimiter();
                _ended = true;
                return 0;
            }

            _partRead += n;
            if (_partRead > _partLimit)
            {
                throw new InvalidDataException($"multipart part 超过上限 {_partLimit} 字节");
            }
            return n;
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    public async Task DrainAsync(CancellationToken ct)
    {
        if (_ended) return;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (await ReadAsync(scratch, ct).ConfigureAwait(false) > 0) { }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    protected override void Dispose(bool disposing)
    {
        _ended = true;
        base.Dispose(disposing);
    }
}
