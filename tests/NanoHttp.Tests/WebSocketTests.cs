using System.Net.WebSockets;
using System.Text;
using NanoHttp;
using NanoHttp.Http;
using Xunit;

namespace NanoHttp.Tests;

public class WebSocketTests
{
    [Fact]
    public async Task WebSocketEchoWorks()
    {
        var server = new NanoHttpServer();
        server.Handler = async (req, res) =>
        {
            if (!req.IsWebSocketRequest)
            {
                await res.WriteAsync("not ws");
                return;
            }

            using WebSocket socket = await req.AcceptWebSocketAsync();
            byte[] buffer = new byte[1024];
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            string text = Encoding.UTF8.GetString(buffer, 0, result.Count);
            byte[] echo = Encoding.UTF8.GetBytes("echo:" + text);
            await socket.SendAsync(echo, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        };
        server.Listen(System.Net.IPAddress.Loopback, 0);
        await server.StartAsync();
        try
        {
            int port = server.BoundEndpoints[0].Port;
            using var client = new ClientWebSocket();
            await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);

            await client.SendAsync(Encoding.UTF8.GetBytes("hi"), WebSocketMessageType.Text, true, CancellationToken.None);
            byte[] receiveBuffer = new byte[1024];
            WebSocketReceiveResult received = await client.ReceiveAsync(receiveBuffer, CancellationToken.None);
            Assert.Equal("echo:hi", Encoding.UTF8.GetString(receiveBuffer, 0, received.Count));
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(2));
            await server.DisposeAsync();
        }
    }
}
