using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using NanoHttp.Parsing;

namespace NanoHttp.Internal;

/// <summary>
/// 请求体解码泵：把输入 Pipe 上的字节按「Content-Length」或「chunked」框架解出纯负载，
/// 写入独立的体 Pipe，供上层以 <see cref="Stream"/> 读取。
/// <para>
/// 用独立 Pipe 的原因：chunked 的分块头、扩展、trailer 需要跨读继续解析的状态，
/// 放在单独的顺序循环里比在 Stream.Read 里维护状态机更简单、也更好验证。
/// </para>
/// </summary>
internal sealed class RequestBody
{
    private readonly Pipe _pipe = new(new PipeOptions(
        pauseWriterThreshold: 64 * 1024,
        resumeWriterThreshold: 16 * 1024,
        minimumSegmentSize: 4096,
        useSynchronizationContext: false));

    private readonly PipeReader _input;
    private readonly long _contentLength;   // >=0：定长；-1：chunked
    private readonly CancellationToken _connectionCt;
    private readonly NanoHttpLimits _limits;
    private readonly Action _ensureContinue;
    private Task? _pumpTask;
    private Stream? _stream;
    private volatile bool _completed;

    public RequestBody(
        PipeReader input,
        long contentLength,
        bool chunked,
        CancellationToken connectionCt,
        NanoHttpLimits limits,
        Action ensureContinue)
    {
        _input = input;
        _contentLength = chunked ? -1 : contentLength;
        _connectionCt = connectionCt;
        _limits = limits;
        _ensureContinue = ensureContinue;
    }

    /// <summary>上行体流。首次读取时启动解码泵。</summary>
    public Stream Stream => _stream ??= new BodyStream(this);

    /// <summary>是否 chunked。</summary>
    public bool IsChunked => _contentLength < 0;

    /// <summary>已知长度；chunked 时为 -1。</summary>
    public long ContentLength => _contentLength;

    /// <summary>请求体是否已全部读完（含长度或 chunked 终止块）。</summary>
    public bool IsCompleted => _completed;

