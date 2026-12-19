using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;
using Xunit;

namespace NanoHttp.Mcp.Tests;

/// <summary>Streamable HTTP 传输的端到端测试。</summary>
public class HttpTransportTests
{
    private static Action<McpServer> BuildServer(Action<McpServer>? configure = null) => server =>
    {
        server.AddTool(new McpTool
        {
            Name = "echo",
            Description = "回显",
            InputSchemaJson = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
            Handler = context => ValueTask.FromResult(McpToolResult.Text(context.GetString("text") ?? "")),
        });
        server.AddResource(
            new McpResource { Uri = "test://info", Name = "info", MimeType = "text/plain" },
            (uri, _) => ValueTask.FromResult(McpResourceContent.FromText(uri, "hello resource")));
        configure?.Invoke(server);
    };

    private static StringContent Json(string body, string contentType = "application/json")
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        content.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        return content;
    }

    private static async Task<(int Status, string Body, HttpResponseMessage Raw)> PostAsync(
        TestHost host, string body, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl) { Content = Json(body) };
        foreach ((string name, string value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using HttpResponseMessage response = await client.SendAsync(request);
        string responseBody = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, responseBody, response);
    }

    [Fact]
    public async Task InitializeReturnsProtocolVersion()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (int status, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");

        Assert.Equal(200, status);
        Assert.Contains("\"protocolVersion\":\"2025-11-25\"", body);
        Assert.Contains("test-server", body);
    }

    [Fact]
    public async Task InitializeNegotiatesOlderVersionWhenRequested()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (_, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{}}}""");
        Assert.Contains("\"protocolVersion\":\"2025-06-18\"", body);
    }

    [Fact]
    public async Task ToolsListAndCall()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (_, string list, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""");
        Assert.Contains("\"name\":\"echo\"", list);
        Assert.Contains("\"inputSchema\":{\"type\":\"object\"", list);

        (_, string call, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"echo","arguments":{"text":"hi"}}}""");
        Assert.Contains("\"text\":\"hi\"", call);
        Assert.Contains("\"isError\":false", call);
    }

    [Fact]
    public async Task NotificationReturns202WithEmptyBody()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (int status, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(202, status);
        Assert.Equal(string.Empty, body);
    }

    [Fact]
    public async Task UnknownMethodReturnsJsonRpcError()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (_, string body, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":9,"method":"no/such","params":{}}""");
        Assert.Contains("-32601", body);
    }

    [Fact]
    public async Task MalformedJsonReturnsParseError()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (int status, string body, _) = await PostAsync(host, "{bad");
        Assert.Equal(400, status);
        Assert.Contains("-32700", body);
    }

    [Fact]
    public async Task DeeplyNestedJsonIsRejectedWithParseError()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        // JsonDocument 默认 MaxDepth = 64：200 层嵌套应被拒（400 + -32700），不得栈溢出。
        string deep = string.Concat(Enumerable.Repeat("{\"a\":", 200)) + "1" + new string('}', 200);
        (int status, string body, _) = await PostAsync(host,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":" + deep + "}");

        Assert.Equal(400, status);
        Assert.Contains("-32700", body);
    }

    [Fact]
    public async Task DuplicateKeysTakeLastValue()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        // 重复键：System.Text.Json 取最后一个（"method" → tools/list），不是解析错误。
        (int status, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/list","params":{}}""");

        Assert.Equal(200, status);
        Assert.Contains("\"tools\"", body);
    }

    [Fact]
    public async Task ModernEnvelopeRequiresMetaAndReturns400WithoutIt()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        // 无状态信封时代头存在但 _meta 缺失 → -32602 + 400
        (int status, string body, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "tools/list"));
        Assert.Equal(400, status);
        Assert.Contains("-32602", body);
    }

    [Fact]
    public async Task ModernEnvelopePassesWithMetaAndHeaders()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        string body = await PostWithMetaAsync(host, "1", "tools/list", "{}");
        Assert.Contains("\"resultType\":\"complete\"", body);
        Assert.Contains("io.modelcontextprotocol/serverInfo", body);
    }

    private static async Task<string> PostWithMetaAsync(TestHost host, string id, string method, string paramsExtra = "")
    {
        string request = Rpc.ModernCall(method, id, paramsExtra == "{}" ? "" : paramsExtra);
        (_, string responseBody, _) = await PostAsync(host, request,
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, method));
        return responseBody;
    }

    [Fact]
    public async Task ModernEnvelopeHeaderMismatchReturns32020()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        string request = Rpc.ModernCall("tools/list", "1");

        (int status, string body, _) = await PostAsync(host, request,
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "tools/call"));   // 头部方法不匹配
        Assert.Equal(400, status);
        Assert.Contains("-32020", body);
    }

    [Fact]
    public async Task ModernEnvelopeUnsupportedVersionReturns32022WithSupportedList()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        string request = Rpc.ModernCall("tools/list", "1", version: "1999-01-01");

        (int status, string body, _) = await PostAsync(host, request,
            (McpProtocol.HeaderProtocolVersion, "1999-01-01"),
            (McpProtocol.HeaderMethod, "tools/list"));
        Assert.Equal(400, status);
        Assert.Contains("-32022", body);
        Assert.Contains("\"supported\":[", body);
    }

    [Fact]
    public async Task ServerDiscoverAdvertisesVersionsAndCapabilities()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        string body = await PostWithMetaAsync(host, "\"d1\"", "server/discover", "{}");
        Assert.Contains("\"supportedVersions\":[", body);
        Assert.Contains("2026-07-28", body);
        Assert.Contains("\"tools\":{}", body);
    }

    [Fact]
    public async Task ResourcesListAndReadWork()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (_, string list, _) = await PostAsync(host, """{"jsonrpc":"2.0","id":1,"method":"resources/list","params":{}}""");
        Assert.Contains("test://info", list);

        (_, string read, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"test://info"}}""");
        Assert.Contains("hello resource", read);
    }

    [Fact]
    public async Task ResourceNotFoundUsesEraSpecificCode()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (_, string legacy, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"test://nope"}}""");
        Assert.Contains("-32002", legacy);

        (_, string modern, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"test://nope","_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""",
            (McpProtocol.HeaderProtocolVersion, McpProtocol.V2026_07_28),
            (McpProtocol.HeaderMethod, "resources/read"),
            (McpProtocol.HeaderName, "test://nope"));
        Assert.Contains("-32602", modern);
    }

    [Fact]
    public async Task UnknownOriginIsRejectedWith403()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = Json("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}"""),
        };
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(403, (int)response.StatusCode);
    }

    [Fact]
    public async Task LoopbackOriginIsAccepted()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = Json("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}"""),
        };
        request.Headers.TryAddWithoutValidation("Origin", "http://localhost:3000");
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task SessionsAreIssuedOnInitializeWhenEnabled()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer(), o => o.EnableSessions = true);

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = Json("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}"""),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.True(response.Headers.TryGetValues(McpProtocol.HeaderSessionId, out IEnumerable<string>? values));
        string sessionId = values!.First();
        Assert.Equal(32, sessionId.Length);
        Assert.Equal(1, host.Transport.SessionCount);
    }

    [Fact]
    public async Task UnknownSessionIdReturns404()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer(), o => o.EnableSessions = true);

        (int status, _, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
            (McpProtocol.HeaderSessionId, "deadbeef"));
        Assert.Equal(404, status);
    }

    [Fact]
    public async Task DeleteSessionRemovesIt()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer(), o => o.EnableSessions = true);

        using var client = new HttpClient();
        using var init = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = Json("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}"""),
        };
        init.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        using HttpResponseMessage initResponse = await client.SendAsync(init);
        string sessionId = initResponse.Headers.GetValues(McpProtocol.HeaderSessionId).First();

        using var delete = new HttpRequestMessage(HttpMethod.Delete, host.EndpointUrl);
        delete.Headers.TryAddWithoutValidation(McpProtocol.HeaderSessionId, sessionId);
        using HttpResponseMessage deleteResponse = await client.SendAsync(delete);
        Assert.Equal(204, (int)deleteResponse.StatusCode);
        Assert.Equal(0, host.Transport.SessionCount);
    }

    [Fact]
    public async Task SessionTableIsCappedWithLruEviction()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer(),
            o => { o.EnableSessions = true; o.MaxSessions = 2; });

        async Task<string> InitAsync()
        {
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
            {
                Content = Json("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{}}}"""),
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(200, (int)response.StatusCode);
            return response.Headers.GetValues(McpProtocol.HeaderSessionId).First();
        }

        string first = await InitAsync();
        await Task.Delay(5);
        string second = await InitAsync();
        await Task.Delay(5);
        string third = await InitAsync();

        Assert.Equal(2, host.Transport.SessionCount);

        // 最久未用的第一条被淘汰（再带它 → 404）；刚签发的第三条仍有效。
        (int staleStatus, _, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
            (McpProtocol.HeaderSessionId, first));
        Assert.Equal(404, staleStatus);

        (int freshStatus, _, _) = await PostAsync(host,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
            (McpProtocol.HeaderSessionId, third));
        Assert.Equal(200, freshStatus);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task BatchRequestIsRejected()
    {
        await using TestHost host = await TestHost.StartAsync(BuildServer());

        (int status, string body, _) = await PostAsync(host,
            """[{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}]""");
        Assert.Equal(400, status);
        Assert.Contains("-32600", body);
    }

    [Fact]
    public async Task ProgressNotificationsBecomeSseStream()
    {
        await using TestHost host = await TestHost.StartAsync(s =>
        {
            s.AddTool(new McpTool
            {
                Name = "progress",
                Handler = async context =>
                {
                    await context.Progress!(1, 2, "half", context.CancellationToken);
                    return McpToolResult.Text("done");
                },
            });
        });

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, host.EndpointUrl)
        {
            Content = Json("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"progress","arguments":{},"_meta":{"progressToken":"p1"}}}"""),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("notifications/progress", body);
        Assert.Contains("\"progress\":1", body);
        Assert.Contains("\"text\":\"done\"", body);
    }
}
