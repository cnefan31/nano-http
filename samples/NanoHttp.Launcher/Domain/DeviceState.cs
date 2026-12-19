using System.Globalization;

namespace NanoHttp.Launcher.Domain;

/// <summary>进程内唯一的共享数据宿主。HTTP / MCP / OPC UA 三个协议都读写这一份状态。</summary>
public sealed class DeviceState
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Point> _points = new(StringComparer.Ordinal);
    private readonly List<DeviceEvent> _events = new();
    private readonly DateTime _startedAt = DateTime.UtcNow;

    /// <summary>一份点位快照（读用，已脱离锁）。</summary>
    public sealed record PointSnapshot(
        string Name,
        string Unit,
        bool Writable,
        double Value,
        double Min,
        double Max,
        DateTime UpdatedAt,
        long WriteCount,
        long UpdateCount,
        string LastSource);

    /// <summary>一条设备事件。</summary>
    public sealed record DeviceEvent(long Sequence, DateTime Timestamp, string Kind, string Message);

    private sealed class Point
    {
        public required string Name { get; init; }
        public required string Unit { get; init; }
        public bool Writable { get; init; }
        public double Min { get; init; }
        public double Max { get; init; }
        public double Value { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
        public long WriteCount { get; set; }
        public long UpdateCount { get; set; }
        public string LastSource { get; set; } = "init";
    }

    /// <summary>构造：注册示例点位。</summary>
    public DeviceState()
    {
        // 采样点位（只读）：由后台任务周期更新，外部写一律 422 / BadNotWritable。
        AddPoint(new Point { Name = "temperature", Unit = "°C", Writable = false, Min = -40, Max = 120, Value = 21.5 });
        AddPoint(new Point { Name = "pressure", Unit = "kPa", Writable = false, Min = 0, Max = 500, Value = 101.3 });
        AddPoint(new Point { Name = "humidity", Unit = "%RH", Writable = false, Min = 0, Max = 100, Value = 48.0 });
        AddPoint(new Point { Name = "counter", Unit = "count", Writable = false, Min = 0, Max = 1_000_000, Value = 0 });

        // 设定点位（可写）：后台任务不碰，只有外部写入能改。
        AddPoint(new Point { Name = "setpoint", Unit = "°C", Writable = true, Min = 0, Max = 120, Value = 22.0 });
        AddPoint(new Point { Name = "running", Unit = "bool", Writable = true, Min = 0, Max = 1, Value = 1 });
    }

    private void AddPoint(Point point) => _points[point.Name] = point;

    /// <summary>启动时间（UTC）。</summary>
    public DateTime StartedAt => _startedAt;

    /// <summary>已运行秒数。</summary>
    public double UptimeSeconds => (DateTime.UtcNow - _startedAt).TotalSeconds;

    /// <summary>全部点位快照（按名排序）。</summary>
    public IReadOnlyList<PointSnapshot> Snapshot()
    {
        lock (_lock)
        {
            return _points.Values
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(ToSnapshot)
                .ToList();
        }
    }

    /// <summary>取单个点位快照；不存在返回 false。</summary>
    public bool TryGet(string name, out PointSnapshot snapshot)
    {
        lock (_lock)
        {
            if (_points.TryGetValue(name, out Point? point))
            {
                snapshot = ToSnapshot(point);
                return true;
            }
            snapshot = null!;
            return false;
        }
    }

    /// <summary>
    /// 写一个点位。返回 false 表示点位不存在；<paramref name="error"/> 说明失败原因。
    /// <paramref name="source"/> 标识写入来源（http / mcp / opcua / job）。
    /// </summary>
    public bool TrySet(string name, double value, string source, out string? error)
    {
        error = null;
        lock (_lock)
        {
            if (!_points.TryGetValue(name, out Point? point))
            {
                error = "点位不存在";
                return false;
            }
            if (!point.Writable)
            {
                error = "点位只读";
                return false;
            }
            if (double.IsNaN(value) || value < point.Min || value > point.Max)
            {
                error = $"超出范围 [{point.Min}, {point.Max}]";
                return false;
            }
            point.Value = value;
            point.UpdatedAt = DateTime.UtcNow;
            point.WriteCount++;
            point.LastSource = source;
            AppendEventCore(point.Name, "write", $"{name} = {value.ToString("G6", CultureInfo.InvariantCulture)}（来自 {source}）");
            return true;
        }
    }

    /// <summary>后台任务更新点位（不需要 writable，计入 UpdateCount）。</summary>
    public void UpdateFromJob(string name, double value)
    {
        lock (_lock)
        {
            if (!_points.TryGetValue(name, out Point? point)) return;
            point.Value = value;
            point.UpdatedAt = DateTime.UtcNow;
            point.UpdateCount++;
            point.LastSource = "job";
        }
    }

    /// <summary>追加一条设备事件（后台任务用）。</summary>
    public void AppendEvent(string kind, string message)
    {
        lock (_lock)
        {
            AppendEventCore("__system__", kind, message);
        }
    }

    private void AppendEventCore(string source, string kind, string message)
    {
        long seq = _events.Count == 0 ? 1 : _events[^1].Sequence + 1;
        _events.Add(new DeviceEvent(seq, DateTime.UtcNow, kind, message));
        if (_events.Count > 256) _events.RemoveRange(0, _events.Count - 256);
        _ = source;
    }

    /// <summary>最近 <paramref name="max"/> 条设备事件（新的在后）。</summary>
    public IReadOnlyList<DeviceEvent> Events(int max = 50)
    {
        lock (_lock)
        {
            int skip = Math.Max(0, _events.Count - max);
            return _events.Skip(skip).ToList();
        }
    }

    private static PointSnapshot ToSnapshot(Point p) => new(
        p.Name, p.Unit, p.Writable, p.Value, p.Min, p.Max, p.UpdatedAt, p.WriteCount, p.UpdateCount, p.LastSource);
}
