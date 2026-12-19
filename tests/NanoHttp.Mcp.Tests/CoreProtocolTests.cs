using System.Text;
using System.Text.Json;
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;
using Xunit;

namespace NanoHttp.Mcp.Tests;

/// <summary>传输无关的核心协议测试：分页、日志阈值、资源订阅、stdio 通知。</summary>
public class CoreProtocolTests
{
    [Fact]
    public async Task PaginationReturnsCursorAndSecondPage()
    {
        await using TestHost host = await TestHost.StartAsync(s =>
        {
            s.PageSize = 2;
            for (int i = 0; i < 5; i++)
            {
                int index = i;
                s.AddTool(new McpTool
                {
                    Name = $"t{index}",
                    Handler = _ => ValueTask.FromResult(McpToolResult.Text("ok")),
                });
            }
        });

        (_, string page1, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""");
        using JsonDocument doc1 = JsonDocument.Parse(page1);
        JsonElement result1 = doc1.RootElement.GetProperty("result");
        Assert.Equal(2, result1.GetProperty("tools").GetArrayLength());
        Assert.Equal("2", result1.GetProperty("nextCursor").GetString());

        (_, string page2, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"cursor":"2"}}""");
        using JsonDocument doc2 = JsonDocument.Parse(page2);
        JsonElement result2 = doc2.RootElement.GetProperty("result");
        Assert.Equal(2, result2.GetProperty("tools").GetArrayLength());
        Assert.Equal("4", result2.GetProperty("nextCursor").GetString());

        (_, string page3, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"cursor":"4"}}""");
        using JsonDocument doc3 = JsonDocument.Parse(page3);
        JsonElement result3 = doc3.RootElement.GetProperty("result");
        Assert.Equal(1, result3.GetProperty("tools").GetArrayLength());
        Assert.False(result3.TryGetProperty("nextCursor", out _));
    }

    [Fact]
    public async Task LoggingSetLevelGatesNotificationsWithinSession()
    {
        // logging/setLevel 是握手时代的会话级状态：必须开会话（EnableSessions）才持久。
        await using TestHost host = await TestHost.StartAsync(s =>
        {
            s.AddTool(new McpTool
            {
                Name = "log",
                Handler = async ctx =>
                {
                    await ctx.Log!(McpLogLevel.Debug, "test", null, ctx.CancellationToken);
                    await ctx.Log!(McpLogLevel.Error, "test", null, ctx.CancellationToken);
                    return McpToolResult.Text("done");
                },
            });
        }, o => o.EnableSessions = true);

        // initialize 拿会话 ID
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var init = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}""",
                Encoding.UTF8, "application/json"),
        };
        init.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        using HttpResponseMessage initResponse = await client.SendAsync(init);
        string sessionId = initResponse.Headers.GetValues(McpProtocol.HeaderSessionId).First();

        // 默认阈值 info：debug 应被丢弃，error 保留。
        (_, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"log","arguments":{},"_meta":{"progressToken":"p1"}}}""",
            (McpProtocol.HeaderSessionId, sessionId));
        Assert.Contains("notifications/message", body);
        Assert.Contains("\"level\":\"error\"", body);
        Assert.DoesNotContain("\"level\":\"debug\"", body);

        // logging/setLevel 调到 debug 后，debug 也应发出（同一会话）。
        (_, string setLevel, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":3,"method":"logging/setLevel","params":{"level":"debug"}}""",
            (McpProtocol.HeaderSessionId, sessionId));
        Assert.Contains("\"result\":{}", setLevel);

        (_, string body2, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"log","arguments":{},"_meta":{"progressToken":"p2"}}}""",
            (McpProtocol.HeaderSessionId, sessionId));
        Assert.Contains("\"level\":\"debug\"", body2);
        Assert.Contains("\"level\":\"error\"", body2);
    }

    [Fact]
    public async Task ModernEnvelopeLogLevelIsPerRequest()
    {
        // 2026-07-28：日志级别改为每请求 _meta["io.modelcontextprotocol/logLevel"]，无会话状态。
        await using TestHost host = await TestHost.StartAsync(s => s.AddTool(new McpTool
        {
            Name = "log",
            Handler = async ctx =>
            {
                await ctx.Log!(McpLogLevel.Debug, "test", null, ctx.CancellationToken);
                return McpToolResult.Text("done");
            },
        }));

        string metaDebug = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/logLevel":"debug"}""";
        string metaNoLevel = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";

        string requestDebug = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"log\",\"arguments\":{},\"_meta\":"
            + metaDebug + "}}";
        (_, string withLevel, _) = await PostAsync(host, requestDebug,
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "tools/call"),
            (McpProtocol.HeaderName, "log"));
        Assert.Contains("\"level\":\"debug\"", withLevel);

        string requestNoLevel = "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"log\",\"arguments\":{},\"_meta\":"
            + metaNoLevel + "}}";
        (_, string withoutLevel, _) = await PostAsync(host, requestNoLevel,
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "tools/call"),
            (McpProtocol.HeaderName, "log"));
        Assert.DoesNotContain("\"level\":\"debug\"", withoutLevel);
    }

    [Fact]
    public async Task LoggingSetLevelRejectsUnknownLevel()
    {
        await using TestHost host = await TestHost.StartAsync(_ => { });

        (_, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"logging/setLevel","params":{"level":"verbose"}}""");
        Assert.Contains("-32602", body);
        Assert.Contains("未知日志级别", body);
    }

    [Fact]
    public async Task ResourceSubscribeAndUnsubscribeAccepted()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddResource(
            new McpResource { Uri = "test://x", Name = "x" },
            (uri, _) => ValueTask.FromResult(McpResourceContent.FromText(uri, "v"))));

        (_, string sub, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"resources/subscribe","params":{"uri":"test://x"}}""");
        Assert.Contains("\"result\":{}", sub);

        (_, string missing, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"resources/subscribe","params":{}}""");
        Assert.Contains("-32602", missing);

        // 现代协议下 resources/subscribe 已移除 → -32601
        (int status, string modern, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":3,"method":"resources/subscribe","params":{"uri":"test://x","_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""",
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "resources/subscribe"),
            (McpProtocol.HeaderName, "test://x"));
        Assert.Equal(404, status);
        Assert.Contains("-32601", modern);
    }

    [Fact]
    public async Task ProgressWithoutTokenProducesNoNotification()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddTool(new McpTool
        {
            Name = "progress",
            Handler = async ctx =>
            {
                await ctx.Progress!(1, 2, "x", ctx.CancellationToken);
                return McpToolResult.Text("done");
            },
        }));

        (_, string body, HttpResponseMessage raw) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"progress","arguments":{}}}""");

        Assert.Equal("application/json", raw.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("notifications/progress", body);
        Assert.Contains("\"text\":\"done\"", body);
        raw.Dispose();
    }

    [Fact]
    public async Task ToolAnnotationsAreEmitted()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddTool(new McpTool
        {
            Name = "annotated",
            Title = "带注释的工具",
            Description = "desc",
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false,
            Handler = _ => ValueTask.FromResult(McpToolResult.Text("ok")),
        }));

        (_, string list, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""");
        Assert.Contains("\"title\":\"带注释的工具\"", list);
        Assert.Contains("\"readOnlyHint\":true", list);
        Assert.Contains("\"destructiveHint\":false", list);
        Assert.Contains("\"idempotentHint\":true", list);
        Assert.Contains("\"openWorldHint\":false", list);
    }

    [Fact]
    public async Task StdioTransportHandlesTwoRequestsOnOneLineSeparated()
    {
        var server = new McpServer(new McpServerInfo("stdio-test", "1.0.0"));
        server.AddTool(new McpTool
        {
            Name = "echo",
            Handler = ctx => ValueTask.FromResult(McpToolResult.Text(ctx.GetString("text") ?? "")),
        });

        string input =
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{}}}""" + "\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"echo","arguments":{"text":"stdio-line"}}}""" + "\n";

        using var inStream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var outStream = new MemoryStream();

        var transport = new McpStdioTransport(server, inStream, outStream, TextWriter.Null);
        await transport.RunAsync();

        string output = Encoding.UTF8.GetString(outStream.ToArray());
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);   // 通知不回响应

        using JsonDocument first = JsonDocument.Parse(lines[0]);
        Assert.Equal("2025-06-18", first.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        using JsonDocument second = JsonDocument.Parse(lines[1]);
        Assert.Equal("stdio-line", second.RootElement.GetProperty("result")
            .GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task StdioTransportRepliesParseErrorForBadJson()
    {
        var server = new McpServer(new McpServerInfo("stdio-test", "1.0.0"));
        using var inStream = new MemoryStream(Encoding.UTF8.GetBytes("{not json}\n"));
        using var outStream = new MemoryStream();

        var transport = new McpStdioTransport(server, inStream, outStream, TextWriter.Null);
        await transport.RunAsync();

        string output = Encoding.UTF8.GetString(outStream.ToArray());
        Assert.Contains("-32700", output);
    }

    [Fact]
    public async Task PromptsListAndGetReturnMessages()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddPrompt(new McpPrompt
        {
            Name = "greet",
            Title = "问候",
            Description = "生成问候提示词",
            Arguments = [new McpPromptArgument { Name = "who", Description = "对象", Required = true }],
            Handler = (arguments, _) =>
            {
                string who = arguments.TryGetValue("who", out string? v) ? v : "world";
                return ValueTask.FromResult(McpPromptResult.FromUserText($"你好，{who}", "问候"));
            },
        }));

        (_, string list, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":1,"method":"prompts/list","params":{}}""");
        Assert.Contains("\"name\":\"greet\"", list);
        Assert.Contains("\"title\":\"问候\"", list);
        Assert.Contains("\"name\":\"who\"", list);

        (_, string got, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"prompts/get","params":{"name":"greet","arguments":{"who":"飞哥"}}}""");
        Assert.Contains("你好，飞哥", got);
        Assert.Contains("\"role\":\"user\"", got);
        Assert.Contains("\"description\":\"问候\"", got);
    }

    [Fact]
    public async Task PromptGetUnknownNameReturnsInvalidParams()
    {
        await using TestHost host = await TestHost.StartAsync(s => s.AddPrompt(new McpPrompt
        {
            Name = "p1",
            Handler = (_, _) => ValueTask.FromResult(McpPromptResult.FromUserText("x")),
        }));

        (_, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":3,"method":"prompts/get","params":{"name":"nope"}}""");
        Assert.Contains("-32602", body);
    }

    [Fact]
    public async Task ToolResultContentVariantsSerialize()
    {
        await using TestHost host = await TestHost.StartAsync(s =>
        {
            s.AddTool(new McpTool
            {
                Name = "img",
                Handler = _ => ValueTask.FromResult(McpToolResult.FromContent(
                    McpContent.FromImage("iVBORw0KGgo=", "image/png"))),
            });
            s.AddTool(new McpTool
            {
                Name = "audio",
                Handler = _ => ValueTask.FromResult(McpToolResult.FromContent(
                    McpContent.FromAudio("UklGRg==", "audio/wav"))),
            });
            s.AddTool(new McpTool
            {
                Name = "link",
                Handler = _ => ValueTask.FromResult(McpToolResult.FromContent(
                    McpContent.FromResourceLink("test://info", "info", "说明", "text/plain"))),
            });
            s.AddTool(new McpTool
            {
                Name = "embed",
                Handler = _ => ValueTask.FromResult(McpToolResult.FromContent(
                    McpContent.FromEmbeddedTextResource("test://info", "embedded text", "text/plain"))),
            });
            s.AddTool(new McpTool
            {
                Name = "blob",
                Handler = _ => ValueTask.FromResult(McpToolResult.FromContent(
                    McpContent.FromEmbeddedBlobResource("test://bin", "AQID", "application/octet-stream"))),
            });
        });

        (_, string img, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"img","arguments":{}}}""");
        Assert.Contains("\"type\":\"image\"", img);
        Assert.Contains("\"mimeType\":\"image/png\"", img);

        (_, string audio, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"audio","arguments":{}}}""");
        Assert.Contains("\"type\":\"audio\"", audio);

        (_, string link, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"link","arguments":{}}}""");
        Assert.Contains("\"type\":\"resource_link\"", link);

        (_, string embed, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"embed","arguments":{}}}""");
        Assert.Contains("\"type\":\"resource\"", embed);
        Assert.Contains("embedded text", embed);

        (_, string blob, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"blob","arguments":{}}}""");
        Assert.Contains("application/octet-stream", blob);
    }

    private static async Task<(int Status, string Body, HttpResponseMessage Raw)> PostAsync(
        TestHost host, string body, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        foreach ((string name, string value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using HttpResponseMessage response = await client.SendAsync(request);
        string responseBody = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, responseBody, response);
    }
}