    /// <summary>停止泵并释放。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_pumpTask is not null)
        {
            try { await _pumpTask.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or NanoBadRequestException) { }
            _pumpTask = null;
        }
        _pipe.Writer.Complete();
        _pipe.Reader.Complete();
    }

    /// <summary>中止泵（连接中断/异常时）。</summary>
    public void Abort(Exception? error = null)
    {
        _pipe.Writer.Complete(error);
        _pipe.Reader.Complete(error);
    }

    private void StartPump()
    {
        if (_pumpTask is not null) return;
        _ensureContinue();
        _pumpTask = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_connectionCt);
        long received = 0;
        long startTicks = 0;
        bool rateChecked = false;

        try
        {
            if (_contentLength >= 0)
            {
                long remaining = _contentLength;
                while (remaining > 0)
                {
                    ReadResult result = await ReadWithTimeoutAsync(timeoutCts).ConfigureAwait(false);
                    ReadOnlySequence<byte> buffer = result.Buffer;
                    if (buffer.IsEmpty)
                    {
                        if (result.IsCompleted) break;
                        _input.AdvanceTo(buffer.Start, buffer.End);
                        continue;
                    }

                    int take = (int)Math.Min(remaining, buffer.Length);
                    Memory<byte> memory = _pipe.Writer.GetMemory(take);
                    buffer.Slice(0, take).CopyTo(memory.Span);
                    _pipe.Writer.Advance(take);
                    _input.AdvanceTo(buffer.GetPosition(take));
                    remaining -= take;
                    received += take;
                    await _pipe.Writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                    startTicks = CheckRate(timeoutCts, startTicks, ref received, ref rateChecked, result);
                }

                if (remaining > 0)
                {
                    throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.UnexpectedEndOfRequestContent);
                }
            }
            else
            {
                while (true)
                {
                    string line = await ReadLineAsync(timeoutCts).ConfigureAwait(false);

                    int semi = line.IndexOf(';');
                    string sizeText = semi >= 0 ? line[..semi] : line;
                    if (sizeText.Length == 0 || sizeText.Length > 16
                        || !long.TryParse(sizeText, System.Globalization.NumberStyles.AllowHexSpecifier, null, out long size)
                        || size < 0)
                    {
                        throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.BadChunkSizeData);
                    }

                    if (size == 0)
                    {
                        // trailer 段：读到空行为止；trailer 不进入请求头集合（防走私/覆盖）。
                        while (true)
                        {
                            string trailer = await ReadLineAsync(timeoutCts).ConfigureAwait(false);
                            if (trailer.Length == 0) break;
                        }
                        break;
                    }

                    long remaining = size;
                    while (remaining > 0)
                    {
                        ReadResult result = await ReadWithTimeoutAsync(timeoutCts).ConfigureAwait(false);
                        ReadOnlySequence<byte> buffer = result.Buffer;
                        if (buffer.IsEmpty)
                        {
                            if (result.IsCompleted)
                            {
                                throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.ChunkedRequestIncomplete);
                            }
                            _input.AdvanceTo(buffer.Start, buffer.End);
                            continue;
                        }

                        int take = (int)Math.Min(remaining, buffer.Length);
                        Memory<byte> memory = _pipe.Writer.GetMemory(take);
                        buffer.Slice(0, take).CopyTo(memory.Span);
                        _pipe.Writer.Advance(take);
                        _input.AdvanceTo(buffer.GetPosition(take));
                        remaining -= take;
                        received += take;
                        await _pipe.Writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                        startTicks = CheckRate(timeoutCts, startTicks, ref received, ref rateChecked, result);
                    }

                    await ExpectCrlfAsync(timeoutCts).ConfigureAwait(false);
                }
            }

            _completed = true;
            _pipe.Writer.Complete();
        }
        catch (Exception ex)
        {
            _completed = true;
            _pipe.Writer.Complete(ex);
        }
    }

    private ValueTask<ReadResult> ReadWithTimeoutAsync(CancellationTokenSource timeoutCts)
    {
        if (_limits.RequestBodyTimeout > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(_limits.RequestBodyTimeout);
        }
        return _input.ReadAsync(timeoutCts.Token);
    }

    private long CheckRate(CancellationTokenSource timeoutCts, long startTicks, ref long received, ref bool rateChecked, ReadResult result)
    {
        if (_limits.MinRequestBodyDataRateBytesPerSecond <= 0) return startTicks;

        if (startTicks == 0)
        {
            startTicks = Environment.TickCount64;
            return startTicks;
        }

        double elapsedSeconds = (Environment.TickCount64 - startTicks) / 1000.0;
        if (elapsedSeconds < _limits.MinRequestBodyDataRateGracePeriod.TotalSeconds) return startTicks;

        if (received / elapsedSeconds < _limits.MinRequestBodyDataRateBytesPerSecond)
        {
            // 数据率低于下限：按请求体超时处理（408 语义），直接掐断连接。
            timeoutCts.Cancel();
        }
        rateChecked = true;
        _ = result;
        _ = rateChecked;
        return startTicks;
    }

    /// <summary>读一行（以 LF 结尾，去掉行尾 CR）。行过长抛 400。</summary>
    private async ValueTask<string> ReadLineAsync(CancellationTokenSource timeoutCts)
    {
        while (true)
        {
            ReadResult result = await ReadWithTimeoutAsync(timeoutCts).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;
            SequencePosition? lf = buffer.PositionOf((byte)'\n');

            if (lf is null)
            {
                if (buffer.Length > 8192)
                {
                    throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.BadChunkSizeData);
                }
                if (result.IsCompleted)
                {
                    throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.ChunkedRequestIncomplete);
                }
                _input.AdvanceTo(buffer.Start, buffer.End);
                continue;
            }

            ReadOnlySequence<byte> lineSequence = buffer.Slice(0, lf.Value);
            byte[] bytes = lineSequence.ToArray();
            _input.AdvanceTo(buffer.GetPosition(1, lf.Value));

            int length = bytes.Length;
            if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
            return Encoding.ASCII.GetString(bytes, 0, length);
        }
    }

    /// <summary>chunk 数据后必须紧跟 CRLF。</summary>
    private async ValueTask ExpectCrlfAsync(CancellationTokenSource timeoutCts)
    {
        int state = 0; // 0 期待 CR，1 期待 LF
        while (state < 2)
        {
            ReadResult result = await ReadWithTimeoutAsync(timeoutCts).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;
            if (buffer.IsEmpty)
            {
                if (result.IsCompleted)
                {
                    throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.ChunkedRequestIncomplete);
                }
                _input.AdvanceTo(buffer.Start, buffer.End);
                continue;
            }

            byte b = buffer.FirstSpan[0];
            bool ok = state == 0 ? b == (byte)'\r' : b == (byte)'\n';
            if (!ok)
            {
                throw NanoBadRequestExceptionFactory.GetException(RequestRejectionReason.BadChunkSuffix);
            }

            _input.AdvanceTo(buffer.GetPosition(1));
            state++;
        }
    }

    /// <summary>体流：读 <see cref="_pipe"/> 的读端。</summary>
    private sealed class BodyStream : Stream
    {
        private readonly RequestBody _owner;
        private readonly PipeReader _reader;

        public BodyStream(RequestBody owner)
        {
            _owner = owner;
            _reader = owner._pipe.Reader;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _owner.StartPump();

            while (true)
            {
                ReadResult result;
                try
                {
                    result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    throw new IOException("请求体读取被中断。", ex);
                }

                ReadOnlySequence<byte> sequence = result.Buffer;
                if (!sequence.IsEmpty)
                {
                    int count = (int)Math.Min(buffer.Length, sequence.Length);
                    sequence.Slice(0, count).CopyTo(buffer.Span);
                    _reader.AdvanceTo(sequence.GetPosition(count));
                    return count;
                }

                if (result.IsCompleted) return 0;

                _reader.AdvanceTo(sequence.Start, sequence.End);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
