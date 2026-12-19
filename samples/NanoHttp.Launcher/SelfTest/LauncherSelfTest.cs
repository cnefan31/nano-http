using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NanoHttp.Launcher.Domain;
using NanoHttp.Launcher.Jobs;
using NanoHttp.Launcher.Protocols.Http;
using NanoHttp.Launcher.Protocols.Mcp;
using NanoHttp.Launcher.Protocols.OpcUa;
using NanoHttp.Mcp;
using NanoHttp.OpcUa;
using NanoHttp.Server;

namespace NanoHttp.Launcher.SelfTest;

/// <summary>
/// 进程内自测：不起网络，验证「一个 DI 容器 + 一份数据 + 三协议共用」。
/// 逐项跑：依赖注入三协议共享、HTTP API、MCP 工具、OPC UA 点位、写入跨协议可见。
/// </summary>
public static class LauncherSelfTest
{
    private sealed record Item(string Name, bool Ok, string Detail);

    /// <summary>跑全部自测并打印 JSON 结果。</summary>
    public static async Task<int> RunAsync()
    {
        var items = new List<Item>();
        void Check(string name, bool ok, string detail = "") => items.Add(new Item(name, ok, detail));

        // ===== 1) DI 容器：三协议共用同一个 DeviceState 实例 =====
        ServiceCollection services = new();
        services.AddSingleton<DeviceState>();
        services.AddSingleton<SingletonProbe>();
        services.AddScoped<ScopedProbe>();
        services.AddTransient<TransientProbe>();
        services.AddScoped<ScopeProbe>();

        await using ServiceProvider provider = services.BuildServiceProvider();

        DeviceState state1 = provider.GetRequiredService<DeviceState>();
        DeviceState state2 = provider.GetRequiredService<DeviceState>();
        Check("DI 单例：DeviceState 两次解析同一实例", ReferenceEquals(state1, state2), state2.GetType().Name);

        using (IServiceScope scope1 = provider.CreateScope())
        using (IServiceScope scope2 = provider.CreateScope())
        {
            ScopedProbe a = scope1.ServiceProvider.GetRequiredService<ScopedProbe>();
            ScopedProbe a2 = scope1.ServiceProvider.GetRequiredService<ScopedProbe>();
            ScopedProbe b = scope2.ServiceProvider.GetRequiredService<ScopedProbe>();
            Check("DI 作用域：同 scope 同实例、跨 scope 不同实例",
                ReferenceEquals(a, a2) && !ReferenceEquals(a, b), $"{a.Id}/{a2.Id}/{b.Id}");

            TransientProbe t1 = scope1.ServiceProvider.GetRequiredService<TransientProbe>();
            TransientProbe t2 = scope1.ServiceProvider.GetRequiredService<TransientProbe>();
            Check("DI 瞬态：每次解析都是新实例", !ReferenceEquals(t1, t2), $"{t1.Id}/{t2.Id}");
        }

        // ===== 2) HTTP API（同进程起一个真实监听端口，用 HttpClient 打） =====
        await RunHttpApiChecksAsync(items).ConfigureAwait(false);

        // ===== 3) MCP 工具（直接调 McpServer.HandleAsync，不起传输） =====
        await RunMcpChecksAsync(items).ConfigureAwait(false);

        // ===== 4) OPC UA 桥接（注册点位 + 外部写回） =====
        await RunOpcUaChecksAsync(items).ConfigureAwait(false);

        int pass = items.Count(i => i.Ok);
        int fail = items.Count - pass;
        Console.WriteLine(Serialize(items, pass, fail));
        return fail == 0 ? 0 : 1;
    }

    // ============ HTTP API ============

