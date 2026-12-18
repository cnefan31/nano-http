using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;
using NanoHttp.Server;

namespace NanoHttp.Mcp.Sample;

/// <summary>
/// NanoHttp.Mcp 示例 MCP 服务端。
/// <code>
/// dotnet run                        # stdio 传输（给 MCP 客户端作子进程）
/// dotnet run -- --http 8092         # Streamable HTTP 传输（POST /mcp）
/// dotnet run -- --selftest          # 进程内自测，打印 JSON 结果
/// </code>
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--selftest"))
        {
            return await SelfTest.RunAsync().ConfigureAwait(false);
        }

        McpServer server = BuildServer();

        int httpIndex = Array.IndexOf(args, "--http");
        if (httpIndex >= 0)
        {
            int port = httpIndex + 1 < args.Length && int.TryParse(args[httpIndex + 1], out int parsed) ? parsed : 8092;
            return await RunHttpAsync(server, port).ConfigureAwait(false);
        }

        var transport = new McpStdioTransport(server);
        await transport.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunHttpAsync(McpServer server, int port)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        var http = new McpHttpTransport(server, new McpHttpOptions { Path = "/mcp" });
        http.Map(web);
        web.MapGet("/health", (req, res) => res.WriteJsonAsync("""{"status":"ok"}"""));
        web.Listen("127.0.0.1", port);
        await web.StartAsync().ConfigureAwait(false);
        Console.Error.WriteLine($"MCP Streamable HTTP 端点：http://127.0.0.1:{port}/mcp");
        await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
        return 0;
    }

    /// <summary>注册示例工具、资源与提示词。</summary>
    public static McpServer BuildServer()
    {
        var server = new McpServer(new McpServerInfo("nanohttp-mcp-sample", "1.0.0")
        {
            Title = "NanoHttp.Mcp 示例服务端",
            Description = "演示 MCP tools / resources / prompts 的 NativeAOT 服务端",
        })
        {
            Instructions = "这是 NanoHttp.Mcp 的示例服务端：可用 echo / add / now / whoami / slow 工具，"
                + "读取 nanohttp://info 等资源，使用 greet 提示词。",
            PageSize = 0,
        };

        // ---- 工具 ----
        server.AddTool(new McpTool
        {
            Name = "echo",
            Title = "回显",
            Description = "原样回显 text 参数。",
            InputSchemaJson = """
                {"type":"object","properties":{"text":{"type":"string","description":"要回显的文本"}},"required":["text"],"additionalProperties":false}
                """,
            ReadOnlyHint = true,
            Handler = context =>
            {
                string text = context.GetString("text") ?? string.Empty;
                return ValueTask.FromResult(McpToolResult.Text(text));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "add",
            Title = "求和",
            Description = "计算 a + b。",
            InputSchemaJson = """
                {"type":"object","properties":{"a":{"type":"number"},"b":{"type":"number"}},"required":["a","b"],"additionalProperties":false}
                """,
            OutputSchemaJson = """
                {"type":"object","properties":{"sum":{"type":"number"}},"required":["sum"]}
                """,
            ReadOnlyHint = true,
            IdempotentHint = true,
            Handler = context =>
            {
                double a = context.GetNumber("a") ?? 0;
                double b = context.GetNumber("b") ?? 0;
                double sum = a + b;
                string json = FormattableString.Invariant($"{{\"sum\":{sum}}}");
                return ValueTask.FromResult(McpToolResult.Structured(json, $"{a} + {b} = {sum}"));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "now",
            Title = "当前时间",
            Description = "返回服务器当前 UTC 时间（ISO 8601）。",
            ReadOnlyHint = true,
            Handler = _ => ValueTask.FromResult(
                McpToolResult.Text(DateTimeOffset.UtcNow.ToString("O"))),
        });

        server.AddTool(new McpTool
        {
            Name = "whoami",
            Title = "客户端身份",
            Description = "返回本次请求携带的客户端信息与协议版本。",
            ReadOnlyHint = true,
            Handler = context => ValueTask.FromResult(McpToolResult.Text(
                $"client={(context.ClientInfo?.Name ?? "unknown")}/{context.ClientInfo?.Version ?? "?"} "
                + $"protocol={context.ProtocolVersion ?? "?"}")),
        });

        server.AddTool(new McpTool
        {
            Name = "slow",
            Title = "慢操作（演示进度与取消）",
            Description = "分 steps 步执行，每步上报 progress；用于演示进度通知与取消。",
            InputSchemaJson = """
                {"type":"object","properties":{"steps":{"type":"integer","minimum":1,"maximum":20,"default":3},"delayMs":{"type":"integer","minimum":0,"maximum":1000,"default":100}},"additionalProperties":false}
                """,
            Handler = async context =>
            {
                int steps = (int)(context.GetNumber("steps") ?? 3);
                int delayMs = (int)(context.GetNumber("delayMs") ?? 100);
                if (steps is < 1 or > 20) return McpToolResult.Error("steps 必须在 1 到 20 之间");

                for (int i = 1; i <= steps; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(delayMs, context.CancellationToken).ConfigureAwait(false);
                    if (context.Progress is not null)
                    {
                        await context.Progress(i, steps, $"step {i}/{steps}", context.CancellationToken).ConfigureAwait(false);
                    }
                }
                return McpToolResult.Text($"完成 {steps} 步，每步 {delayMs} ms");
            },
        });

        server.AddTool(new McpTool
        {
            Name = "fail",
            Title = "总是失败",
            Description = "返回 isError=true 的工具执行错误（不是协议错误）。",
            Handler = _ => ValueTask.FromResult(McpToolResult.Error("这是一个工具执行错误，模型可自纠")),
        });

        // ---- 资源 ----
        server.AddResource(
            new McpResource
            {
                Uri = "nanohttp://info",
                Name = "server-info",
                Title = "服务端信息",
                Description = "NanoHttp.Mcp 示例服务端的身份与能力。",
                MimeType = "application/json",
            },
            (uri, _) => ValueTask.FromResult(McpResourceContent.FromText(
                uri,
                """{"name":"nanohttp-mcp-sample","version":"1.0.0","runtime":"NativeAOT","transport":["stdio","streamable-http"]}""",
                "application/json")));

        server.AddResource(
            new McpResource
            {
                Uri = "nanohttp://readme",
                Name = "readme",
                Title = "说明",
                MimeType = "text/markdown",
            },
            (uri, _) => ValueTask.FromResult(McpResourceContent.FromText(
                uri,
                "# NanoHttp.Mcp 示例\n\n本服务端演示 MCP tools / resources / prompts。\n",
                "text/markdown")));

        // ---- 资源模板 ----
        server.AddResourceTemplate(new McpResourceTemplate
        {
            UriTemplate = "nanohttp://echo/{text}",
            Name = "echo-resource",
            Description = "把 URI 末段原样作为资源内容返回。",
            MimeType = "text/plain",
            Handler = (uri, _) =>
            {
                string tail = uri[(uri.LastIndexOf('/') + 1)..];
                return ValueTask.FromResult(McpResourceContent.FromText(uri, Uri.UnescapeDataString(tail), "text/plain"));
            },
        });

        // ---- 提示词 ----
        server.AddPrompt(new McpPrompt
        {
            Name = "greet",
            Title = "问候",
            Description = "生成一条问候消息。",
            Arguments = [new McpPromptArgument { Name = "name", Description = "称呼", Required = true }],
            Handler = (arguments, _) =>
            {
                arguments.TryGetValue("name", out string? name);
                return ValueTask.FromResult(new McpPromptResult
                {
                    Description = "问候提示词",
                    Messages = [McpPromptMessage.Text("user", $"请向 {name} 问好，并用一句话介绍 NanoHttp.Mcp。")],
                });
            },
        });

        return server;
    }
}
