using System.Text;
using System.Text.Json;
using NanoHttp.Mcp.Internal;

namespace NanoHttp.Mcp.Transport;

/// <summary>
/// stdio 传输：从标准输入按换行读 JSON-RPC 消息，向标准输出按换行写响应；
/// 日志写标准错误（MCP 规范要求 stdout 只能是协议消息）。
/// <para>
/// 握手时代与无状态信封时代都可以跑在 stdio 上（无状态信封时代用
/// <c>server/discover</c> 探测）。整个进程只有一个 stdio 会话，
/// 因此 <see cref="McpSessionState"/> 单例即可。
/// </para>
/// </summary>
public sealed class McpStdioTransport
{
    private readonly McpServer _server;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly TextWriter _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly McpSessionState _session = new();

    /// <summary>用标准输入/输出构造。</summary>
    public McpStdioTransport(McpServer server)
        : this(server, Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error)
    {
    }

    /// <summary>用自定义流构造（测试用）。</summary>
    public McpStdioTransport(McpServer server, Stream input, Stream output, TextWriter? log = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _log = log ?? TextWriter.Null;
    }

    /// <summary>读循环缓冲上限（单条 JSON-RPC 消息的最大字节数）。</summary>
    public int MaxMessageBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>是否把未处理的异常写到标准错误。</summary>
    public bool LogExceptions { get; set; } = true;

    /// <summary>运行直到输入流结束或取消。</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // 传输层接收器：服务端广播的通知无订阅 ID，直接写 stdout。
        using IDisposable sink = _server.AddNotificationSink(json => WriteMessageAsync(json, cancellationToken));

        var reader = new StreamReader(_input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) break;                       // EOF：客户端关闭了 stdin
                if (line.Length == 0) continue;                // 空行忽略

                if (Encoding.UTF8.GetByteCount(line) > MaxMessageBytes)
                {
                    await WriteMessageAsync(
                        RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "消息超过大小上限"), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch (JsonException ex)
                {
                    await WriteMessageAsync(
                        RpcWriter.Error(null, McpErrorCodes.ParseError, $"JSON 解析失败：{ex.Message}"), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                using (document)
                {
                    try
                    {
                        if (document.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            // JSON-RPC 批量在 MCP 2025-06-18 起被移除；明确拒绝而不是静默丢。
                            await WriteMessageAsync(
                                RpcWriter.Error(null, McpErrorCodes.InvalidRequest, "MCP 不支持 JSON-RPC 批量请求"), cancellationToken)
                                .ConfigureAwait(false);
                            continue;
                        }

                        McpRawResponse response = await _server.HandleAsync(document.RootElement, new McpRequestOptions
                        {
                            Session = _session,
                            CancellationToken = cancellationToken,
                        }).ConfigureAwait(false);

                        foreach (string notification in response.Notifications)
                        {
                            await WriteMessageAsync(notification, cancellationToken).ConfigureAwait(false);
                        }

                        if (response.Subscription is McpSubscription subscription)
                        {
                            // 订阅流不能阻塞读循环（stdio 单通道，后续请求与取消通知还要读）。
                            // 起后台任务发射，进程退出时随取消令牌结束。
                            _ = Task.Run(() => PumpSubscriptionAsync(subscription, cancellationToken), CancellationToken.None);
                            continue;
                        }

                        if (response.IsEmpty || response.Body is null) continue;
                        await WriteMessageAsync(response.Body, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex) when (LogExceptions && ex is not IOException)
                    {
                        await _log.WriteLineAsync($"[nanohttp-mcp] 处理消息异常：{ex}").ConfigureAwait(false);
                        await WriteMessageAsync(
                            RpcWriter.Error(null, McpErrorCodes.InternalError, "服务端内部错误"), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        finally
        {
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>把订阅流写到 stdout，直到订阅结束或取消。</summary>
    private async ValueTask PumpSubscriptionAsync(McpSubscription subscription, CancellationToken cancellationToken)
    {
        // 注意：stdio 上订阅是单通道，不能阻塞读循环，否则后续请求（包括取消通知）收不到。
        // 因此订阅发射放到后台任务，进程退出时由 RunAsync 结束。
        try
        {
            await WriteMessageAsync(subscription.BuildAcknowledged(), cancellationToken).ConfigureAwait(false);
            await foreach (string message in subscription.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await WriteMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
    }

    /// <summary>写一条消息：单行 JSON + 换行，串行化。</summary>
    private async ValueTask WriteMessageAsync(string json, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 客户端已关闭 stdout。
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
