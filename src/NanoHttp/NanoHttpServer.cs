using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using NanoHttp.Http;
using NanoHttp.Internal;

namespace NanoHttp;

/// <summary>请求处理器。</summary>
public delegate Task NanoRequestHandler(NanoRequest request, NanoResponse response);

/// <summary>
/// 基于 TCP Socket 的 HTTP/1.1 服务器。解析层移植自 Kestrel（MIT），不依赖 ASP.NET Core。
/// <para>
/// 用法：<c>Listen(...)</c> 指定端点，设置 <see cref="Handler"/>，然后 <c>StartAsync()</c>。
/// 路由、中间件、鉴权等上层功能见 NanoHttp.Server。
/// </para>
/// </summary>
public sealed class NanoHttpServer : IAsyncDisposable
{
    private readonly NanoHttpOptions _options;
    private readonly ILogger _logger;
    private readonly DateHeaderCache _dateCache = new();
    private readonly List<Listener> _listeners = new();
    private readonly ConcurrentDictionary<long, NanoConnection> _connections = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private long _connectionSequence;
    private int _activeConnections;
    private volatile bool _stopping;

    /// <summary>构造函数。</summary>
    public NanoHttpServer(NanoHttpOptions? options = null)
    {
        _options = options ?? new NanoHttpOptions();
        _logger = _options.Logger ?? NullLoggerHolder.Instance;
    }

    /// <summary>服务器级选项。</summary>
    public NanoHttpOptions Options => _options;

    /// <summary>请求处理器（push 主 API）。</summary>
    public NanoRequestHandler? Handler { get; set; }

    /// <summary>是否正在监听。</summary>
    public bool IsRunning => _cts is not null && !_stopping;

    /// <summary>是否正在停机。</summary>
    internal bool IsStopping => _stopping;

    /// <summary>已绑定的本地端点。端口 0 时这里给出实际分配的端口。</summary>
    public IReadOnlyList<IPEndPoint> BoundEndpoints
    {
        get
        {
            var result = new List<IPEndPoint>(_listeners.Count);
            foreach (Listener listener in _listeners)
            {
                result.Add(listener.EndPoint);
            }
            return result;
        }
    }

    /// <summary>当前活动连接数。</summary>
    public int ConnectionCount => Volatile.Read(ref _activeConnections);

    /// <summary>监听一个地址与端口。</summary>
    public NanoHttpServer Listen(IPAddress address, int port)
        => Listen(address, port, configure: null);

    /// <summary>监听一个地址与端口，并可配置 TLS 等端点选项。</summary>
    public NanoHttpServer Listen(IPAddress address, int port, Action<NanoListenOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (IsRunning) throw new InvalidOperationException("服务已在运行，不能再添加监听端点。");

        var listenOptions = new NanoListenOptions();
        configure?.Invoke(listenOptions);

        var endPoint = new IPEndPoint(address, port);

        // 监听 socket 走可替换工厂（对齐 Kestrel 的 CreateBoundListenSocket）：返回 null 回退默认。
        Socket? custom = _options.CreateBoundListenSocket?.Invoke(endPoint);
        Socket socket = custom ?? CreateDefaultListenSocket(endPoint);

        socket.Listen(_options.Backlog);

        _listeners.Add(new Listener(socket, (IPEndPoint)socket.LocalEndPoint!, listenOptions));
        return this;
    }

    /// <summary>默认的监听 socket：设 NoDelay、IPv6Any 开双栈，并完成 Bind（Kestrel 同款默认实现）。</summary>
    private Socket CreateDefaultListenSocket(IPEndPoint endPoint)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (_options.NoDelay)
        {
            socket.NoDelay = true;
        }
        if (endPoint.AddressFamily == AddressFamily.InterNetworkV6 && endPoint.Address.Equals(IPAddress.IPv6Any))
        {
            socket.DualMode = true;
        }

