namespace NanoHttp.Launcher.Json;

/// <summary>健康检查响应。</summary>
public sealed record HealthResponse(
    string Status,
    string Runtime,
    double UptimeSeconds,
    int Points,
    int Jobs,
    bool IsAot);

/// <summary>点位列表响应。</summary>
public sealed record PointsResponse(int Count, PointItem[] Points);

/// <summary>一个点位。</summary>
public sealed record PointItem(
    string Name,
    string Unit,
    bool Writable,
    double Value,
    double Min,
    double Max,
    string UpdatedAt,
    long WriteCount,
    long UpdateCount,
    string LastSource);

/// <summary>单点位响应。</summary>
public sealed record PointResponse(
    string Name,
    string Unit,
    bool Writable,
    double Value,
    double Min,
    double Max,
    string UpdatedAt,
    long WriteCount,
    long UpdateCount,
    string LastSource);

/// <summary>写点位请求。</summary>
public sealed record WriteRequest(double Value, string? Source = null);

/// <summary>写点位响应。</summary>
public sealed record WriteResponse(bool Ok, string Name, double Value, string Source);

/// <summary>事件列表响应。</summary>
public sealed record EventsResponse(int Count, EventItem[] Events);

/// <summary>一条事件。</summary>
public sealed record EventItem(long Sequence, string Timestamp, string Kind, string Message);

/// <summary>后台任务列表响应。</summary>
public sealed record JobsResponse(int Count, JobItem[] Jobs);

/// <summary>一个后台任务。</summary>
public sealed record JobItem(string Name, string Description, long Runs, string LastRunAt, long PeriodMs, string? LastError);

/// <summary>单任务响应。</summary>
public sealed record JobResponse(string Name, string Description, long Runs, string LastRunAt, long PeriodMs, string? LastError);

/// <summary>错误响应。</summary>
public sealed record ErrorResponse(int Code, string Message);

/// <summary>依赖注入验证响应。</summary>
public sealed record DiResponse(
    int SingletonId,
    int ScopedId,
    int TransientId,
    int SingletonCalls,
    int ScopedCalls,
    int TransientCalls,
    string StateHash);
