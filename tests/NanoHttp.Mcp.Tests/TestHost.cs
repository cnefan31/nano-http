using System.Text;
using System.Text.Json;
using NanoHttp.Mcp;
using NanoHttp.Mcp.Transport;
using NanoHttp.Server;

namespace NanoHttp.Mcp.Tests;

/// <summary>测试用的 MCP 服务器 + Streamable HTTP 宿主。</summary>
internal sealed class TestHost : IAsyncDisposable
{
    private readonly NanoWebServer _web;

    public McpServer Mcp { get; }
    public int Port { get; }
    public McpHttpTransport Transport { get; }
    public string EndpointUrl => $"http://127.0.0.1:{Port}/mcp";

    private TestHost(NanoWebServer web, McpServer mcp, McpHttpTransport transport, int port)
    {
        _web = web;
        Mcp = mcp;
        Transport = transport;
        Port = port;
    }

    public static async Task<TestHost> StartAsync(Action<McpServer>? configure = null, Action<McpHttpOptions>? configureHttp = null)
    {
        var mcp = new McpServer(new McpServerInfo("test-server", "1.0.0"));
        configure?.Invoke(mcp);

        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        var options = new McpHttpOptions { Path = "/mcp" };
        configureHttp?.Invoke(options);
        var transport = new McpHttpTransport(mcp, options);
        transport.Map(web);
        web.Listen("127.0.0.1", 0);
        await web.StartAsync().ConfigureAwait(false);
        int port = web.Http.BoundEndpoints[0].Port;
        return new TestHost(web, mcp, transport, port);
    }

    public async ValueTask DisposeAsync()
    {
        await _web.StopAsync().ConfigureAwait(false);
        await _web.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>测试用的 JSON-RPC 构造与解析辅助。</summary>
internal static class Rpc
{
    /// <summary>握手时代的请求 JSON。</summary>
    public static string Call(string method, string? id = "1", string paramsJson = "{}") =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{paramsJson}}}""";

    /// <summary>无状态信封时代的请求 JSON（2026-07-28）。<paramref name="paramsExtra"/> 是除 _meta 外的 params 字段（形如 <c>"name":"echo"</c> 或空串）。</summary>
    public static string ModernCall(string method, string? id = "\"m1\"", string paramsExtra = "",
        string version = McpProtocol.V2026_07_28, string? nameField = null)
    {
        string meta = "{\"io.modelcontextprotocol/protocolVersion\":\"" + version
            + "\",\"io.modelcontextprotocol/clientCapabilities\":{},"
            + "\"io.modelcontextprotocol/clientInfo\":{\"name\":\"test-client\",\"version\":\"1.0.0\"}}";

        var parts = new List<string> { "\"_meta\":" + meta };
        if (!string.IsNullOrEmpty(paramsExtra)) parts.Insert(0, paramsExtra);
        string paramsJson = "{" + string.Join(",", parts) + "}";

        return "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"" + method
            + "\",\"params\":" + paramsJson + "}";
    }

    /// <summary>解析响应 JSON，返回 (result, error.code, error.message)。</summary>
    public static (JsonElement? Result, int? ErrorCode, string? ErrorMessage, string Raw) Parse(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        JsonElement? result = root.TryGetProperty("result", out JsonElement r) ? r.Clone() : null;
        int? code = null;
        string? message = null;
        if (root.TryGetProperty("error", out JsonElement error))
        {
            code = error.GetProperty("code").GetInt32();
            message = error.GetProperty("message").GetString();
        }
        return (result, code, message, body);
    }

    /// <summary>从 <c>content</c> 数组里取第一个文本块。</summary>
    public static string FirstText(JsonElement result) =>
        result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
}