        socket.Bind(endPoint);
        return socket;
    }

    /// <summary>监听 127.0.0.1 指定端口（默认 8090）。</summary>
    public NanoHttpServer ListenLocalhost(int port = 8090) => Listen(IPAddress.Loopback, port);

    /// <summary>监听全部 IPv4 网卡。</summary>
    public NanoHttpServer ListenAny(int port = 8090) => Listen(IPAddress.Any, port);

    /// <summary>启动 accept 循环。端点须先通过 <c>Listen</c> 配置。</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        if (IsRunning) throw new InvalidOperationException("服务已在运行。");
        if (_listeners.Count == 0) throw new InvalidOperationException("尚未调用 Listen 指定监听端点。");

        _stopping = false;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _acceptLoopTask = Task.WhenAll(_listeners.Select(l => AcceptLoopAsync(l, _cts.Token)));

        var endpoints = new List<string>(_listeners.Count);
        foreach (Listener l in _listeners)
        {
            endpoints.Add($"{(l.Options.IsHttps ? "https" : "http")}://{l.EndPoint}");
        }
        NanoLogging.ServerStarted(_logger, string.Join(", ", endpoints));

        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(Listener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await listener.Socket.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested || !IsRunning) break;
                NanoLogging.AcceptLoopRetry(_logger, _options.AcceptRetryDelayMilliseconds, ex.Message);
                try { await Task.Delay(_options.AcceptRetryDelayMilliseconds, CancellationToken.None).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (Volatile.Read(ref _activeConnections) >= _options.Limits.MaxConcurrentConnections)
            {
                // 超限：直接关闭，不分配连接对象。
                try { accepted.Close(); } catch (ObjectDisposedException) { }
                continue;
            }

            if (_options.NoDelay)
            {
                try { accepted.NoDelay = true; } catch (SocketException) { }
            }

            long id = Interlocked.Increment(ref _connectionSequence);
            // 直接在 accept 循环里发起（不 Task.Run）：少一次线程池排队，
            // 短连接（Connection: close）高并发下 accept 不至于落后于 SYN 队列。
            _ = RunConnectionAsync(id, accepted, listener, ct);
        }
    }

    private async Task RunConnectionAsync(long id, Socket socket, Listener listener, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        Stream stream = new NetworkStream(socket, ownsSocket: false);
        bool https = listener.Options.IsHttps;

        try
        {
            if (https)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                var authOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = listener.Options.Certificate,
                    ClientCertificateRequired = listener.Options.ClientCertificateRequired,
                    EnabledSslProtocols = listener.Options.SslProtocols,
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                };

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await ssl.AuthenticateAsServerAsync(authOptions, handshakeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or SocketException)
                {
                    return;
                }
            }

            var connection = new NanoConnection(socket, stream, this, _options, _logger, _dateCache, ct)
            {
                IsHttps = https,
            };

            _connections[id] = connection;
            try
            {
                await connection.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                _connections.TryRemove(id, out _);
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
            Interlocked.Decrement(ref _activeConnections);
            try { stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            try { socket.Close(); } catch (ObjectDisposedException) { }
        }
    }

    internal void UnregisterConnection(NanoConnection connection)
    {
        foreach (KeyValuePair<long, NanoConnection> pair in _connections)
        {
            if (ReferenceEquals(pair.Value, connection))
            {
                _connections.TryRemove(pair.Key, out _);
                break;
            }
        }
    }

    /// <summary>停止监听并关闭全部连接。先等待在途请求结束（最多 <paramref name="drainTimeout"/>）。</summary>
    public async Task StopAsync(TimeSpan? drainTimeout = null, CancellationToken ct = default)
    {
        if (_cts is null) return;

        _stopping = true;
        TimeSpan timeout = drainTimeout ?? _options.ShutdownTimeout;

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }

        foreach (Listener listener in _listeners)
        {
            try { listener.Socket.Close(); } catch (ObjectDisposedException) { }
        }

        if (_acceptLoopTask is not null)
        {
            try { await _acceptLoopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _acceptLoopTask = null;
        }

        // 等在途请求收尾。
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!_connections.IsEmpty && Environment.TickCount64 < deadline)
        {
            try { await Task.Delay(10, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        foreach (KeyValuePair<long, NanoConnection> pair in _connections)
        {
            pair.Value.Close();
        }

        // 关掉后给连接一个收尾窗口。
        for (int i = 0; i < 20 && !_connections.IsEmpty; i++)
        {
            try { await Task.Delay(5, CancellationToken.None).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _listeners.Clear();
        _cts.Dispose();
        _cts = null;
        _stopping = false;

        NanoLogging.ServerStopped(_logger);
    }

    /// <summary>同步停止。</summary>
    public void Stop() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private sealed record Listener(Socket Socket, IPEndPoint EndPoint, NanoListenOptions Options);
}
