using System.Globalization;
using System.Text;
using NanoHttp.Launcher.Domain;
using NanoHttp.Launcher.Jobs;
using NanoHttp.Mcp;

namespace NanoHttp.Launcher.Protocols.Mcp;

/// <summary>
/// MCP 侧的 tools / resources / prompts。
/// 工具直接读写依赖注入容器里的同一个 <see cref="DeviceState"/> 与 <see cref="JobRegistry"/>，
/// 所以 MCP 读到的点位值与 HTTP、OPC UA 完全一致。
/// </summary>
public static class McpTools
{
    /// <summary>构造挂好工具、资源、提示词的 <see cref="McpServer"/>。</summary>
    public static McpServer Build(DeviceState state, JobRegistry jobs)
    {
        var server = new McpServer(new McpServerInfo("nanohttp-launcher", "1.0.0")
        {
            Title = "NanoHttp.Launcher 主机",
            Description = "一个进程内同时提供 HTTP / MCP / OPC UA 三个协议的主机示例；三协议共用同一个依赖注入容器与同一份设备状态。",
        })
        {
            Instructions = "可用工具：list_points / read_point / write_point / list_events / job_status；"
                + "资源：launcher://points / launcher://jobs / launcher://state；"
                + "提示词：diagnose。",
            PageSize = 0,
        };

        RegisterTools(server, state, jobs);
        RegisterResources(server, state, jobs);
        RegisterPrompts(server);

        return server;
    }

