using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Http;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>路由参数在真实 HTTP 连接上的端到端行为（issue #1 第 1 项）。</summary>
public class RouteValuesE2ETests
{
    private static async Task<(NanoWebServer Web, int Port)> StartAsync()
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.MapGet("/", (_, res) => res.WriteAsync("root"));
        web.MapGet("/api/items/special", (_, res) => res.WriteAsync("literal-special"));
        web.MapGet("/api/items/{id}", (req, res) =>
            res.WriteAsync($"item:{req.RouteValues["id"]}:{req.RouteValues.Count}"));
        web.MapGet("/api/{tenant}/tags/{tag}", (req, res) =>
            res.WriteAsync($"tag:{req.RouteValues["tenant"]}/{req.RouteValues["tag"]}"));
        web.MapPut("/api/items/{id}", (req, res) => res.WriteAsync($"put:{req.RouteValues["id"]}"));
        web.MapGet("/api/typed/{id}/{flag}", (req, res) =>
            res.WriteAsync($"typed:{req.GetRouteValue<int>("id")}:{req.GetRouteValue<bool>("flag")}:{req.GetRouteValue<Guid>("id") == Guid.Empty}"));
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    private static async Task<string> RawAsync(int port, string request, int timeoutMs = 3000)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        var sb = new StringBuilder();
        byte[] buffer = new byte[4096];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        return sb.ToString();
    }

    [Fact]
    public async Task RouteValuesReachHandler()
    {
        var (web, port) = await StartAsync();
        try
        {
            string r1 = await RawAsync(port, "GET /api/items/42 HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("item:42:1", r1);

            string r2 = await RawAsync(port, "GET /api/acme/tags/blue HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("tag:acme/blue", r2);

            string r3 = await RawAsync(port, "PUT /api/items/7 HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("put:7", r3);

            string r4 = await RawAsync(port, "GET /api/items/special HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("literal-special", r4);

            string r5 = await RawAsync(port, "GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("root", r5);

            string r6 = await RawAsync(port, "GET /api/typed/42/true HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.Contains("typed:42:True:True", r6);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task RouteValuesDoNotLeakAcrossKeepAliveRequests()
    {
        var (web, port) = await StartAsync();
        try
        {
            // 同一连接：先命中带参数路由，再命中无参数路由，再命中另一个参数路由
            string responses = await RawAsync(port,
                "GET /api/items/42 HTTP/1.1\r\nHost: a\r\n\r\n" +
                "GET / HTTP/1.1\r\nHost: a\r\n\r\n" +
                "GET /api/items/99 HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");

            Assert.Contains("item:42:1", responses);
            Assert.Contains("root", responses);
            Assert.Contains("item:99:1", responses);
            Assert.DoesNotContain("item:42", responses.Substring(responses.IndexOf("root", StringComparison.Ordinal)));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task ParameterRouteWrongMethodReturns405()
    {
        var (web, port) = await StartAsync();
        try
        {
            string r = await RawAsync(port, "DELETE /api/items/42 HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 405", r);
            Assert.Contains("Allow:", r);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }
}
