using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp;
using NanoHttp.Http;

namespace NanoHttp.Tests;

/// <summary>启动一个监听 127.0.0.1 随机端口的测试服务器。</summary>
internal sealed class TestServer : IAsyncDisposable
{
    public NanoHttpServer Server { get; }
    public int Port { get; }

    private TestServer(NanoHttpServer server, int port)
    {
        Server = server;
        Port = port;
    }

    public static async Task<TestServer> StartAsync(NanoRequestHandler handler, Action<NanoHttpOptions>? configure = null)
    {
        var options = new NanoHttpOptions();
        configure?.Invoke(options);
        var server = new NanoHttpServer(options) { Handler = handler };
        server.Listen(IPAddress.Loopback, 0);
        await server.StartAsync().ConfigureAwait(false);
        return new TestServer(server, server.BoundEndpoints[0].Port);
    }

    /// <summary>
    /// 走裸 socket 发一段原始请求文本，读到连接关闭（或超时）为止。
    /// 不按字节数提前截断——响应头本身就可能超过几十字节，提前返回会读到半截响应。
    /// </summary>
    public async Task<string> RawAsync(string request, int timeoutMs = 3000)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, Port).ConfigureAwait(false);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        byte[] bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);

        using var cts = new CancellationTokenSource(timeoutMs);
        var sb = new StringBuilder();
        byte[] buffer = new byte[4096];
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException)
        {
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await Server.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await Server.DisposeAsync().ConfigureAwait(false);
    }
}
