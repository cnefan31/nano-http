using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp.Server;
using NanoHttp.Server.Middleware;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>静态托管 rewrite / redirect / SPA fallback（issue #1 第 6 项）测试。</summary>
public class StaticFileOptionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nanohttp-static-" + Guid.NewGuid().ToString("N"));

    public StaticFileOptionsTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "index.html"), "<html>SPA-INDEX</html>");
        File.WriteAllText(Path.Combine(_root, "app.js"), "console.log('app');");
        File.WriteAllText(Path.Combine(_root, ".secret"), "hidden");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<(NanoWebServer Web, int Port)> StartAsync(StaticFileOptions options)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.UseStaticFiles("/", _root, options);
        web.MapGet("/api/ping", (_, res) => res.WriteAsync("pong"));
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    private static async Task<string> GetAsync(int port, string target, string? accept = null,
        string? fetchDest = null, int timeoutMs = 3000)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var stream = new NetworkStream(socket, ownsSocket: false);

        var sb = new StringBuilder();
        sb.Append($"GET {target} HTTP/1.1\r\nHost: a\r\nConnection: close\r\n");
        if (accept is not null) sb.Append($"Accept: {accept}\r\n");
        if (fetchDest is not null) sb.Append($"Sec-Fetch-Dest: {fetchDest}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));

        using var cts = new CancellationTokenSource(timeoutMs);
        var outSb = new StringBuilder();
        byte[] buf = new byte[4096];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                outSb.Append(Encoding.UTF8.GetString(buf, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        return outSb.ToString();
    }

    private static StaticFileOptions DefaultOptions() => new()
    {
        Rewrites =
        [
            new StaticFileRewriteRule
            {
                Path = "/_next/static/chunks/manifest.txt",
                RewriteTo = "/index.html",
            },
            new StaticFileRewriteRule
            {
                Path = "/old-page",
                RedirectTo = "/dashboard",
                RedirectStatusCode = 301,
            },
        ],
        FallbackFile = "/index.html",
    };

    [Fact]
    public async Task ExactRewriteServesTargetFile()
    {
        var (web, port) = await StartAsync(DefaultOptions());
        try
        {
            string r = await GetAsync(port, "/_next/static/chunks/manifest.txt");
            Assert.Contains("200 OK", r);
            Assert.Contains("SPA-INDEX", r);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task ExactRedirectReturnsLocationAndStatus()
    {
        var (web, port) = await StartAsync(DefaultOptions());
        try
        {
            string r = await GetAsync(port, "/old-page");
            Assert.Contains("301 Moved Permanently", r);
            Assert.Contains("Location: /dashboard", r);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("http://evil.example")]
    public async Task OpenRedirectIsRejected(string target)
    {
        var options = new StaticFileOptions
        {
            Rewrites = [new StaticFileRewriteRule { Path = "/bad", RedirectTo = target }],
        };
        var (web, port) = await StartAsync(options);
        try
        {
            string r = await GetAsync(port, "/bad");
            Assert.Contains("400", r);
            Assert.DoesNotContain("Location:", r);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task BrowserNavigationFallsBackToIndexHtml()
    {
        var (web, port) = await StartAsync(DefaultOptions());
        try
        {
            string r = await GetAsync(port, "/dashboard/settings",
                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", "document");
            Assert.Contains("200 OK", r);
            Assert.Contains("SPA-INDEX", r);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task NonNavigationAndDottedPathsDoNotFallBack()
    {
        var (web, port) = await StartAsync(DefaultOptions());
        try
        {
            Assert.Contains("404", await GetAsync(port, "/dashboard/settings", "application/json", "empty"));
            Assert.Contains("404", await GetAsync(port, "/dashboard/settings"));   // curl */*，无 Sec-Fetch-Dest
            Assert.Contains("404", await GetAsync(port, "/missing.js", "text/html,application/xhtml+xml", "document"));
            Assert.Contains("404", await GetAsync(port, "/api/notfound", "text/html,application/xhtml+xml", "empty"));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task SecurityProtectionsStillApply()
    {
        var (web, port) = await StartAsync(DefaultOptions());
        try
        {
            Assert.Contains("403", await GetAsync(port, "/.secret"));
            Assert.Contains("403", await GetAsync(port, "/..%2f..%2fetc%2fpasswd"));
            // 已存在的静态文件照常服务
            Assert.Contains("console.log('app');", await GetAsync(port, "/app.js"));
            // 业务路由仍可达
            Assert.Contains("pong", await GetAsync(port, "/api/ping"));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task CustomFallbackPredicateIsRespected()
    {
        var options = new StaticFileOptions
        {
            FallbackFile = "/index.html",
            FallbackPredicate = req => req.Path.StartsWith("/app", StringComparison.OrdinalIgnoreCase),
        };
        var (web, port) = await StartAsync(options);
        try
        {
            Assert.Contains("SPA-INDEX", await GetAsync(port, "/app/home"));
            Assert.Contains("404", await GetAsync(port, "/other/home", "text/html,application/xhtml+xml", "document"));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }
}
