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
    // ---------------- B1：Content-Length 少写 ----------------

    [Fact]
    public async Task UnderwrittenContentLengthAbortsConnection()
    {
        int requests = 0;
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            Interlocked.Increment(ref requests);
            if (req.Path == "/short")
            {
                res.ContentLength = 100;
                // 只写 5 字节就返回：声明 100，实际 5
                return res.Body.WriteAsync(Encoding.UTF8.GetBytes("hello")).AsTask();
            }
            return res.WriteAsync("ok");
        });

        // 用一个连接发两个请求：第一个少写必须导致连接废弃，第二个不得被服务
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /short HTTP/1.1\r\nHost: a\r\n\r\n"));

        using var cts = new CancellationTokenSource(3000);
        var sb = new StringBuilder();
        byte[] buf = new byte[1024];
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buf, cts.Token);
                if (read == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, read));
            }
        }
        catch (OperationCanceledException) { }

        Assert.Contains("Content-Length: 100", sb.ToString());
        Assert.Contains("hello", sb.ToString());
        // 连接被废弃：第二请求没法在同一连接上被服务
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /next HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"));
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task OverwrittenContentLengthStillThrows()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            res.ContentLength = 4;
            return res.Body.WriteAsync(Encoding.UTF8.GetBytes("abcdefgh")).AsTask();
        });

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.DoesNotContain("abcdefgh", response);
    }

    [Fact]
    public async Task HeadWithContentLengthIsNotAffectedByUnderwriteCheck()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            res.ContentLength = 100;
            return Task.CompletedTask;   // HEAD：不写体，但声明了 CL
        });

        string response = await server.RawAsync(
            "HEAD / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", timeoutMs: 1500);
        Assert.Contains("Content-Length: 100", response);
        Assert.Contains("200", response);
    }

    [Fact]
    public async Task ChunkedResponseIsNotAffectedByUnderwriteCheck()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            // 不设 ContentLength → chunked
            await res.Body.WriteAsync(Encoding.UTF8.GetBytes("part"));
            await res.CompleteAsync();
        });

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("Transfer-Encoding: chunked", response);
        Assert.Contains("4\r\npart", response);
    }

    // ---------------- B2：chunked 体上限 ----------------

    [Fact]
    public async Task ChunkedRequestBodyExceedingLimitIsRejectedWith413()
    {
        await using var server = await TestServer.StartAsync(
            async (req, res) =>
            {
                // handler 读完全部请求体（直到 0）；超限时体泵会抛 413
                byte[] buf = new byte[8192];
                while (await req.InputStream.ReadAsync(buf) > 0) { }
                await res.WriteAsync("ok");
            },
            o => o.Limits.MaxRequestBodySize = 1024);

        // 发送 2KB chunked 体
        var body = new StringBuilder();
        body.Append("POST /x HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        body.Append("400\r\n");
        body.Append(new string('a', 1024));
        body.Append("\r\n");
        body.Append("400\r\n");
        body.Append(new string('b', 1024));
        body.Append("\r\n0\r\n\r\n");

        string response = await server.RawAsync(body.ToString(), timeoutMs: 3000);
        Assert.Contains("413", response);
        Assert.Contains("Connection: close", response);
    }

    [Fact]
    public async Task ContentLengthBodyExceedingLimitIsRejectedWith413()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.Limits.MaxRequestBodySize = 100);

        string response = await server.RawAsync(
            "POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 200\r\nConnection: close\r\n\r\n" + new string('a', 200));
        Assert.Contains("413", response);
    }

    // ---------------- B3：未读请求体不得挂死 ----------------

    [Fact]
    public async Task UnreadRequestBodyDoesNotHangConnection()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),   // 完全不读请求体
            o => o.Limits.MaxRequestBodySize = 4 * 1024 * 1024);

        // 发 1MB 体但不读 → 修好后应在有限时间内结束并断连
        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);

        const int Size = 1024 * 1024;
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: {Size}\r\n\r\n"));
        byte[] chunk = new byte[16 * 1024];
        Array.Fill(chunk, (byte)'x');

        using var cts = new CancellationTokenSource(8000);
        try
        {
            for (int sent = 0; sent < Size; sent += chunk.Length)
            {
                await stream.WriteAsync(chunk, cts.Token);
            }

            byte[] buf = new byte[1024];
            while (true)
            {
                int read = await stream.ReadAsync(buf, cts.Token);
                if (read == 0) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* 服务端关连接导致 reset：预期 */ }

        // 服务器应仍在接受新连接
        string second = await server.RawAsync("GET /x HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("200", second);
    }

    [Fact]
    public async Task UnreadRequestBodyRepeatedDoesNotExhaustServer()
    {
        // B3 的验收口径：未读 1MB 体 × 20 次，无挂死、无连接泄漏，服务持续可用。
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"),
            o => o.Limits.MaxRequestBodySize = 4 * 1024 * 1024);

        const int Size = 1024 * 1024;
        byte[] chunk = new byte[16 * 1024];
        Array.Fill(chunk, (byte)'y');

        for (int round = 0; round < 20; round++)
        {
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp);
            await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
            using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);

            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: {Size}\r\n\r\n"));

            using var cts = new CancellationTokenSource(5000);
            try
            {
                for (int sent = 0; sent < Size; sent += chunk.Length)
                {
                    await stream.WriteAsync(chunk, cts.Token);
                }
                byte[] b = new byte[256];
                while (await stream.ReadAsync(b, cts.Token) > 0) { }
            }
            catch (OperationCanceledException) { Assert.Fail($"第 {round} 轮挂死"); }
            catch (IOException) { /* 服务端关连接 */ }
        }

        Assert.Equal(0, server.Server.ConnectionCount);
        string last = await server.RawAsync("GET /x HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("200", last);
    }
    // ---------------- B4：响应头 CRLF 注入 ----------------

    [Fact]
    public void HeaderValueWithCrLfIsRejected()
    {
        var headers = new NanoHeaderCollection();
        Assert.Throws<ArgumentException>(() => headers["X-Test"] = "a\r\nX-Injected: 1");
        Assert.Throws<ArgumentException>(() => headers.Add("X-Test", "a\nb"));
        Assert.Throws<ArgumentException>(() => headers.Set("X-Test", "a\0b"));
    }

    [Fact]
    public void HeaderNameWithInvalidTokenCharsIsRejected()
    {
        var headers = new NanoHeaderCollection();
        Assert.Throws<ArgumentException>(() => headers["Bad Name"] = "1");
        Assert.Throws<ArgumentException>(() => headers["X-Bad:\r\n"] = "1");
    }

    [Fact]
    public void ValidHeaderNameAndValueStillWork()
    {
        var headers = new NanoHeaderCollection();
        headers["X-Ok"] = "value with spaces; and=chars/1";
        headers.Add("Set-Cookie", "a=b; Path=/");
        Assert.Equal("value with spaces; and=chars/1", headers["X-Ok"]);
        Assert.Single(headers.GetValues("Set-Cookie"));
    }

    [Fact]
    public async Task HeaderInjectionAttemptInHandlerFailsLoudly()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            // 模拟上层把 URL 解码后的输入放进响应头
            res.Headers["Location"] = "/next?x=a\r\nX-Injected: 1";
            return res.WriteAsync("ok");
        });

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.DoesNotContain("X-Injected", response);
    }

    // ---------------- B5：WebSocket 升级校验 ----------------

    [Fact]
    public async Task WebSocketUpgradeWithoutUpgradeHeaderIsRejected()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("unexpected"),
            o => { });

        // 缺 Upgrade: websocket（但带 WebSocket 必需头）
        string response = await server.RawAsync(
            "GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
        Assert.DoesNotContain("101", response);
    }

    [Fact]
    public async Task WebSocketUpgradeWithBodyIsRejected()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            throw new InvalidOperationException("handler 不该被调用：带体的升级应在握手处拒绝");
        });

        string response = await server.RawAsync(
            "POST /ws HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" +
            "Content-Length: 4\r\n\r\nbody");
        Assert.DoesNotContain("101", response);
    }

    [Fact]
    public async Task WebSocketUpgradeWithBadKeyIsRejected()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("x"));

        string response = await server.RawAsync(
            "GET /ws HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: not-a-valid-key\r\nSec-WebSocket-Version: 13\r\n\r\n");
        Assert.DoesNotContain("101", response);
    }

    // ---------------- B6：HEAD / 304 响应框架 ----------------

    [Fact]
    public async Task HeadResponseWithoutExplicitContentLengthIsNotZero()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
            res.WriteAsync("hello world"));

        string response = await server.RawAsync(
            "HEAD /h HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", timeoutMs: 1500);
        Assert.Contains("200", response);
        // 不该是之前那个框架错误给出的 CL:0
        Assert.DoesNotContain("Content-Length: 0", response);
        Assert.DoesNotContain("hello world", response);
    }

    [Fact]
    public async Task NotModifiedResponseHasNoContentLength()
    {
        await using var server = await TestServer.StartAsync((req, res) =>
        {
            res.StatusCode = 304;
            return res.CompleteAsync().AsTask();
        });

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("304", response);
        Assert.DoesNotContain("Content-Length", response);
    }

    [Fact]
    public async Task NoContentResponseHasNoContentLength()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteNoContentAsync());

        string response = await server.RawAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("204", response);
        Assert.DoesNotContain("Content-Length", response);
    }

    // ---------------- B7：trailer 限额 ----------------

    [Fact]
    public async Task HugeTrailerIsRejected()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            byte[] b = new byte[4096];
            while (await req.InputStream.ReadAsync(b) > 0) { }
            await res.WriteAsync("ok");
        });

        // 300 行 trailer（超 MaxTrailerLines=100）
        var sb = new StringBuilder();
        sb.Append("POST /x HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        sb.Append("0\r\n");
        for (int i = 0; i < 300; i++) sb.Append($"X-T{i}: v{i}\r\n");
        sb.Append("\r\n");

        string response = await server.RawAsync(sb.ToString(), timeoutMs: 3000);
        // trailer 超限沿用 TooManyHeaders → 431（与头数超限同一语义）
        Assert.Contains("431", response);
    }

    // ---------------- B8：Transfer-Encoding 合并校验 ----------------

    [Fact]
    public async Task MultipleTransferEncodingHeadersAreMerged()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            byte[] b = new byte[1024];
            while (await req.InputStream.ReadAsync(b) > 0) { }
            await res.WriteAsync("ok");
        });

        // chunked 后跟空值 TE 头：合并后仍在末尾 → 200（与 Kestrel 一致）
        string response = await server.RawAsync(
            "POST /x HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n" +
            "Transfer-Encoding: \r\nConnection: close\r\n\r\n0\r\n\r\n");
        Assert.Contains("200", response);
    }

    [Fact]
    public async Task NonFinalTransferEncodingIsRejected()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("ok"));

        // chunked 之后又跟 gzip：最终编码非 chunked → 400
        string response = await server.RawAsync(
            "POST /x HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n" +
            "Transfer-Encoding: gzip\r\nConnection: close\r\n\r\n");
        Assert.Contains("400", response);
    }

    // ---------------- B10：100-continue 异步 ----------------

    [Fact]
    public async Task ExpectContinueStillGets100Continue()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            byte[] b = new byte[1024];
            int n = await req.InputStream.ReadAsync(b);
            await res.WriteAsync("got:" + n);
        });

        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);

        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "POST /x HTTP/1.1\r\nHost: a\r\nExpect: 100-continue\r\nContent-Length: 5\r\nConnection: close\r\n\r\n"));

        using var cts = new CancellationTokenSource(3000);
        byte[] buf = new byte[1024];
        int read = await stream.ReadAsync(buf, cts.Token);
        string first = Encoding.ASCII.GetString(buf, 0, read);
        Assert.Contains("100", first);

        await stream.WriteAsync(Encoding.ASCII.GetBytes("hello"));
        var sb = new StringBuilder();
        while (true)
        {
            int n = await stream.ReadAsync(buf, cts.Token);
            if (n == 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
        }
        Assert.Contains("got:5", sb.ToString());
    }

    // ---------------- 上游安全补丁 backport（PR #70578 / PR #66671） ----------------

    // 上游 HttpParsingData.FragmentRequestTargetData（dotnet/aspnetcore PR #70578）
    public static IEnumerable<object[]> FragmentRequestTargetData
        => from target in new[] { "/#", "/a#b?q=v", "/a?q=v#", "/%61#b", "/%61?q=v#" }
           from version in new[] { "HTTP/1.0", "HTTP/1.1" }
           select new object[] { target, version };

    [Theory]
    [MemberData(nameof(FragmentRequestTargetData))]
    public async Task LiteralFragmentInOriginFormTargetIsRejected(string target, string version)
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        string response = await server.RawAsync($"GET {target} {version}\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
    }

    [Theory]
    [MemberData(nameof(FragmentRequestTargetData))]
    public async Task LiteralFragmentInAbsoluteFormTargetIsRejected(string target, string version)
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        string response = await server.RawAsync($"GET http://localhost{target} {version}\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
    }

    [Fact]
    public async Task EncodedFragmentInTargetIsAccepted()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync(req.Target));
        // %23 不是字面量 #，必须放行（上游 PR #70578 的 EncodedFragmentInRequestTarget_Accepted）
        foreach (string target in new[] { "/%23", "/a?q=%23", "http://localhost/%23", "http://localhost/a?q=%23" })
        {
            string response = await server.RawAsync($"GET {target} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200", response);
        }
    }

    [Fact]
    public async Task AllowFragmentInRequestTargetOptionRestoresOldBehavior()
    {
        await using var server = await TestServer.StartAsync(
            (req, res) => res.WriteAsync("target:" + req.Target),
            options => options.AllowFragmentInRequestTarget = true);

        string response = await server.RawAsync("GET /a#b?q=v HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", response);
    }

    [Fact]
    public async Task OptionsAsteriskIsNotRejectedByFragmentCheck()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        string response = await server.RawAsync("OPTIONS * HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", response);
    }

    [Fact]
    public async Task ContentLengthPlusTransferEncodingClosesConnectionByDefault()
    {
        int handled = 0;
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            Interlocked.Increment(ref handled);
            byte[] b = new byte[16];
            int n = await req.InputStream.ReadAsync(b);
            await res.WriteAsync("len:" + n);
        });

        // 上游 PR #66671（v10.0.14）：CL+TE 并存时按 TE 处理当前请求，但响应后关闭连接，
        // 即使客户端显式请求 keep-alive 也不能复用，管道里的下一个请求不得被当作独立请求解析。
        string response = await server.RawAsync(
            "POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 999\r\nTransfer-Encoding: chunked\r\nConnection: keep-alive\r\n\r\n" +
            "2\r\nhi\r\n0\r\n\r\n" +
            "GET /x HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");

        Assert.Contains("HTTP/1.1 200", response);
        Assert.Contains("Connection: close", response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("len:2", response);
        Assert.DoesNotContain("len:0", response);   // 第二个请求未被执行
        Assert.Equal(1, Volatile.Read(ref handled));
    }

    [Fact]
    public async Task RepeatedLiteralFragmentOnKeepAliveIsStillRejected()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));
        // 第一次 /ok 进 target 缓存，接着两次 /ok#x：每次都必须过 '#' 检查（不被缓存跳过）
        string response = await server.RawAsync(
            "GET /ok HTTP/1.1\r\nHost: a\r\n\r\n" +
            "GET /ok#x HTTP/1.1\r\nHost: a\r\n\r\n" +
            "GET /ok#x HTTP/1.1\r\nHost: a\r\n\r\n", timeoutMs: 2000);
        Assert.Contains("HTTP/1.1 200", response);
        Assert.Contains("HTTP/1.1 400", response);
    }

    [Fact]
    public async Task MalformedSecondRequestOnKeepAliveStillReceives400()
    {
        await using var server = await TestServer.StartAsync((req, res) => res.WriteAsync("ok"));

        using var socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await socket.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
        byte[] buf = new byte[4096];

        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /ok HTTP/1.1\r\nHost: a\r\n\r\n"));
        int first = await stream.ReadAsync(buf, new CancellationTokenSource(3000).Token);
        Assert.Contains("200 OK", Encoding.ASCII.GetString(buf, 0, first));

        // 第二个请求头里 Content-Length 非法：必须回 400，而不是因为上一请求的 _responseStarted 残留而静默 EOF。
        await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /ok HTTP/1.1\r\nHost: a\r\nContent-Length: abc\r\n\r\n"));
        using var cts = new CancellationTokenSource(3000);
        var sb = new StringBuilder();
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        Assert.StartsWith("HTTP/1.1 400", sb.ToString());
    }

    [Fact]
    public async Task AllowKeepAliveAfterClTeOptionRestoresKeepAlive()
    {
        await using var server = await TestServer.StartAsync(async (req, res) =>
        {
            byte[] b = new byte[16];
            int n = await req.InputStream.ReadAsync(b);
            await res.WriteAsync("len:" + n);
        }, options => options.AllowKeepAliveAfterClTe = true);

        string response = await server.RawAsync(
            "POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 999\r\nTransfer-Encoding: chunked\r\n\r\n" +
            "2\r\nhi\r\n0\r\n\r\n" +
            "POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc",
            timeoutMs: 2000);

        Assert.Contains("Connection: keep-alive", response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("len:2", response);
        Assert.Contains("len:3", response);
    }
}