    private static void RegisterTools(McpServer server, DeviceState state, JobRegistry jobs)
    {
        server.AddTool(new McpTool
        {
            Name = "list_points",
            Title = "列出点位",
            Description = "列出主机内部所有点位的当前值、单位、范围与可写性。",
            InputSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
            ReadOnlyHint = true,
            Handler = _ =>
            {
                string json = PointsJson(state.Snapshot());
                return ValueTask.FromResult(McpToolResult.Structured(json, $"共 {state.Snapshot().Count} 个点位"));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "read_point",
            Title = "读点位",
            Description = "读取一个点位的当前值。",
            InputSchemaJson = """
                {"type":"object","properties":{"name":{"type":"string","description":"点位名，如 temperature"}},"required":["name"],"additionalProperties":false}
                """,
            ReadOnlyHint = true,
            Handler = context =>
            {
                string name = context.GetString("name") ?? string.Empty;
                if (!state.TryGet(name, out DeviceState.PointSnapshot snapshot))
                {
                    return ValueTask.FromResult(McpToolResult.Error($"点位不存在：{name}"));
                }
                string json = PointJson(snapshot);
                return ValueTask.FromResult(McpToolResult.Structured(json,
                    $"{snapshot.Name} = {snapshot.Value.ToString("G6", CultureInfo.InvariantCulture)} {snapshot.Unit}"));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "write_point",
            Title = "写点位",
            Description = "写入一个可写点位的值。写入后端返回 1 表示成功；0 表示被拒绝（只读或超范围）。",
            InputSchemaJson = """
                {"type":"object","properties":{"name":{"type":"string"},"value":{"type":"number"}},"required":["name","value"],"additionalProperties":false}
                """,
            OutputSchemaJson = """
                {"type":"object","properties":{"ok":{"type":"boolean"},"name":{"type":"string"},"value":{"type":"number"}},"required":["ok","name","value"]}
                """,
            IdempotentHint = true,
            Handler = context =>
            {
                string name = context.GetString("name") ?? string.Empty;
                double value = context.GetNumber("value") ?? double.NaN;
                if (!state.TrySet(name, value, "mcp", out string? error))
                {
                    return ValueTask.FromResult(McpToolResult.Error(error ?? "写入被拒绝"));
                }
                string json = FormattableString.Invariant(
                    $"{{\"ok\":true,\"name\":{Quote(name)},\"value\":{value}}}");
                return ValueTask.FromResult(McpToolResult.Structured(json, $"{name} = {value}"));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "list_events",
            Title = "设备事件",
            Description = "列出最近的设备事件（写入 / 心跳 / 统计）。",
            InputSchemaJson = """
                {"type":"object","properties":{"max":{"type":"integer","minimum":1,"maximum":256}},"additionalProperties":false}
                """,
            ReadOnlyHint = true,
            Handler = context =>
            {
                int max = (int)(context.GetNumber("max") ?? 20);
                max = Math.Clamp(max, 1, 256);
                IReadOnlyList<DeviceState.DeviceEvent> events = state.Events(max);
                string json = EventsJson(events);
                return ValueTask.FromResult(McpToolResult.Structured(json, $"最近 {events.Count} 条事件"));
            },
        });

        server.AddTool(new McpTool
        {
            Name = "job_status",
            Title = "后台任务状态",
            Description = "列出主机内所有后台任务的执行次数与最后执行时刻。",
            InputSchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""",
            ReadOnlyHint = true,
            Handler = _ =>
            {
                string json = JobsJson(jobs.Jobs);
                return ValueTask.FromResult(McpToolResult.Structured(json, $"共 {jobs.Jobs.Count} 个后台任务"));
            },
        });
    }

    private static void RegisterResources(McpServer server, DeviceState state, JobRegistry jobs)
    {
        server.AddResource(new McpResource
        {
            Uri = "launcher://points",
            Name = "points",
            Title = "全部点位",
            Description = "实时点位快照（JSON）。",
            MimeType = "application/json",
        }, (uri, ct) =>
        {
            _ = uri;
            _ = ct;
            return ValueTask.FromResult(McpResourceContent.FromText(
                "launcher://points", PointsJson(state.Snapshot()), "application/json"));
        });

        server.AddResource(new McpResource
        {
            Uri = "launcher://jobs",
            Name = "jobs",
            Title = "后台任务",
            Description = "后台任务状态（JSON）。",
            MimeType = "application/json",
        }, (uri, ct) =>
        {
            _ = uri;
            _ = ct;
            return ValueTask.FromResult(McpResourceContent.FromText(
                "launcher://jobs", JobsJson(jobs.Jobs), "application/json"));
        });

        server.AddResource(new McpResource
        {
            Uri = "launcher://state",
            Name = "state",
            Title = "主机状态",
            Description = "uptime、点位数、任务数（JSON）。",
            MimeType = "application/json",
        }, (uri, ct) =>
        {
            _ = uri;
            _ = ct;
            string json = FormattableString.Invariant(
                $"{{\"uptimeSeconds\":{state.UptimeSeconds:F1},\"points\":{state.Snapshot().Count},\"jobs\":{jobs.Jobs.Count}}}");
            return ValueTask.FromResult(McpResourceContent.FromText("launcher://state", json, "application/json"));
        });
    }

    private static void RegisterPrompts(McpServer server)
    {
        server.AddPrompt(new McpPrompt
        {
            Name = "diagnose",
            Title = "诊断点位",
            Description = "生成一段用于诊断某个点位的提示词。",
            Arguments =
            [
                new McpPromptArgument { Name = "point", Description = "点位名", Required = true },
            ],
            Handler = (arguments, ct) =>
            {
                _ = ct;
                string point = arguments.TryGetValue("point", out string? value) ? value : "(未指定)";
                string text = FormattableString.Invariant(
                    $"请诊断点位 {point}：先用 read_point 取当前值，再用 list_events 看最近写入历史，最后给出结论。");
                return ValueTask.FromResult(McpPromptResult.FromUserText(text, "点位诊断提示词"));
            },
        });
    }

    // ---- JSON 拼接（手写，无反射） ----

    private static string PointsJson(IReadOnlyList<DeviceState.PointSnapshot> points)
    {
        var builder = new System.Text.StringBuilder(512);
        builder.Append('[');
        for (int i = 0; i < points.Count; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append(PointJson(points[i]));
        }
        builder.Append(']');
        return builder.ToString();
    }

    private static string PointJson(DeviceState.PointSnapshot p)
    {
        var builder = new System.Text.StringBuilder(128);
        builder.Append("{\"name\":").Append(Quote(p.Name));
        builder.Append(",\"unit\":").Append(Quote(p.Unit));
        builder.Append(",\"writable\":").Append(p.Writable ? "true" : "false");
        builder.Append(",\"value\":").Append(p.Value.ToString("R", CultureInfo.InvariantCulture));
        builder.Append(",\"min\":").Append(p.Min.ToString("R", CultureInfo.InvariantCulture));
        builder.Append(",\"max\":").Append(p.Max.ToString("R", CultureInfo.InvariantCulture));
        builder.Append(",\"updatedAt\":").Append(Quote(p.UpdatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        builder.Append(",\"writeCount\":").Append(p.WriteCount);
        builder.Append(",\"updateCount\":").Append(p.UpdateCount);
        builder.Append(",\"lastSource\":").Append(Quote(p.LastSource));
        builder.Append('}');
        return builder.ToString();
    }

    private static string EventsJson(IReadOnlyList<DeviceState.DeviceEvent> events)
    {
        var builder = new System.Text.StringBuilder(256);
        builder.Append('[');
        for (int i = 0; i < events.Count; i++)
        {
            if (i > 0) builder.Append(',');
            DeviceState.DeviceEvent e = events[i];
            builder.Append("{\"sequence\":").Append(e.Sequence);
            builder.Append(",\"timestamp\":").Append(Quote(e.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
            builder.Append(",\"kind\":").Append(Quote(e.Kind));
            builder.Append(",\"message\":").Append(Quote(e.Message));
            builder.Append('}');
        }
        builder.Append(']');
        return builder.ToString();
    }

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

    private static string JobsJson(IReadOnlyList<PeriodicJob> jobs)
    {
        var builder = new System.Text.StringBuilder(256);
        builder.Append('[');
        for (int i = 0; i < jobs.Count; i++)
        {
            if (i > 0) builder.Append(',');
            PeriodicJob job = jobs[i];
            builder.Append("{\"name\":").Append(Quote(job.Name));
            builder.Append(",\"description\":").Append(Quote(job.Description));
            builder.Append(",\"runs\":").Append(job.Runs);
            builder.Append(",\"periodMs\":").Append((long)job.Period.TotalMilliseconds);
            builder.Append('}');
        }
        builder.Append(']');
        return builder.ToString();
    }
}
