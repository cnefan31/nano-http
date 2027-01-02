using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using NanoHttp.Http;
using NanoHttp.Parsing;

namespace NanoHttp.Internal;

/// <summary>
/// 单条连接的完整生命周期：读泵 → 解析 → 调用处理器 → 写响应 → keep-alive 循环。
/// <para>
/// 设计要点：
/// ① 用 <see cref="Pipe"/> 承接 socket 读数，解析器是 Kestrel 的增量
///   <see cref="HttpParser{TRequestHandler}"/>，可跨 ReadResult 续解析；
/// ② 请求体由独立的解码泵（<see cref="RequestBody"/>）按 Content-Length / chunked 解帧，
///   上层拿到的是普通 <see cref="Stream"/>；
/// ③ 响应首写后才定帧（定长 / chunked / 连接关闭界定），与 HttpListener 行为一致；
/// ④ keep-alive 判定对齐 RFC 9112：HTTP/1.1 默认开，显式 close 关，1.0 需显式 keep-alive。
/// </para>
/// </summary>
internal sealed class NanoConnection
{
    private const byte ByteCR = (byte)'\r';
    private const byte ByteLF = (byte)'\n';

    private static readonly byte[] ContinueResponseBytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
    private static readonly byte[] ChunkTerminator = Encoding.ASCII.GetBytes("0\r\n\r\n");

    private readonly Socket _socket;
    private readonly Stream _stream;
    private readonly NanoHttpOptions _options;
    private readonly NanoHttpLimits _limits;
    private readonly ILogger _logger;
    private readonly NanoHttpServer _server;
    private readonly CancellationTokenSource _connectionCts;
    private readonly CancellationToken _connectionCt;

    private readonly Pipe _inputPipe = new(new PipeOptions(
        pauseWriterThreshold: 128 * 1024,
        resumeWriterThreshold: 64 * 1024,
        minimumSegmentSize: 4096,
        useSynchronizationContext: false));

    private readonly HttpParser<NanoHttp1ParsingHandler> _parser = new();
    private readonly RequestParseState _parseState = new();
    private readonly string?[] _previousHeaderValues = new string?[KnownHeaderNames.Names.Length];
    private readonly NanoHeaderCollection _requestHeaders = new();
    private readonly NanoHttp1ParsingHandler _handler;
    private readonly ArrayBufferWriter<byte> _headBuffer = new(1024);
    private readonly DateHeaderCache _dateCache;

    private Task? _readLoopTask;
    private Task? _outputPumpTask;

    // 读超时：每连接复用同一个 CTS 与 Timer。
    // 早期实现每个请求 new 一个 linked CTS 再 CancelAfter——实测每请求
    // 128 B(CTS) + 116 B(TimerQueueTimer) + 48 B(Registration)，是全链路最大单项分配。
    private readonly CancellationTokenSource _readCts = new();
    private readonly Timer _readTimeoutTimer;

    // 读超时截止时刻（TickCount64；long.MaxValue 表示未挂表）。
    // 用来忽略「已撤销但仍被排入队列」的定时器回调：否则旧回调会取消下一请求的读。
    private long _readDeadlineTicks = long.MaxValue;

    private NanoRequest? _request;
    private NanoResponse? _response;
    private RequestBody? _requestBody;

    // keep-alive 连接内复用：每连接各一份，请求间 Reset。
    // 注意：只在本次请求处理期间有效，缓存引用到下次请求会读到旧数据。
    private NanoRequest? _reusableRequest;
    private NanoResponse? _reusableResponse;

    private bool _hasStartLine;
    private bool _responseStarted;
    private bool _responseCompleted;
    private bool _suppressBody;
    private bool _chunkedResponse;
    private bool _closeDelimited;
    private long _responseBytesWritten;
    private bool _closeAfterResponse;
    private bool _requestKeepAlive = true;
    private bool _upgraded;
    private bool _continueSent;
    private bool _headPending;
    private int _requestCount;
    private bool _connectionClosed;

    /// <summary>头与首段响应体合并发送的体量上限：超过就分开写，避免缓冲过大。</summary>
    private const int HeadCoalesceLimit = 64 * 1024;

    public NanoConnection(Socket socket, Stream stream, NanoHttpServer server, NanoHttpOptions options, ILogger logger, DateHeaderCache dateCache, CancellationToken serverCt)
    {
        _socket = socket;
        _stream = stream;
        _server = server;
        _options = options;
        _limits = options.Limits;
        _logger = logger;
        _dateCache = dateCache;
        _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        _connectionCt = _connectionCts.Token;
        _parseState.AllowFragmentInRequestTarget = options.AllowFragmentInRequestTarget
            || AppContext.TryGetSwitch("Microsoft.AspNetCore.Server.Kestrel.AllowFragmentInRequestTarget", out bool allowFragment) && allowFragment;
        _handler = new NanoHttp1ParsingHandler(_parseState, _requestHeaders, _limits, validateHost: true, _previousHeaderValues);
        _readTimeoutTimer = new Timer(static state => ((NanoConnection)state!).OnReadTimeout(), this, Timeout.Infinite, Timeout.Infinite);

        EndPoint? remote = null;
        try { remote = socket.RemoteEndPoint; } catch (SocketException) { }
        RemoteEndPoint = remote as IPEndPoint;

        EndPoint? local = null;
        try { local = socket.LocalEndPoint; } catch (SocketException) { }
        LocalEndPoint = local as IPEndPoint;
    }

