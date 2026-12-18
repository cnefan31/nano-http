using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NanoHttp.Mcp;
using Xunit;

namespace NanoHttp.Mcp.Tests;

/// <summary>2026-07-28 <c>subscriptions/listen</c> 与通知广播测试。</summary>
public class SubscriptionTests
{
    private static StringContent Json(string body)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        return content;
    }

    [Fact]
    public async Task ListenAcknowledgesAndReceivesBroadcast()
    {
        await using TestHost host = await TestHost.StartAsync(s =>
        {
            s.AddTool(new McpTool
            {
                Name = "echo",
                Handler = ctx => ValueTask.FromResult(McpToolResult.Text(ctx.GetString("text") ?? "")),
            });
        });

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        string meta = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";
        string body = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"subscriptions/listen\",\"params\":{\"_meta\":"
            + meta + ",\"notifications\":{\"toolsListChanged\":true}}}";

        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl) { Content = Json(body) };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation(McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28);
        request.Headers.TryAddWithoutValidation(McpProtocol.HeaderMethod, "subscriptions/listen");

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using Stream stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        // 第一帧：acknowledged，带 subscriptionId = 7。
        string? ack = await ReadDataLineAsync(reader);
        Assert.NotNull(ack);
        Assert.Contains("notifications/subscriptions/acknowledged", ack);
        Assert.Contains("\"io.modelcontextprotocol/subscriptionId\":7", ack);

        // 触发广播。
        await host.Mcp.NotifyAsync(McpNotificationKind.ToolsListChanged);

        string? notification = await ReadDataLineAsync(reader);
        Assert.NotNull(notification);
        Assert.Contains("notifications/tools/list_changed", notification);
        Assert.Contains("\"io.modelcontextprotocol/subscriptionId\":7", notification);
    }

    [Fact]
    public async Task ListenFiltersOutUnsubscribedTypes()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddTool(new McpTool
        {
            Name = "echo",
            Handler = ctx => ValueTask.FromResult(McpToolResult.Text("ok")),
        }));

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        string meta = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";
        // 只订阅 promptsListChanged
        string body = "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"subscriptions/listen\",\"params\":{\"_meta\":"
            + meta + ",\"notifications\":{\"promptsListChanged\":true}}}";

        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl) { Content = Json(body) };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation(McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28);
        request.Headers.TryAddWithoutValidation(McpProtocol.HeaderMethod, "subscriptions/listen");

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await using Stream stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        string? ack = await ReadDataLineAsync(reader);
        Assert.Contains("acknowledged", ack!);

        // 广播 tools/list_changed：不应收到（未订阅）。
        await host.Mcp.NotifyAsync(McpNotificationKind.ToolsListChanged);
        // 广播 prompts/list_changed：应收到。
        await host.Mcp.NotifyAsync(McpNotificationKind.PromptsListChanged);

        string? next = await ReadDataLineAsync(reader);
        Assert.NotNull(next);
        Assert.Contains("notifications/prompts/list_changed", next);
        Assert.DoesNotContain("tools/list_changed", next);
    }

    private static async Task<string?> ReadDataLineAsync(StreamReader reader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!cts.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cts.Token);
            if (line is null) return null;
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return line[6..];
        }
        return null;
    }
}
