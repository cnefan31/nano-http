using System.Globalization;
using System.Text.Json;
using NanoHttp.Http;
using NanoHttp.Launcher.Domain;
using NanoHttp.Launcher.Jobs;
using NanoHttp.Launcher.Json;
using NanoHttp.Server;
using NanoHttp.Server.Http;

namespace NanoHttp.Launcher.Protocols.Http;

/// <summary>
/// HTTP API 端点：与 MCP / OPC UA 共用同一个 <see cref="DeviceState"/>（依赖注入单例）。
/// <code>
/// GET  /api/health                 健康检查（匿名）
/// GET  /api/points                 全部点位
/// GET  /api/points/{name}          单个点位
/// PUT  /api/points/{name}          写点位（JSON {"value": 23.5}）
/// POST /api/points/{name}          同上（别名）
/// GET  /api/events?max=50          最近设备事件
/// GET  /api/jobs                   后台任务状态
/// GET  /api/jobs/{name}            单个任务
/// GET  /api/di                     依赖注入生命周期验证
/// </code>
/// </summary>
public static class HttpApi
{
    /// <summary>把全部端点注册到 <paramref name="server"/>。</summary>
    public static void Map(NanoWebServer server)
    {
        server.MapGet("/api/health", Health);
        server.MapGet("/api/points", ListPoints);
        server.MapGet("/api/points/*", GetPoint);
        server.MapPut("/api/points/*", WritePoint);
        server.MapPost("/api/points/*", WritePoint);
        server.MapGet("/api/events", ListEvents);
        server.MapGet("/api/jobs", ListJobs);
        server.MapGet("/api/jobs/*", GetJob);
        server.MapGet("/api/di", ShowDi);
    }

    private static DeviceState State(NanoRequest request) => request.RequireService<DeviceState>();
    private static JobRegistry Jobs(NanoRequest request) => request.RequireService<JobRegistry>();

    // ============ 健康检查 ============