    public IPEndPoint? RemoteEndPoint { get; }
    public IPEndPoint? LocalEndPoint { get; }
    public bool IsHttps { get; init; }
    public bool ResponseStarted => _responseStarted;

    /// <summary>运行连接循环，直至关闭。</summary>
    public async Task RunAsync()
    {
        _readLoopTask = ReadLoopAsync();

        try
        {
            while (!_connectionCt.IsCancellationRequested)
            {
                bool keepAlive;
                try
                {
                    keepAlive = await ProcessRequestAsync().ConfigureAwait(false);
                }
                catch (NanoBadRequestException ex)
                {
                    NanoLogging.RequestRejected(_logger, ex.StatusCode, ex.Reason.ToString(), ex.Message);
                    await WriteSimpleErrorAsync(ex.StatusCode, ex.Message).ConfigureAwait(false);
                    break;
                }

                if (!keepAlive) break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // 客户端断开 / 被取消：正常终止。
        }
        catch (Exception ex)
        {
            NanoLogging.ConnectionError(_logger, ex);
        }
        finally
        {
            await CleanupAsync().ConfigureAwait(false);
        }
    }

    /// <summary>外部请求关闭（优雅停机/超时）。</summary>
    public void Close()
    {
        _connectionClosed = true;
        Volatile.Write(ref _readDeadlineTicks, long.MaxValue);
        try { _connectionCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _readCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _socket.Shutdown(SocketShutdown.Both); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        try { _socket.Close(); } catch (ObjectDisposedException) { }
    }

    /// <summary>连接是否空闲（无在途请求），用于优雅停机判断。</summary>
    public bool IsIdle => _request is null;

    // ---------------- 读泵 ----------------

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                Memory<byte> memory = _inputPipe.Writer.GetMemory(_limits.ReadBufferSize);
                int read = await _stream.ReadAsync(memory, _connectionCt).ConfigureAwait(false);
                if (read == 0) break;

                _inputPipe.Writer.Advance(read);
                FlushResult flush = await _inputPipe.Writer.FlushAsync(_connectionCt).ConfigureAwait(false);
                if (flush.IsCompleted) break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            NanoLogging.ConnectionError(_logger, ex);
        }
        finally
        {
            _inputPipe.Writer.Complete();
            // 读泵结束（对端关闭/半关或连接异常）意味着客户端不再发送任何字节。
            // 必须取消连接令牌，让 SSE / 流式转发等长时处理器通过 RequestAborted
            // 立即感知断连，而不是继续生成数据直到下一次写失败。
            try { _connectionCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    // ---------------- 请求处理 ----------------

    // Kestrel 同款手法（dotnet/aspnetcore#34645）：池化 async 状态机盒，
    // 省掉每次 await 挂起时 new 出来的状态机（实测 ~260 B/req，本轮最大单项）。
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> ProcessRequestAsync()
    {
        // 上一请求的响应状态不能留到本请求的「解析阶段」：_responseStarted 若残留为 true，
        // 本请求头解析抛 NanoBadRequestException 时 WriteSimpleErrorAsync 会因
        // _responseStarted==true 直接 return，客户端收不到 400 只看到连接关闭（EOF）。
        _responseStarted = false;
        _responseCompleted = false;
        _hasStartLine = false;
        _parseState.Reset();
        _requestHeaders.Clear();
        _requestBody = null;

        // 首个请求用 RequestHeadersTimeout；复用连接空闲用 KeepAliveTimeout（Kestrel 同语义）。
        long now = Environment.TickCount64;
        long keepAliveBudget = _requestCount == 0
            ? (long)_limits.RequestHeadersTimeout.TotalMilliseconds
            : (long)_limits.KeepAliveTimeout.TotalMilliseconds;
        long deadline = now + keepAliveBudget;
        bool sawFirstByte = false;

        bool headDone = false;
        int remainingHeaderBytes = _limits.MaxRequestHeadersTotalSize + 2;

        // 每连接复用一个 CTS：先复位，再按 deadline 挂 Timer。
        if (!_readCts.TryReset()) { _readTimeoutTimer.Dispose(); return false; }
        CancellationToken readToken = _readCts.Token;

        while (!headDone)
        {
            long waitMs = Math.Max(1, deadline - Environment.TickCount64);
            TimeSpan wait = TimeSpan.FromMilliseconds(waitMs);
            ReadResult result;
            Volatile.Write(ref _readDeadlineTicks, Environment.TickCount64 + waitMs);
            _readTimeoutTimer.Change(wait, Timeout.InfiniteTimeSpan);
            try
            {
                result = await _inputPipe.Reader.ReadAsync(readToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _readDeadlineTicks, long.MaxValue);
                _readTimeoutTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (_connectionCt.IsCancellationRequested || _connectionClosed) throw;
                if (!sawFirstByte && _requestCount > 0)
                {
                    // keep-alive 空闲超时：静默关闭。
                    return false;
                }
                throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.RequestHeadersTimeout);
            }

            var reader = new SequenceReader<byte>(result.Buffer);
            try
            {
                if (!sawFirstByte)
                {
                    sawFirstByte = true;
                    deadline = Environment.TickCount64 + (long)_limits.RequestHeadersTimeout.TotalMilliseconds;
                }

                if (!_hasStartLine)
                {
                    if (reader.TryPeek(out byte first) && (first == ByteCR || first == ByteLF))
                    {
                        reader.AdvancePastAny(ByteCR, ByteLF);
                    }

                    if (reader.Remaining > 0)
                    {
                        if (reader.Remaining >= _limits.MaxRequestLineSize)
                        {
                            ReadOnlySequence<byte> trimmed = result.Buffer.Slice(reader.Position, _limits.MaxRequestLineSize);
                            var trimmedReader = new SequenceReader<byte>(trimmed);
                            if (!_parser.ParseRequestLine(_handler, ref trimmedReader))
                            {
                                throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.RequestLineTooLong);
                            }
                            reader.Advance(trimmedReader.Consumed);
                            _hasStartLine = true;
                        }
                        else if (_parser.ParseRequestLine(_handler, ref reader))
                        {
                            _hasStartLine = true;
                        }
                    }
                }

                if (_hasStartLine)
                {
                    if (reader.Remaining > remainingHeaderBytes)
                    {
                        ReadOnlySequence<byte> trimmed = result.Buffer.Slice(reader.Position, Math.Min(reader.Remaining, remainingHeaderBytes));
                        var trimmedReader = new SequenceReader<byte>(trimmed);
                        try
                        {
                            if (!_parser.ParseHeaders(_handler, ref trimmedReader))
                            {
                                throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.HeadersExceedMaxTotalSize);
                            }
                            headDone = true;
                            reader.Advance(trimmedReader.Consumed);
                        }
                        finally
                        {
                            remainingHeaderBytes -= (int)trimmedReader.Consumed;
                        }
                    }
                    else
                    {
                        long before = reader.Consumed;
                        headDone = _parser.ParseHeaders(_handler, ref reader);
                        remainingHeaderBytes -= (int)(reader.Consumed - before);
                    }
                }
            }
            finally
            {
                _inputPipe.Reader.AdvanceTo(reader.Position, headDone ? reader.Position : result.Buffer.End);
            }

            if (!headDone)
            {
                if (result.IsCompleted)
                {
                    // 对方已关闭连接：未发任何数据视为正常关闭，否则是畸形请求。
                    if (!sawFirstByte || (_requestCount == 0 && !_hasStartLine && result.Buffer.IsEmpty))
                    {
                        return false;
                    }
                    throw NanoBadRequestExceptionFactory.GetException(
                        _hasStartLine ? RequestRejectionReason.MalformedRequestInvalidHeaders : RequestRejectionReason.InvalidRequestLine);
                }

                if (sawFirstByte && _requestCount > 0 && !_hasStartLine && result.Buffer.IsEmpty)
                {
                    return false;
                }
            }
        }

        // 请求头读完：撤掉读超时定时器，后续由请求体超时与连接取消负责。
        Volatile.Write(ref _readDeadlineTicks, long.MaxValue);
        _readTimeoutTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        _requestCount++;
        return await DispatchRequestAsync().ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> DispatchRequestAsync()
    {
        _responseStarted = false;
        _responseCompleted = false;
        _suppressBody = false;
        _chunkedResponse = false;
        _closeDelimited = false;
        _responseBytesWritten = 0;
        _continueSent = false;

        // keep-alive 默认：1.1 开，1.0 关；再按 Connection 头调整。
        bool keepAlive = _parseState.Version != HttpVersion.Http10;
        string? connectionHeader = _requestHeaders["Connection"];
        if (!string.IsNullOrEmpty(connectionHeader))
        {
            if (connectionHeader.Contains("close", StringComparison.OrdinalIgnoreCase)) keepAlive = false;
            else if (connectionHeader.Contains("keep-alive", StringComparison.OrdinalIgnoreCase)) keepAlive = true;
        }
        if (_server.IsStopping) keepAlive = false;

        // 上游 PR #66671（v10.0.14，RFC 9112 §6.1）：同时带 Transfer-Encoding 和 Content-Length
        // 的请求即使以 TE 为准正常处理，响应后也必须关闭连接（可设 AppContext 开关兼容旧行为）。
        if (_parseState.HadBothContentLengthAndTransferEncoding
            && !_options.AllowKeepAliveAfterClTe
            && !(AppContext.TryGetSwitch("Microsoft.AspNetCore.Server.Kestrel.AllowKeepAliveAfterCLTE", out bool allowClTeKeepAlive) && allowClTeKeepAlive))
        {
            keepAlive = false;
        }

        // 记下来供响应头使用：客户端要求 close 时必须回 Connection: close，
        // 否则客户端会以为连接可复用，而我们随即关闭——表现为对端复用旧连接失败。
        _requestKeepAlive = keepAlive;

        // 请求体判定（等价 Http1MessageBody.For 的决策，但 HTTP/1-only、无升级体分支）。
        RequestBody? body = null;
        if (_parseState.HasTransferEncoding && _parseState.TransferEncodingChunked)
        {
            body = new RequestBody(_inputPipe.Reader, -1, chunked: true, _connectionCt, _limits, EnsureContinueSentAsync);
        }
        else if (_parseState.ContentLength > 0)
        {
            if (_parseState.ContentLength > _limits.MaxRequestBodySize)
            {
                throw NanoBadRequestExceptionFactory.GetException(
                    RequestRejectionReason.RequestBodyTooLarge,
                    _limits.MaxRequestBodySize.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            body = new RequestBody(_inputPipe.Reader, _parseState.ContentLength, chunked: false, _connectionCt, _limits, EnsureContinueSentAsync);
        }

        _requestBody = body;

        NanoRequest request = _reusableRequest ??= new NanoRequest(this);
        request.Reset();
        request.Method = _parseState.Method;
        request.Target = _parseState.Target;
        request.Path = _parseState.Path;
        request.QueryString = _parseState.QueryString;
        request.HttpVersion = _parseState.Version;
        request.Scheme = IsHttps ? "https" : "http";
        request.Host = _parseState.Host;
        request.RemoteEndPoint = RemoteEndPoint;
        request.LocalEndPoint = LocalEndPoint;
        request.RequestAborted = _connectionCt;
        request.ContentLength64 = body is null ? 0 : body.ContentLength;
        request.HasEntityBody = body is not null;
        request.InputStream = body?.Stream ?? Stream.Null;
        request.Headers = _requestHeaders;   // 共享，不复制

        NanoResponse response = _reusableResponse ??= new NanoResponse(this);
        response.Reset();
        _request = request;
        _response = response;

        NanoRequestHandler? handler = _server.Handler;
        if (handler is not null)
        {
            try
            {
                await handler(request, response).ConfigureAwait(false);
            }
            catch (NanoBadRequestException badRequest)
            {
                // 请求体超限（413）这类由体泵在 handler 读体时抛出的拒绝：
                // 按它携带的状态码回写并关闭连接（Kestrel 同做法），不要笼统回 500。
                _closeAfterResponse = true;
                if (!_responseStarted)
                {
                    try { await WriteSimpleErrorAsync(badRequest.StatusCode, badRequest.Message).ConfigureAwait(false); }
                    catch (Exception writeEx) when (writeEx is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                }
                return false;
            }
            catch (Exception ex)
            {
                NanoLogging.HandlerError(_logger, ex);
                if (!_responseStarted)
                {
                    response.StatusCode = 500;
                    response.Headers["Content-Type"] = Http.ContentTypes.Plain;
                    try { await response.WriteAsync("Internal Server Error", Http.ContentTypes.Plain, 500).ConfigureAwait(false); }
                    catch (Exception writeEx) when (writeEx is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                }
                else
                {
                    await AbortAsync().ConfigureAwait(false);
                    return false;
                }
            }
        }

        if (!_responseCompleted)
        {
            await response.CompleteAsync().ConfigureAwait(false);
        }

        if (_upgraded)
        {
            return false;
        }

        // 未读完的请求体必须排空（有上限），否则关闭连接——防请求走私。
        bool drained = await DrainBodyAsync().ConfigureAwait(false);

        _request = null;
        _response = null;

        if (_requestBody is not null)
        {
            await _requestBody.DisposeAsync().ConfigureAwait(false);
            _requestBody = null;
        }

        if (_closeAfterResponse || _closeDelimited || !drained) return false;
        return keepAlive;
    }

    /// <summary>排空未消费的请求体。返回 false 表示残留过多，必须关闭连接。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<bool> DrainBodyAsync()
    {
        if (_requestBody is null) return true;
        if (_requestBody.IsCompleted) return true;

        long drained = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (true)
            {
                int read = await _requestBody.Stream.ReadAsync(buffer, _connectionCt).ConfigureAwait(false);
                if (read == 0) return true;
                drained += read;
                if (drained > _limits.MaxDrainBytes) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or NanoBadRequestException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 发送 100 Continue（仅在 Expect: 100-continue 且确实要读体时）。
    /// 用异步写：同步 <c>Stream.Write</c> 在 SslStream 上是 sync-over-async，
    /// 高并发下会阻塞线程池线程（评审项 B10）。
    /// </summary>
    private async ValueTask EnsureContinueSentAsync()
    {
        if (_continueSent || !_parseState.ExpectContinue) return;
        _continueSent = true;

        try
        {
            await _stream.WriteAsync(ContinueResponseBytes, _connectionCt).ConfigureAwait(false);
            await _stream.FlushAsync(_connectionCt).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // 对端已断开：不再回 100，请求体会读不到数据。记一行便于排查。
            NanoLogging.ContinueWriteFailed(_logger, ex.Message);
        }
    }

    /// <summary>解析失败时写一条简短的错误响应（不再解析请求体）。</summary>
    private async Task WriteSimpleErrorAsync(int status, string message)
    {
        if (_responseStarted) return;

        try
        {
            byte[] body = Encoding.UTF8.GetBytes(message + "\n");
            _headBuffer.Clear();
            AppendAscii($"HTTP/1.1 {status} {ReasonPhrases.Get(status)}\r\n");
            AppendAscii($"Date: {_dateCache.Get()}\r\n");
            if (_limits.AddServerHeader) AppendAscii($"Server: {_limits.ServerHeader}\r\n");
            AppendAscii("Content-Type: text/plain; charset=utf-8\r\n");
            AppendAscii($"Content-Length: {body.Length}\r\n");
            AppendAscii("Connection: close\r\n\r\n");
            await _stream.WriteAsync(_headBuffer.WrittenMemory).ConfigureAwait(false);
            if (!_parseState.MethodKind.Equals(HttpMethod.Head))
            {
                await _stream.WriteAsync(body).ConfigureAwait(false);
            }
            await _stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    // ---------------- 响应写出 ----------------

    private Stream? _responseBodyStream;

    /// <summary>响应体写入流。首次访问时创建，写入即触发响应头写出。</summary>
    internal Stream ResponseBodyStream => _responseBodyStream ??= new ResponseBodyStream(this);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteBodyAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty) return;

        await EnsureResponseStartedAsync(ct).ConfigureAwait(false);
        if (_suppressBody) return;

        if (_chunkedResponse)
        {
            await WriteChunkAsync(data, ct).ConfigureAwait(false);
            return;
        }

        long? limit = _response?.ContentLength;
        if (limit is long max && _responseBytesWritten + data.Length > max)
        {
            throw new InvalidOperationException("写入的字节数超过了 Content-Length。");
        }

        if (_headPending && data.Length <= HeadCoalesceLimit)
        {
            AppendBytes(data.Span);
            _headPending = false;
            _responseBytesWritten += data.Length;
            await _stream.WriteAsync(_headBuffer.WrittenMemory, ct).ConfigureAwait(false);
            _headBuffer.Clear();
            return;
        }

        if (_headPending)
        {
            await FlushHeadAsync(ct).ConfigureAwait(false);
        }

        _responseBytesWritten += data.Length;
        await _stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 直接写出字符串正文：把 UTF-8 编进待写的响应头缓冲，与头合并成一次写。
    /// 早期实现先 <c>Encoding.UTF8.GetBytes</c> 出一个 byte[]（正文大小）再写，实测每请求多一次分配。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteStringBodyAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;

        await EnsureResponseStartedAsync(ct).ConfigureAwait(false);
        if (_suppressBody) return;

        if (_chunkedResponse)
        {
            int chunkBytes = Encoding.UTF8.GetByteCount(text);
            byte[] rented = ArrayPool<byte>.Shared.Rent(chunkBytes);
            try
            {
                int written = Encoding.UTF8.GetBytes(text, rented);
                await WriteChunkAsync(rented.AsMemory(0, written), ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        long? limit = _response?.ContentLength;
        if (limit is long max2 && _responseBytesWritten + byteCount > max2)
        {
            throw new InvalidOperationException("写入的字节数超过了 Content-Length。");
        }

        if (_headPending && byteCount <= HeadCoalesceLimit)
        {
            int written = Encoding.UTF8.GetBytes(text, _headBuffer.GetSpan(byteCount));
            _headBuffer.Advance(written);
            _headPending = false;
            _responseBytesWritten += written;
            await _stream.WriteAsync(_headBuffer.WrittenMemory, ct).ConfigureAwait(false);
            _headBuffer.Clear();
            return;
        }

        if (_headPending) await FlushHeadAsync(ct).ConfigureAwait(false);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Encoding.UTF8.GetBytes(text, buffer);
            _responseBytesWritten += written;
            await _stream.WriteAsync(buffer.AsMemory(0, written), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_headPending) await FlushHeadAsync(ct).ConfigureAwait(false);

        Span<byte> prefix = stackalloc byte[16];
        data.Length.TryFormat(prefix, out int written, "x");
        prefix[written++] = ByteCR;
        prefix[written++] = ByteLF;

        int total = written + data.Length + 2;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            prefix[..written].CopyTo(buffer);
            data.Span.CopyTo(buffer.AsSpan(written));
            buffer[written + data.Length] = ByteCR;
            buffer[written + data.Length + 1] = ByteLF;

            await _stream.WriteAsync(buffer.AsMemory(0, total), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        _responseBytesWritten += data.Length;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask EnsureResponseStartedAsync(CancellationToken ct)
    {
        if (_responseStarted) return;

        NanoResponse response = _response ?? throw new InvalidOperationException("当前没有活动响应。");
        int status = response.StatusCode;

        if (response.ContentLength is null
            && response.Headers.TryGetValue("Content-Length", out string? clText)
            && long.TryParse(clText, out long parsedCl)
            && parsedCl >= 0)
        {
            response.ContentLength = parsedCl;
        }

        bool isHead = _parseState.MethodKind == HttpMethod.Head;
        bool statusHasNoBody = status is 204 or 304 || (status >= 100 && status < 200);

        _suppressBody = isHead || statusHasNoBody;

        // 响应框架决策对齐 Kestrel（HttpProtocol.CreateResponseHeaders）：
        //   · CanWriteResponseBody：HEAD / 204 / 205 / 304 / 1xx 不写体；
        //   · CanIncludeResponseContentLengthHeader：1xx 与 204 不得带 Content-Length；
        //   · CanAutoSetContentLengthZeroResponseHeader：HEAD 与 304 不能自动补 CL:0
        //     （304 本就不该带 CL；HEAD 应镜像 GET 的框架决策）。
        string? contentLengthText;
        bool forbidContentLength = status is 204 || (status >= 100 && status < 200);   // RFC 9110 §8.6

        if (forbidContentLength)
        {
            contentLengthText = null;
            _chunkedResponse = false;
        }
        else if (response.ContentLength is long cl)
        {
            // 显式 CL：即使 HEAD/304 也照写（镜像 GET 的框架决策，RFC 9110 §9.3.2）。
            contentLengthText = cl.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (status == 304)
        {
            // 304 不该带 CL（RFC 9110 §15.4.5）；也无需 chunked。
            contentLengthText = null;
            _chunkedResponse = false;
        }
        else if (isHead)
        {
            // HEAD 未显式设 CL：镜像 GET 会怎么框（1.1 → chunked 语义下无需 CL；
            // 这里不发 CL 也不发 chunked，由连接复用与请求方法约定保证边界）。
            contentLengthText = null;
            _chunkedResponse = false;
        }
        else if (statusHasNoBody)
        {
            contentLengthText = null;
            _chunkedResponse = false;
        }
        else if (_parseState.Version == HttpVersion.Http11)
        {
            contentLengthText = null;
            _chunkedResponse = true;
        }
        else
        {
            contentLengthText = null;
            _closeDelimited = true;
        }

        string? handlerConnection = response.Headers["Connection"];
        if (!string.IsNullOrEmpty(handlerConnection)
            && handlerConnection.Contains("close", StringComparison.OrdinalIgnoreCase))
        {
            _closeAfterResponse = true;
        }

        if (!_requestKeepAlive) _closeAfterResponse = true;
        if (_closeDelimited) _closeAfterResponse = true;

        _headBuffer.Clear();
        AppendAscii(_parseState.Version == HttpVersion.Http10 ? "HTTP/1.0 " : "HTTP/1.1 ");
        AppendInt(status);
        AppendByte((byte)' ');
        AppendAscii(ReasonPhrases.Get(status));
        AppendCrlf();
        AppendAscii("Date: ");
        AppendBytes(_dateCache.GetBytes());
        AppendCrlf();
        if (_limits.AddServerHeader)
        {
            AppendAscii("Server: ");
            AppendAscii(_limits.ServerHeader);
            AppendCrlf();
        }

        foreach (KeyValuePair<string, string> header in response.Headers.GetEnumeratorFast())
        {
            if (IsManagedHeader(header.Key)) continue;
            AppendAscii(header.Key);
            AppendAscii(": ");
            AppendAscii(header.Value);
            AppendCrlf();
        }

        if (contentLengthText is not null)
        {
            AppendAscii("Content-Length: ");
            AppendAscii(contentLengthText);
            AppendCrlf();
        }
        else if (_chunkedResponse)
        {
            AppendAscii("Transfer-Encoding: chunked");
            AppendCrlf();
        }

        AppendAscii(_closeAfterResponse ? "Connection: close" : "Connection: keep-alive");
        AppendAscii("\r\n\r\n");

        // 头先留在 _headBuffer 里不写：等首段响应体到达时合并成一次 write，
        // 常见路径（处理器一次写完 body）就能从 2 次 write 减到 1 次。
        _responseStarted = true;
        _headPending = true;
    }

    /// <summary>把头写出去（若还在缓冲里）。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushHeadAsync(CancellationToken ct)
    {
        if (!_headPending) return;
        _headPending = false;
        ReadOnlyMemory<byte> head = _headBuffer.WrittenMemory;
        await _stream.WriteAsync(head, ct).ConfigureAwait(false);
        _headBuffer.Clear();
    }


    private static bool IsManagedHeader(string name)
        => name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Date", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Server", StringComparison.OrdinalIgnoreCase);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask CompleteResponseAsync(CancellationToken ct)
    {
        await EnsureResponseStartedAsync(ct).ConfigureAwait(false);
        if (_responseCompleted) return;
        _responseCompleted = true;

        // 少写校验（对齐 Kestrel 的 VerifyResponseContentLength）：
        // 声明了 Content-Length 但实际写入不足时，若不处理，连接会带着错位的体继续 keep-alive，
        // 下游把下一响应的前若干字节吞成上一响应的体 —— 响应走私原语。
        // 处置：废弃连接（绝不 keep-alive）并抛异常，让上层看到。
        // 豁免：HEAD/204/304 等 _suppressBody 路径本来不计数；chunked 与连接关闭界定没有声明值。
        if (!_suppressBody && !_chunkedResponse && !_closeDelimited
            && _response?.ContentLength is long declared
            && _responseBytesWritten != declared)
        {
            await AbortAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Response Content-Length mismatch: wrote {_responseBytesWritten}, declared {declared}.");
        }

        await FlushHeadAsync(ct).ConfigureAwait(false);

        if (_chunkedResponse && !_suppressBody && !_closeDelimited)
        {
            await _stream.WriteAsync(ChunkTerminator, ct).ConfigureAwait(false);
        }

        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal async ValueTask AbortAsync()
    {
        _closeAfterResponse = true;
        _headPending = false;
        try
        {
            if (_responseStarted && _chunkedResponse)
            {
                // 尽量把已写出的 chunked 响应收尾，避免客户端挂起。
                await _stream.WriteAsync(ChunkTerminator, CancellationToken.None).ConfigureAwait(false);
                await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }

        Close();
    }

    private void AppendAscii(string text)
    {
        Span<byte> span = _headBuffer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        int written = Encoding.UTF8.GetBytes(text, span);
        _headBuffer.Advance(written);
    }

    private void AppendByte(byte value)
    {
        _headBuffer.GetSpan(1)[0] = value;
        _headBuffer.Advance(1);
    }

    /// <summary>把非负整数直接写成 ASCII 十进制（不产生字符串，不分配）。</summary>
    private void AppendInt(int value)
    {
        if (value < 0) { AppendByte((byte)'-'); value = -value; }

        Span<byte> digits = stackalloc byte[10];
        int n = 0;
        do
        {
            digits[n++] = (byte)('0' + value % 10);
            value /= 10;
        } while (value > 0);

        Span<byte> span = _headBuffer.GetSpan(n);
        for (int i = 0; i < n; i++) span[i] = digits[n - 1 - i];
        _headBuffer.Advance(n);
    }

    private void AppendBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        bytes.CopyTo(_headBuffer.GetSpan(bytes.Length));
        _headBuffer.Advance(bytes.Length);
    }

    private void AppendCrlf() => AppendBytes("\r\n"u8);

    // ---------------- WebSocket 升级 ----------------

    internal async Task<WebSocket> UpgradeToWebSocketAsync(string? subProtocol, CancellationToken ct)
    {
        if (_upgraded) throw new InvalidOperationException("该连接已升级为 WebSocket。");

        // RFC 6455 §4.2.1 的握手校验（对齐 Kestrel 的 upgrade 守卫）：
        //  · 方法必须是 GET；
        //  · Connection 含 Upgrade、Upgrade 含 websocket；
        //  · Sec-WebSocket-Version 必须是 13；
        //  · Sec-WebSocket-Key 必须存在且是 16 字节的 base64（24 字符且以 == 结尾）；
        //  · **带请求体的升级必须拒绝**（Kestrel：upgrade && CL==0 && 无 TE）：
        //    残留的请求体字节会被 WebSocket 帧解析器当作帧，造成去同步。
        if (!string.Equals(_parseState.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("WebSocket 握手必须是 GET 请求。");
        }

        string? connection = _requestHeaders["Connection"];
        if (connection is null || !connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("WebSocket 握手缺少 Connection: Upgrade。");
        }

        string? upgrade = _requestHeaders["Upgrade"];
        if (upgrade is null || !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("WebSocket 握手缺少 Upgrade: websocket。");
        }

        string? key = _requestHeaders["Sec-WebSocket-Key"];
        string? secVersion = _requestHeaders["Sec-WebSocket-Version"];
        if (string.IsNullOrEmpty(key) || !string.Equals(secVersion, "13", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("WebSocket 握手请求不合法（缺少 Sec-WebSocket-Key 或版本不是 13）。");
        }

        if (key.Length != 24 || !key.EndsWith("==", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Sec-WebSocket-Key 不是 16 字节的 base64 值。");
        }

        if (_parseState.HasTransferEncoding || _parseState.ContentLength > 0)
        {
            throw new InvalidOperationException("带请求体的 WebSocket 升级请求不被接受。");
        }

        string accept = ComputeSecWebSocketAccept(key);

        _headBuffer.Clear();
        AppendAscii("HTTP/1.1 101 Switching Protocols\r\n");
        AppendAscii("Upgrade: websocket\r\n");
        AppendAscii("Connection: Upgrade\r\n");
        AppendAscii($"Sec-WebSocket-Accept: {accept}\r\n");
        if (!string.IsNullOrEmpty(subProtocol))
        {
            AppendAscii($"Sec-WebSocket-Protocol: {subProtocol}\r\n");
        }
        AppendAscii("\r\n");

        _responseStarted = true;
        _upgraded = true;
        _closeAfterResponse = true;
        _suppressBody = true;

        await _stream.WriteAsync(_headBuffer.WrittenMemory, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);

        var outputPipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: 64 * 1024,
            resumeWriterThreshold: 16 * 1024,
            minimumSegmentSize: 4096,
            useSynchronizationContext: false));

        _outputPumpTask = Task.Run(() => OutputPumpAsync(outputPipe.Reader));

        var duplex = new PipeDuplexStream(_inputPipe.Reader, outputPipe.Writer);
        return WebSocket.CreateFromStream(duplex, new WebSocketCreationOptions
        {
            IsServer = true,
            SubProtocol = subProtocol,
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        });
    }

    private async Task OutputPumpAsync(PipeReader reader)
    {
        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync(_connectionCt).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                foreach (ReadOnlyMemory<byte> segment in buffer)
                {
                    await _stream.WriteAsync(segment, _connectionCt).ConfigureAwait(false);
                }
                await _stream.FlushAsync(_connectionCt).ConfigureAwait(false);
                reader.AdvanceTo(buffer.End);
                if (result.IsCompleted) break;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            reader.Complete();
        }
    }

    private static string ComputeSecWebSocketAccept(string key)
    {
        const string magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(key + magic));
        return Convert.ToBase64String(hash);
    }

    // ---------------- 清理 ----------------

    private void OnReadTimeout()
    {
        // 已撤销（或已换成下一请求的挂表）的旧回调不得取消当前读：
        // 只有确实到了当初挂表时算出的截止时刻才生效。
        long deadline = Volatile.Read(ref _readDeadlineTicks);
        if (deadline == long.MaxValue || Environment.TickCount64 < deadline) return;

        try { _readCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task CleanupAsync()
    {
        _connectionClosed = true;
        try { _connectionCts.Cancel(); } catch (ObjectDisposedException) { }
        _readTimeoutTimer.Dispose();

        if (_requestBody is not null)
        {
            await _requestBody.DisposeAsync().ConfigureAwait(false);
            _requestBody = null;
        }

        if (_readLoopTask is not null)
        {
            try { await _readLoopTask.ConfigureAwait(false); } catch { /* 读泵已自行吞异常 */ }
            _readLoopTask = null;
        }

        if (_outputPumpTask is not null)
        {
            try { await _outputPumpTask.ConfigureAwait(false); } catch { }
            _outputPumpTask = null;
        }

        try { _inputPipe.Reader.Complete(); } catch (InvalidOperationException) { }
        try { _inputPipe.Writer.Complete(); } catch (InvalidOperationException) { }

        try { _stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        try { _socket.Close(); } catch (ObjectDisposedException) { }

        _connectionCts.Dispose();
        _readCts.Dispose();
        _reusableRequest = null;
        _reusableResponse = null;
        _server.UnregisterConnection(this);
    }
}

/// <summary>响应体流：把写入字节转交给 <see cref="NanoConnection"/>。</summary>
internal sealed class ResponseBodyStream : Stream
{
    private readonly NanoConnection _connection;

    public ResponseBodyStream(NanoConnection connection) => _connection = connection;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _connection.WriteBodyAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