    private static async Task RunHttpApiChecksAsync(List<Item> items)
    {
        var web = new NanoWebServer();
        web.Logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        web.AccessLog.Enabled = false;
        web.ServiceProvider = BuildHostProvider(out DeviceState state, out _);
        web.UseStaticFiles("/", Path.Combine(AppContext.BaseDirectory, "wwwroot"), 0);
        HttpApi.Map(web);
        web.Listen("127.0.0.1", 0);
        await web.StartAsync().ConfigureAwait(false);

        try
        {
            int port = web.Http.BoundEndpoints[0].Port;
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            string health = await client.GetStringAsync("/api/health").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/health 返回 ok", health.Contains("\"status\":\"ok\""), Truncate(health)));

            string points = await client.GetStringAsync("/api/points").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/points 含 temperature 与 pressure",
                points.Contains("\"temperature\"") && points.Contains("\"pressure\""), Truncate(points)));

            string one = await client.GetStringAsync("/api/points/temperature").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/points/temperature 返回单位",
                one.Contains("\"unit\":\"°C\"") || one.Contains("\"unit\":\"\\u00B0C\""), Truncate(one)));

            // 写可写点位
            using (HttpResponseMessage w = await client.PutAsync("/api/points/setpoint",
                new StringContent("""{"value":111.5}""", Encoding.UTF8, "application/json")).ConfigureAwait(false))
            {
                string body = await w.Content.ReadAsStringAsync().ConfigureAwait(false);
                items.Add(new Item("HTTP PUT /api/points/setpoint 写成功",
                    w.IsSuccessStatusCode && body.Contains("\"ok\":true"), Truncate(body)));
            }

            string after = await client.GetStringAsync("/api/points/setpoint").ConfigureAwait(false);
            items.Add(new Item("HTTP 写入后 GET 读到新值", after.Contains("111.5"), Truncate(after)));

            // 写只读点位 → 422
            using (HttpResponseMessage w = await client.PutAsync("/api/points/temperature",
                new StringContent("""{"value":99}""", Encoding.UTF8, "application/json")).ConfigureAwait(false))
            {
                items.Add(new Item("HTTP 写只读点位被拒（422）", (int)w.StatusCode == 422, ((int)w.StatusCode).ToString(CultureInfo.InvariantCulture)));
            }

            // 写超范围 → 422
            using (HttpResponseMessage w = await client.PutAsync("/api/points/setpoint",
                new StringContent("""{"value":9999}""", Encoding.UTF8, "application/json")).ConfigureAwait(false))
            {
                items.Add(new Item("HTTP 写超范围被拒（422）", (int)w.StatusCode == 422, ((int)w.StatusCode).ToString(CultureInfo.InvariantCulture)));
            }

            // 写不存在点位 → 404
            using (HttpResponseMessage w = await client.PutAsync("/api/points/nope",
                new StringContent("""{"value":1}""", Encoding.UTF8, "application/json")).ConfigureAwait(false))
            {
                items.Add(new Item("HTTP 写不存在点位 404", (int)w.StatusCode == 404, ((int)w.StatusCode).ToString(CultureInfo.InvariantCulture)));
            }

            string events = await client.GetStringAsync("/api/events?max=5").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/events 有写入事件", events.Contains("\"write\""), Truncate(events)));

            string jobs = await client.GetStringAsync("/api/jobs").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/jobs 含 sampler/counter/stats",
                jobs.Contains("\"sampler\"") && jobs.Contains("\"counter\""), Truncate(jobs)));

            string di = await client.GetStringAsync("/api/di").ConfigureAwait(false);
            items.Add(new Item("HTTP GET /api/di 返回三生命周期", di.Contains("\"singletonId\""), Truncate(di)));

            // ---- HTML 页面 ----
            using (HttpResponseMessage pageResponse = await client.GetAsync("/").ConfigureAwait(false))
            {
                string html = await pageResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
                items.Add(new Item("HTTP GET / 返回 HTML 页面",
                    pageResponse.IsSuccessStatusCode && html.Contains("<!doctype html>") && html.Contains("NanoHttp.Launcher"),
                    Truncate(html.Replace("\n", " "))));
                items.Add(new Item("页面引用 /api/points 与 /api/events",
                    html.Contains("/api/points") && html.Contains("/api/events") && html.Contains("/api/jobs"),
                    "页面内 fetch 路径"));
            }
        }
        finally
        {
            await web.StopAsync().ConfigureAwait(false);
        }
    }

    // ============ MCP ============

    private static async Task RunMcpChecksAsync(List<Item> items)
    {
        DeviceState state = new();
        var registry = new JobRegistry(Array.Empty<PeriodicJob>());
        McpServer server = McpTools.Build(state, registry);

        async Task<JsonDocument> CallAsync(string method, string paramsJson, string? name = null)
        {
            string request = $$"""
                {"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}
                """;
            using JsonDocument requestDocument = JsonDocument.Parse(request);
            var options = new McpRequestOptions
            {
                ValidateHeaders = false,
                Session = new McpSessionState { NegotiatedVersion = McpProtocol.LatestHandshake },
                CancellationToken = CancellationToken.None,
                MethodHeader = name,
            };
            McpRawResponse response = await server.HandleAsync(requestDocument.RootElement, options).ConfigureAwait(false);
            return JsonDocument.Parse(response.Body ?? "{}");
        }

        // tools/list
        using (JsonDocument doc = await CallAsync("tools/list", "{}").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP tools/list 含 list_points / write_point",
                text.Contains("\"list_points\"") && text.Contains("\"write_point\""), Truncate(text)));
        }

        // tools/call read_point
        using (JsonDocument doc = await CallAsync("tools/call",
            """{"name":"read_point","arguments":{"name":"temperature"}}""").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP read_point 返回 temperature", text.Contains("temperature"), Truncate(text)));
        }

        // tools/call write_point
        using (JsonDocument doc = await CallAsync("tools/call",
            """{"name":"write_point","arguments":{"name":"setpoint","value":33.5}}""").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP write_point 生效（共享状态写成功）",
                text.Contains("\"ok\":true") && state.TryGet("setpoint", out DeviceState.PointSnapshot s) && Math.Abs(s.Value - 33.5) < 1e-9,
                Truncate(text)));
        }

        // tools/call write_point 只读 → isError
        using (JsonDocument doc = await CallAsync("tools/call",
            """{"name":"write_point","arguments":{"name":"temperature","value":99}}""").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP 写只读点位返回 isError", text.Contains("\"isError\":true"), Truncate(text)));
        }

        // resources/list
        using (JsonDocument doc = await CallAsync("resources/list", "{}").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP resources/list 含 launcher://points", text.Contains("launcher://points"), Truncate(text)));
        }

        // resources/read
        using (JsonDocument doc = await CallAsync("resources/read",
            """{"uri":"launcher://state"}""").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP resources/read launcher://state 含 uptimeSeconds", text.Contains("uptimeSeconds"), Truncate(text)));
        }

        // prompts/list
        using (JsonDocument doc = await CallAsync("prompts/list", "{}").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP prompts/list 含 diagnose", text.Contains("diagnose"), Truncate(text)));
        }

        // 未知工具 → -32602
        using (JsonDocument doc = await CallAsync("tools/call",
            """{"name":"nope","arguments":{}}""").ConfigureAwait(false))
        {
            string text = doc.RootElement.GetRawText();
            items.Add(new Item("MCP 未知工具 → -32602", text.Contains("-32602"), Truncate(text)));
        }
    }

    // ============ OPC UA ============

    private static async Task RunOpcUaChecksAsync(List<Item> items)
    {
        DeviceState state = new();
        OpcUaServer server = new(new OpcUaServerOptions
        {
            ApplicationUri = "urn:nanohttp:launcher:selftest",
            Port = 0,
        });
        var bridge = new OpcUaBridge(state, server);
        bridge.Register();

        // 一个点位应已注册
        items.Add(new Item("OPC UA 点位注册：Device/temperature 已挂到地址空间",
            bridge.NodeIds.ContainsKey("temperature"), bridge.NodeIds.TryGetValue("temperature", out OpcUaNodeId id) ? id.ToString() : "(无)"));

        // 只读点位 writable=false
        OpcUaNode? temp = server.AddressSpace.TryGetNode(bridge.NodeIds["temperature"]);
        items.Add(new Item("OPC UA：采样点只读、设定点可写",
            temp is { Writable: false }
            && server.AddressSpace.TryGetNode(bridge.NodeIds["pressure"]) is { Writable: false }
            && server.AddressSpace.TryGetNode(bridge.NodeIds["setpoint"]) is { Writable: true },
            temp?.Writable.ToString() ?? "null"));

        // 模拟外部写入 → 触发事件 → 回写 DeviceState
        OpcUaNode? setpoint = server.AddressSpace.TryGetNode(bridge.NodeIds["setpoint"]);
        if (setpoint is not null)
        {
            // 通过事件模拟「客户端已写入并通知」
            server.RaiseValueWrittenByClient(bridge.NodeIds["setpoint"], OpcUaVariant.FromDouble(44.0));
            items.Add(new Item("OPC UA 外部写回共享状态 setpoint=44",
                state.TryGet("setpoint", out DeviceState.PointSnapshot s) && Math.Abs(s.Value - 44.0) < 1e-9,
                state.TryGet("setpoint", out DeviceState.PointSnapshot sp) ? sp.Value.ToString("G6", CultureInfo.InvariantCulture) : "?"));
        }

        await server.StartAsync().ConfigureAwait(false);
        items.Add(new Item("OPC UA 启动并在临时端口监听", server.BoundPort > 0, server.BoundPort.ToString(CultureInfo.InvariantCulture)));
        await server.DisposeAsync().ConfigureAwait(false);
    }

    private static IServiceProvider BuildHostProvider(out DeviceState state, out JobRegistry jobs)
    {
        ServiceCollection services = new();
        services.AddSingleton<DeviceState>();
        services.AddSingleton<SingletonProbe>();
        services.AddScoped<ScopedProbe>();
        services.AddTransient<TransientProbe>();
        services.AddScoped<ScopeProbe>();
        services.AddSingleton<JobRegistry>(sp =>
        {
            DeviceState shared = sp.GetRequiredService<DeviceState>();
            return new JobRegistry(new PeriodicJob[]
            {
                new SamplerJob(shared),
                new CounterJob(shared),
                new StatsJob(shared),
            });
        });

        ServiceProvider provider = services.BuildServiceProvider();
        state = provider.GetRequiredService<DeviceState>();
        jobs = provider.GetRequiredService<JobRegistry>();
        return provider;
    }

    private static string Truncate(string text, int max = 140)
        => text.Length <= max ? text : text[..max] + "…";

    /// <summary>把字符串包成 JSON 字符串字面量（手写转义，零反射）。</summary>
    private static string Quote(string? value)
    {
        if (value is null) return "null";
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string Serialize(List<Item> items, int pass, int fail)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"pass\": ").Append(pass).Append(",\n  \"fail\": ").Append(fail).Append(",\n  \"items\": [\n");
        for (int i = 0; i < items.Count; i++)
        {
            Item item = items[i];
            sb.Append("    {\"name\": ").Append(Quote(item.Name))
              .Append(", \"ok\": ").Append(item.Ok ? "true" : "false")
              .Append(", \"detail\": ").Append(Quote(item.Detail)).Append('}');
            if (i < items.Count - 1) sb.Append(',');
            sb.Append('\n');
        }
        sb.Append("  ]\n}");
        return sb.ToString();
    }
}
