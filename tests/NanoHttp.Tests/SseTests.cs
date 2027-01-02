using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp.Server;
using NanoHttp.Server.Http;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>SSE 写出与断连感知（issue #1 第 3 项）测试。</summary>
public class SseTests
{
    private static async Task<(NanoWebServer Web, int Port)> StartAsync(
        NanoHttp.Server.Routing.RequestHandler handler)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.MapGet("/events", handler);
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    [Fact]
    public async Task SseEventFormattingIncludesIdEventRetryAndMultilineData()
    {
        var (web, port) = await StartAsync(async (req, res) =>
        {
            await res.StartSseAsync(req.RequestAborted);
            await res.WriteSseAsync("line1\nline2", @event: "update", id: "7", retry: 1000, ct: req.RequestAborted);
            await res.WriteSseCommentAsync("ping", req.RequestAborted);
            await res.CompleteAsync(req.RequestAborted);
        });
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"));

            using var cts = new CancellationTokenSource(3000);
            var sb = new StringBuilder();
            byte[] buf = new byte[4096];
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(buf, cts.Token);
                    if (n == 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
            }
            catch (OperationCanceledException) { }

            string body = sb.ToString();
            Assert.Contains("Content-Type: text/event-stream", body);
            Assert.Contains("Cache-Control: no-cache", body);
            Assert.Contains("id: 7\n", body);
            Assert.Contains("event: update\n", body);
            Assert.Contains("retry: 1000\n", body);
            Assert.Contains("data: line1\ndata: line2\n", body);
            Assert.Contains(": ping\n", body);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task DisconnectIsDetectedByRequestAbortedAndWriteSseAsync()
    {
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;

        var (web, port) = await StartAsync(async (req, res) =>
        {
            string? lastId = req.LastEventId();
            using var reg = req.RegisterDisconnect(() => disconnected.TrySetResult("callback:" + (lastId ?? "none")));

            await res.StartSseAsync(req.RequestAborted);
            for (int i = 0; i < 200; i++)
            {
                if (!await res.WriteSseAsync($"tick-{i}", id: i.ToString(), ct: req.RequestAborted))
                {
                    disconnected.TrySetResult("write-false:" + (lastId ?? "none"));
                    return;
                }
                Interlocked.Increment(ref writes);
                await Task.Delay(40, req.RequestAborted);
            }
        });
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "GET /events HTTP/1.1\r\nHost: a\r\nLast-Event-ID: 3\r\n\r\n"));

            // 读到第一帧数据后主动关闭连接，模拟客户端取消 SSE
            byte[] buf = new byte[4096];
            int n = await stream.ReadAsync(buf, 0, buf.Length);
            Assert.Contains("data: tick-0", Encoding.UTF8.GetString(buf, 0, n));
            socket.Shutdown(SocketShutdown.Both);
            socket.Dispose();

            Task winner = await Task.WhenAny(disconnected.Task, Task.Delay(3000));
            Assert.Same(disconnected.Task, winner);
            Assert.Contains(":3", await disconnected.Task);
            Assert.True(writes < 200, "服务端应在断连后停止推送循环");
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task WaitForDisconnectAsyncCompletesWhenClientCloses()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (web, port) = await StartAsync(async (req, res) =>
        {
            await res.StartSseAsync(req.RequestAborted);
            await res.WriteSseAsync("ready", ct: req.RequestAborted);
            await req.WaitForDisconnectAsync();
            done.TrySetResult();
        });
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /events HTTP/1.1\r\nHost: a\r\n\r\n"));
            byte[] buf = new byte[1024];
            using var readCts = new CancellationTokenSource(3000);
            int read = await stream.ReadAsync(buf.AsMemory(), readCts.Token);
            Assert.True(read > 0);
            socket.Shutdown(SocketShutdown.Both);
            socket.Dispose();

            Task winner = await Task.WhenAny(done.Task, Task.Delay(3000));
            Assert.Same(done.Task, winner);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }
}
