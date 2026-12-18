using System.Text.Json;
using NanoHttp.Mcp.Transport;

namespace NanoHttp.Mcp.Sample;

/// <summary>
/// 进程内协议自测：用 <see cref="McpStdioTransport"/> 跑在内存流上，
/// 逐项验证 握手时代 / 无状态信封时代 / tools / resources / prompts / 分页 / 错误码。
/// </summary>
public static class SelfTest
{
    private sealed record Item(string Name, bool Ok, string Detail);

    public static async Task<int> RunAsync()
    {
        McpServer server = Program.BuildServer();
        var items = new List<Item>();

        async Task<string?> SendAsync(Stream input, Stream output, string requestJson)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(requestJson + "\n");
            await input.WriteAsync(bytes).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            return await ReadLineAsync(output).ConfigureAwait(false);
        }

        Stream input1 = new PipeStream();
        Stream output1 = new PipeStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var transport = new McpStdioTransport(server, input1, output1);
        Task running = transport.RunAsync(cts.Token);

        // 1) initialize（握手时代）
        string? init = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"selftest","version":"1.0"}}}""");
        items.Add(Check("initialize 返回 protocolVersion", init?.Contains("\"protocolVersion\":\"2025-11-25\"") == true, init ?? "(null)"));

        // 2) notifications/initialized（无响应）
        await SendAsync(input1, output1, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        // 3) tools/list
        string? tools = await SendAsync(input1, output1, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        items.Add(Check("tools/list 含 echo 与 add", tools?.Contains("\"name\":\"echo\"") == true && tools?.Contains("\"name\":\"add\"") == true, (tools ?? "").Length.ToString()));

        // 4) tools/call echo
        string? echo = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo","arguments":{"text":"你好 MCP"}}}""");
        items.Add(Check("tools/call echo 回显中文", echo?.Contains("你好 MCP") == true, echo ?? "(null)"));

        // 5) tools/call add（结构化输出）
        string? add = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"add","arguments":{"a":2,"b":3}}}""");
        items.Add(Check("tools/call add 返回 structuredContent", add?.Contains("\"structuredContent\":{\"sum\":5}") == true, add ?? "(null)"));

        // 6) tools/call 未知工具 → -32602
        string? unknown = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"nope","arguments":{}}}""");
        items.Add(Check("未知工具 → -32602", unknown?.Contains("-32602") == true, unknown ?? "(null)"));

        // 7) tools/call fail → isError
        string? fail = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"fail","arguments":{}}}""");
        items.Add(Check("工具执行错误 → isError:true", fail?.Contains("\"isError\":true") == true, fail ?? "(null)"));

        // 8) resources/list + read
        string? res = await SendAsync(input1, output1, """{"jsonrpc":"2.0","id":7,"method":"resources/list","params":{}}""");
        items.Add(Check("resources/list 含 nanohttp://info", res?.Contains("nanohttp://info") == true, res ?? "(null)"));

        string? read = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":8,"method":"resources/read","params":{"uri":"nanohttp://info"}}""");
        items.Add(Check("resources/read 返回 contents", read?.Contains("\"contents\"") == true, read ?? "(null)"));

        // 9) 资源模板
        string? tpl = await SendAsync(input1, output1, """{"jsonrpc":"2.0","id":9,"method":"resources/templates/list","params":{}}""");
        items.Add(Check("resources/templates/list 含 echo 模板", tpl?.Contains("nanohttp://echo/{text}") == true, tpl ?? "(null)"));

        string? tplRead = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":10,"method":"resources/read","params":{"uri":"nanohttp://echo/abc"}}""");
        items.Add(Check("模板资源读取命中", tplRead?.Contains("\"text\":\"abc\"") == true, tplRead ?? "(null)"));

        // 10) 资源不存在 → 握手时代 -32002
        string? missing = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":11,"method":"resources/read","params":{"uri":"nanohttp://nope"}}""");
        items.Add(Check("握手时代资源不存在 → -32002", missing?.Contains("-32002") == true, missing ?? "(null)"));

        // 11) prompts/list + get
        string? prompts = await SendAsync(input1, output1, """{"jsonrpc":"2.0","id":12,"method":"prompts/list","params":{}}""");
        items.Add(Check("prompts/list 含 greet", prompts?.Contains("\"name\":\"greet\"") == true, prompts ?? "(null)"));

        string? promptGet = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":13,"method":"prompts/get","params":{"name":"greet","arguments":{"name":"小明"}}}""");
        items.Add(Check("prompts/get 生成消息", promptGet?.Contains("\"messages\"") == true && promptGet?.Contains("小明") == true, promptGet ?? "(null)"));

        // 12) 未知方法 → -32601
        string? unknownMethod = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":14,"method":"no/such","params":{}}""");
        items.Add(Check("未知方法 → -32601", unknownMethod?.Contains("-32601") == true, unknownMethod ?? "(null)"));

        // 13) 无状态信封时代：server/discover
        string? discover = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":15,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""");
        items.Add(Check("server/discover 返回 supportedVersions", discover?.Contains("\"supportedVersions\":[") == true && discover?.Contains("2026-07-28") == true, discover ?? "(null)"));

        // 14) 无状态信封：tools/call 带 resultType
        string? modernCall = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":16,"method":"tools/call","params":{"name":"echo","arguments":{"text":"modern"},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""");
        items.Add(Check("无状态信封结果带 resultType:complete", modernCall?.Contains("\"resultType\":\"complete\"") == true, modernCall ?? "(null)"));

        // 15) 无状态信封：资源不存在 → -32602
        string? modernMissing = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":17,"method":"resources/read","params":{"uri":"nanohttp://nope","_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""");
        items.Add(Check("无状态信封资源不存在 → -32602", modernMissing?.Contains("-32602") == true, modernMissing ?? "(null)"));

        // 16) 无状态信封：不支持的版本 → -32022
        string? badVersion = await SendAsync(input1, output1,
            """{"jsonrpc":"2.0","id":18,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"1999-01-01","io.modelcontextprotocol/clientCapabilities":{}}}}""");
        items.Add(Check("不支持的协议版本 → -32022", badVersion?.Contains("-32022") == true, badVersion ?? "(null)"));

        // 17) 非法 JSON → -32700
        string? badJson = await SendAsync(input1, output1, "{not json");
        items.Add(Check("非法 JSON → -32700", badJson?.Contains("-32700") == true, badJson ?? "(null)"));

        // 18) 批量请求被拒
        string? batch = await SendAsync(input1, output1, """[{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}]""");
        items.Add(Check("JSON-RPC 批量请求被拒", batch?.Contains("-32600") == true, batch ?? "(null)"));

        // 19) ping（握手时代）
        string? ping = await SendAsync(input1, output1, """{"jsonrpc":"2.0","id":19,"method":"ping"}""");
        items.Add(Check("ping 返回空结果", ping?.Contains("\"result\":{}") == true, ping ?? "(null)"));

        cts.Cancel();
        try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { }

        int passed = items.Count(i => i.Ok);
        int failed = items.Count - passed;

        // 手写 JSON 输出（AOT 下不用反射式序列化）。
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("pass", passed);
            w.WriteNumber("fail", failed);
            w.WritePropertyName("items");
            w.WriteStartArray();
            foreach (Item item in items)
            {
                w.WriteStartObject();
                w.WriteString("name", item.Name);
                w.WriteBoolean("ok", item.Ok);
                w.WriteString("detail", item.Detail.Length > 200 ? item.Detail[..200] : item.Detail);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        Console.WriteLine(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
        return failed == 0 ? 0 : 1;
    }

    private static Item Check(string name, bool ok, string detail) => new(name, ok, detail);

    private static async Task<string?> ReadLineAsync(Stream output)
    {
        var buffer = new byte[4096];
        var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            int read;
            try
            {
                read = await output.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (read == 0) return null;
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n')
                {
                    ms.Write(buffer, 0, i);
                    return System.Text.Encoding.UTF8.GetString(ms.ToArray());
                }
            }
            ms.Write(buffer, 0, read);
        }
    }

    /// <summary>测试用的可读可写内存流（读到没数据时阻塞等待）。</summary>
    private sealed class PipeStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> _channel =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_current is null || _offset >= _current.Length)
            {
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                if (!_channel.Reader.TryRead(out byte[]? chunk)) continue;
                _current = chunk;
                _offset = 0;
            }
            int n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _channel.Writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
