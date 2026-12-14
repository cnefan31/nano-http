using System.Text;
using NanoHttp.Http;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>真实 socket 的端到端测试。</summary>
public class ServerTests
{
    [Fact]
    public async Task GetReturnsBody()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
            res.WriteAsync("hello " + req.Path, ContentTypes.Plain));

        string response = await server.RawAsync("GET /x HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("HTTP/1.1 200 OK", response);
        Assert.Contains("hello /x", response);
    }

    [Fact]
    public async Task KeepAliveServesTwoRequests()
    {
        int count = 0;
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            int n = Interlocked.Increment(ref count);
            return res.WriteAsync("r" + n);
        });

        string response = await server.RawAsync(
            "GET /a HTTP/1.1\r\nHost: a\r\n\r\nGET /b HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);
        Assert.Equal(2, count);
        Assert.Contains("r1", response);
        Assert.Contains("r2", response);
    }

    [Fact]
    public async Task PostBodyIsReadable()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            string body = await new StreamReader(req.InputStream).ReadToEndAsync();
            await res.WriteAsync("got:" + body);
        });

        string response = await server.RawAsync(
            "POST /e HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
        Assert.Contains("got:hello", response);
    }

    [Fact]
    public async Task ChunkedRequestBodyIsReadable()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            string body = await new StreamReader(req.InputStream).ReadToEndAsync();
            await res.WriteAsync("chunk:" + body);
        });

        string response = await server.RawAsync(
            "POST /e HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
            "5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n");
        Assert.Contains("chunk:hello world", response);
    }

    [Fact]
    public async Task ChunkedResponseWhenNoContentLength()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            await res.Body.WriteAsync(Encoding.UTF8.GetBytes("abc"));
            await res.CompleteAsync();
        });

        string response = await server.RawAsync(
            "GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("Transfer-Encoding: chunked", response);
        Assert.Contains("3\r\nabc\r\n", response);
    }

    [Fact]
    public async Task ConnectionCloseRequestGetsCloseResponseHeader()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("Connection: close", response);
        Assert.DoesNotContain("Connection: keep-alive", response);
    }

    [Fact]
    public async Task Http10WithoutKeepAliveGetsCloseResponseHeader()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));

        string response = await server.RawAsync("GET / HTTP/1.0\r\n\r\n");
        Assert.Contains("HTTP/1.0 200 OK", response);
        Assert.Contains("Connection: close", response);
    }

    [Fact]
    public async Task Http10WithKeepAliveGetsKeepAliveResponseHeader()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));

        string response = await server.RawAsync("GET / HTTP/1.0\r\nHost: a\r\nConnection: keep-alive\r\n\r\n", timeoutMs: 1200);
        Assert.Contains("Connection: keep-alive", response);
    }

    [Fact]
    public async Task KeepAliveReusesRequestObjectWithoutLeakingState()
    {
        var seen = new List<string>();
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            seen.Add($"{req.Method} {req.Path} c={req.Headers["X-C"] ?? "-"}");
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /a HTTP/1.1\r\nHost: a\r\nX-C: one\r\n\r\n" +
            "GET /b HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        Assert.Equal(2, seen.Count);
        Assert.Equal("GET /a c=one", seen[0]);
        // 第二个请求没有 X-C：复用对象时不得残留上一请求的头。
        Assert.Equal("GET /b c=-", seen[1]);
    }

    [Fact]
    public async Task KeepAliveResponseObjectDoesNotLeakHeaders()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            if (req.Path == "/a") res.Headers["X-Only-A"] = "1";
            return res.WriteAsync("ok");
        });

        string response = await server.RawAsync(
            "GET /a HTTP/1.1\r\nHost: a\r\n\r\n" +
            "GET /b HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        // 第二个响应不应带上第一个请求设过的头。
        int first = response.IndexOf("HTTP/1.1 200", StringComparison.Ordinal);
        int second = response.IndexOf("HTTP/1.1 200", first + 1, StringComparison.Ordinal);
        Assert.True(second > 0, "应有两个响应");
        Assert.DoesNotContain("X-Only-A", response[second..]);
    }

    [Fact]
    public async Task MultipleSameNameRequestHeadersAreAllVisible()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
            res.WriteAsync(string.Join("|", req.Headers.GetValues("X-M"))));

        string response = await server.RawAsync(
            "GET /x HTTP/1.1\r\nHost: a\r\nX-M: a\r\nX-M: b\r\nConnection: close\r\n\r\n");
        Assert.Contains("a|b", response);
    }

    [Fact]
    public async Task SlowHeaderTimesOutWith408()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.Limits.RequestHeadersTimeout = TimeSpan.FromMilliseconds(300));

        // 半截请求头后停住：应收到 408（RequestHeadersTimeout），而不是挂死。
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("GET /x HTTP/1.1\r\nHost: a\r\n"));

        using var cts = new CancellationTokenSource(5000);
        byte[] buffer = new byte[1024];
        int read = await stream.ReadAsync(buffer, cts.Token);
        string text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
        Assert.Contains("408", text);
    }

    [Fact]
    public async Task KeepAliveIdleTimeoutClosesSilently()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.Limits.KeepAliveTimeout = TimeSpan.FromMilliseconds(300));

        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
        byte[] req = System.Text.Encoding.ASCII.GetBytes("GET /x HTTP/1.1\r\nHost: a\r\n\r\n");
        await stream.WriteAsync(req);

        byte[] buffer = new byte[1024];
        int firstRead = await stream.ReadAsync(buffer);
        Assert.True(firstRead > 0);

        // 第一次请求完成后什么都不发：空闲超过 KeepAliveTimeout 应静默关闭（读到 0 字节）。
        using var cts = new CancellationTokenSource(5000);
        int read = await stream.ReadAsync(buffer, cts.Token);
        Assert.Equal(0, read);
    }

    [Fact]
    public async Task CreateBoundListenSocketHookIsUsedAndCanEnableReusePort()
    {
        // 对齐 Kestrel 的 CreateBoundListenSocket：自定义监听 socket 必须被真正使用。
        int calls = 0;
        int port;
        await using (var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.CreateBoundListenSocket = ep =>
            {
                Interlocked.Increment(ref calls);
                var s = new System.Net.Sockets.Socket(
                    ep.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                s.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket,
                    System.Net.Sockets.SocketOptionName.ReuseAddress, true);
                s.Bind(ep);
                return s;
            }))
        {
            port = server.Port;
            string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("200", response);
        }

        Assert.Equal(1, calls);
        Assert.True(port > 0);
    }

    [Fact]
    public async Task CreateBoundListenSocketReturningNullFallsBackToDefault()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.CreateBoundListenSocket = _ => null);

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("200", response);
    }

    [Fact]
    public async Task PerRequestHeaderValueIsReusedOnKeepAliveConnection()
    {
        // 复用上一请求的同名头值 string（Kestrel ReuseHeaderValues 同思路）：
        // 两个请求发同样的头值，请求对象上看到的字符串应是同一个实例。
        // 只对已知头名（驻留槽位表内）生效——与 Kestrel 一致（未知头走 Unknown 字典，每请求清空）。
        var seen = new List<string>();
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            seen.Add(req.Headers["User-Agent"] ?? "-");
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /a HTTP/1.1\r\nHost: a\r\nUser-Agent: same-value\r\n\r\n" +
            "GET /b HTTP/1.1\r\nHost: a\r\nUser-Agent: same-value\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        Assert.Equal(2, seen.Count);
        Assert.Equal("same-value", seen[0]);
        Assert.Equal("same-value", seen[1]);
        Assert.Same(seen[0], seen[1]);
    }

    [Fact]
    public async Task DifferentHeaderValueOnNextRequestIsNotReused()
    {
        var seen = new List<string>();
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            seen.Add(req.Headers["User-Agent"] ?? "-");
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /a HTTP/1.1\r\nHost: a\r\nUser-Agent: agent-one\r\n\r\n" +
            "GET /b HTTP/1.1\r\nHost: a\r\nUser-Agent: agent-two\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        Assert.Equal(new[] { "agent-one", "agent-two" }, seen);
    }

    [Fact]
    public async Task KeepAliveTargetAndPathAreReusedWhenIdentical()
    {
        var paths = new List<string>();
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            paths.Add(req.Path);
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /api/health?x=1 HTTP/1.1\r\nHost: a\r\n\r\n" +
            "GET /api/health?x=1 HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        Assert.Equal(2, paths.Count);
        Assert.Equal("/api/health", paths[0]);
        Assert.Equal(paths[0], paths[1]);
    }

    [Fact]
    public async Task EncodedPathStillDecodesAfterReuse()
    {
        // 复用判定按「字节相同 且 编码标志一致」：编码标志不同（一次编码一次不编码）不得复用。
        var paths = new List<string>();
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            paths.Add(req.Path);
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /a%41b HTTP/1.1\r\nHost: a\r\n\r\n" +
            "GET /aAb HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n",
            timeoutMs: 2000);

        Assert.Equal(new[] { "/aAb", "/aAb" }, paths);
    }

    [Fact]
    public async Task MissingHostIsRejected()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        string response = await server.RawAsync("GET / HTTP/1.1\r\n\r\n");
        Assert.Contains("400 Bad Request", response);
    }

    [Fact]
    public async Task InvalidContentLengthIsRejected()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        string response = await server.RawAsync(
            "POST / HTTP/1.1\r\nHost: a\r\nContent-Length: nope\r\n\r\n");
        Assert.Contains("400 Bad Request", response);
    }

    [Fact]
    public async Task HandlerExceptionYields500()
    {
        await using var server = await TestServer.StartAsync((req, res) => throw new InvalidOperationException("boom"));
        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("500 Internal Server Error", response);
    }

    [Fact]
    public async Task QueryStringAndCookiesAreParsed()
    {
        string? value = null;
        string? cookie = null;
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            value = req.Query.TryGetValue("a", out string? v) ? v : null;
            cookie = req.GetCookie("session");
            return res.WriteAsync("ok");
        });

        await server.RawAsync(
            "GET /p?a=1&b=2 HTTP/1.1\r\nHost: a\r\nCookie: session=xyz\r\nConnection: close\r\n\r\n");
        Assert.Equal("1", value);
        Assert.Equal("xyz", cookie);
    }

    [Fact]
    public async Task HeadRequestSuppressesBody()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            res.ContentLength = 4;
            return res.Body.WriteAsync(Encoding.UTF8.GetBytes("abcd")).AsTask();
        });

        string response = await server.RawAsync(
            "HEAD / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", timeoutMs: 1500);
        Assert.Contains("Content-Length: 4", response);
        Assert.DoesNotContain("abcd", response);
    }
}