    private static Task Health(NanoRequest request, NanoResponse response)
    {
        DeviceState state = State(request);
        bool isAot = !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;
        var payload = new HealthResponse(
            "ok",
            isAot ? "NativeAOT" : "JIT",
            Math.Round(state.UptimeSeconds, 1),
            state.Snapshot().Count,
            Jobs(request).Jobs.Count,
            isAot);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.HealthResponse));
    }

    // ============ 点位 ============

    private static Task ListPoints(NanoRequest request, NanoResponse response)
    {
        DeviceState state = State(request);
        IReadOnlyList<DeviceState.PointSnapshot> points = state.Snapshot();
        var items = points.Select(ToItem).ToArray();
        var payload = new PointsResponse(items.Length, items);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.PointsResponse));
    }

    private static Task GetPoint(NanoRequest request, NanoResponse response)
    {
        string name = Tail(request.Path, "/api/points");
        if (name.Length == 0) return BadRequest(response, "缺少点位名");

        DeviceState state = State(request);
        if (!state.TryGet(name, out DeviceState.PointSnapshot snapshot))
        {
            return NotFound(response, $"点位不存在：{name}");
        }

        var payload = new PointResponse(
            snapshot.Name, snapshot.Unit, snapshot.Writable, snapshot.Value,
            snapshot.Min, snapshot.Max, Iso(snapshot.UpdatedAt),
            snapshot.WriteCount, snapshot.UpdateCount, snapshot.LastSource);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.PointResponse));
    }

    private static async Task WritePoint(NanoRequest request, NanoResponse response)
    {
        string name = Tail(request.Path, "/api/points");
        if (name.Length == 0)
        {
            await BadRequest(response, "缺少点位名").ConfigureAwait(false);
            return;
        }

        string body = await request.ReadBodyAsStringAsync(request.RequestAborted).ConfigureAwait(false);
        if (body.Length == 0)
        {
            await BadRequest(response, "请求体为空，期望 {\"value\": 23.5}").ConfigureAwait(false);
            return;
        }

        double value;
        string source = "http";
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out JsonElement valueElement)
                || valueElement.ValueKind != JsonValueKind.Number)
            {
                await BadRequest(response, "缺少数值字段 value").ConfigureAwait(false);
                return;
            }
            value = valueElement.GetDouble();
            if (root.TryGetProperty("source", out JsonElement sourceElement)
                && sourceElement.ValueKind == JsonValueKind.String)
            {
                source = sourceElement.GetString() ?? "http";
            }
        }
        catch (JsonException ex)
        {
            await BadRequest(response, $"JSON 解析失败：{ex.Message}").ConfigureAwait(false);
            return;
        }

        DeviceState state = State(request);
        if (!state.TrySet(name, value, source, out string? error))
        {
            bool exists = state.TryGet(name, out _);
            if (!exists)
            {
                await NotFound(response, $"点位不存在：{name}").ConfigureAwait(false);
                return;
            }
            await response.WriteJsonAsync(
                JsonSerializer.Serialize(new ErrorResponse(422, error ?? "写入被拒绝"), LauncherJson.Default.ErrorResponse),
                422).ConfigureAwait(false);
            return;
        }

        var payload = new WriteResponse(true, name, value, source);
        await response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.WriteResponse)).ConfigureAwait(false);
    }

    // ============ 事件 ============

    private static Task ListEvents(NanoRequest request, NanoResponse response)
    {
        int max = 50;
        if (request.GetQuery("max") is string raw && int.TryParse(raw, out int parsed) && parsed > 0)
        {
            max = Math.Min(parsed, 256);
        }

        DeviceState state = State(request);
        IReadOnlyList<DeviceState.DeviceEvent> events = state.Events(max);
        var items = events.Select(e => new EventItem(e.Sequence, Iso(e.Timestamp), e.Kind, e.Message)).ToArray();
        var payload = new EventsResponse(items.Length, items);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.EventsResponse));
    }

    // ============ 后台任务 ============

    private static Task ListJobs(NanoRequest request, NanoResponse response)
    {
        JobRegistry registry = Jobs(request);
        var items = registry.Jobs.Select(ToJobItem).ToArray();
        var payload = new JobsResponse(items.Length, items);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.JobsResponse));
    }

    private static Task GetJob(NanoRequest request, NanoResponse response)
    {
        string name = Tail(request.Path, "/api/jobs");
        if (name.Length == 0) return BadRequest(response, "缺少任务名");

        JobRegistry registry = Jobs(request);
        PeriodicJob? job = registry.Find(name);
        if (job is null) return NotFound(response, $"任务不存在：{name}");

        var payload = new JobResponse(
            job.Name, job.Description, job.Runs, Iso(job.LastRunAt),
            (long)job.Period.TotalMilliseconds, job.LastError);
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.JobResponse));
    }

    // ============ 依赖注入验证 ============

    private static Task ShowDi(NanoRequest request, NanoResponse response)
    {
        ScopeProbe probe = request.RequireService<ScopeProbe>();
        DeviceState state = State(request);
        var payload = new DiResponse(
            probe.SingletonId, probe.ScopedId, probe.TransientId,
            probe.SingletonCalls, probe.ScopedCalls, probe.TransientCalls,
            state.Snapshot().Count.ToString(CultureInfo.InvariantCulture));
        return response.WriteJsonAsync(JsonSerializer.Serialize(payload, LauncherJson.Default.DiResponse));
    }

    // ============ 辅助 ============

    private static PointItem ToItem(DeviceState.PointSnapshot s) => new(
        s.Name, s.Unit, s.Writable, s.Value, s.Min, s.Max, Iso(s.UpdatedAt),
        s.WriteCount, s.UpdateCount, s.LastSource);

    private static JobItem ToJobItem(PeriodicJob job) => new(
        job.Name, job.Description, job.Runs, Iso(job.LastRunAt),
        (long)job.Period.TotalMilliseconds, job.LastError);

    private static string Iso(DateTime at) => at == DateTime.MinValue
        ? string.Empty
        : at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>取通配路径的尾段（如 /api/points/temperature → temperature）。</summary>
    private static string Tail(string path, string prefix)
    {
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        string rest = path.AsSpan(prefix.Length).TrimStart('/').ToString();
        return rest;
    }

    private static Task BadRequest(NanoResponse response, string message) =>
        response.WriteJsonAsync(
            JsonSerializer.Serialize(new ErrorResponse(400, message), LauncherJson.Default.ErrorResponse), 400);

    private static Task NotFound(NanoResponse response, string message) =>
        response.WriteJsonAsync(
            JsonSerializer.Serialize(new ErrorResponse(404, message), LauncherJson.Default.ErrorResponse), 404);
}
