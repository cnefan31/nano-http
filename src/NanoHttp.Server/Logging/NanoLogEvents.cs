using NanoHttp.Http;
using NanoHttp.Server.Logging;

namespace NanoHttp.Server.Logging;

/// <summary>日志事件 ID 分段常量，便于使用方按需过滤。</summary>
public static class NanoLogEvents
{
    public const int ServerLifecycle = 1000;
    public const int RequestPipeline = 2000;
    public const int Exception = 3000;
    public const int Authentication = 4000;
    public const int StaticFiles = 5000;
    public const int WebSocket = 6000;
    public const int Security = 7000;
}

/// <summary>访问日志选项。</summary>
public sealed class AccessLogOptions
{
    /// <summary>是否启用访问日志。默认启用。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>记录路径时是否包含查询串。默认不含——避免 token 等敏感参数落日志。</summary>
    public bool IncludeQueryString { get; set; }

    /// <summary>只记录慢于该阈值的请求（<see cref="TimeSpan.Zero"/> 表示全部记录）。</summary>
    public TimeSpan SlowRequestThreshold { get; set; } = TimeSpan.Zero;

    /// <summary>不记访问日志的路径。默认排除健康检查。</summary>
    public HashSet<string> ExcludedPaths { get; } = new(StringComparer.OrdinalIgnoreCase) { "/api/health" };

    /// <summary>采样率（1 = 全部记录，10 = 每 10 条记 1 条）。</summary>
    public int SampleEvery { get; set; } = 1;

    private long _counter;
    private readonly object _counterLock = new();

    /// <summary>按采样率判断本条是否应记录。</summary>
    internal bool ShouldSample()
    {
        if (SampleEvery <= 1) return true;

        lock (_counterLock)
        {
            _counter++;
            return _counter % SampleEvery == 0;
        }
    }
}
