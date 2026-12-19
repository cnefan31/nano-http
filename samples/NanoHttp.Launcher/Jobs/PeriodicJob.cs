using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Jobs;

/// <summary>
/// 一个后台任务（<see cref="BackgroundService"/>）的通用基类：按固定周期执行，
/// 记录执行次数与最后执行时刻，异常不终止任务。
/// </summary>
public abstract class PeriodicJob : BackgroundService
{
    private readonly TimeSpan _period;
    private long _runs;
    private DateTime _lastRunAt = DateTime.MinValue;
    private string? _lastError;

    /// <summary>用执行周期与日志器构造。</summary>
    protected PeriodicJob(TimeSpan period, ILogger? logger)
    {
        _period = period;
        Logger = logger;
    }

    /// <summary>可选的日志器。</summary>
    protected ILogger? Logger { get; }

    /// <summary>任务名（用于 API 展示）。</summary>
    public abstract string Name { get; }

    /// <summary>任务说明。</summary>
    public abstract string Description { get; }

    /// <summary>已执行次数。</summary>
    public long Runs => Interlocked.Read(ref _runs);

    /// <summary>最后一次执行时刻（UTC）。</summary>
    public DateTime LastRunAt => _lastRunAt;

    /// <summary>最后一次错误（成功时为 null）。</summary>
    public string? LastError => _lastError;

    /// <summary>执行周期。</summary>
    public TimeSpan Period => _period;

    /// <summary>单次执行（派生类实现）。</summary>
    protected abstract void Execute();

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_period);
        try
        {
            Execute();   // 启动即跑一次
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                Execute();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机
        }
    }

    /// <summary>带统计与异常保护的执行包装。</summary>
    protected void RunGuarded(Action action)
    {
        try
        {
            action();
            Interlocked.Increment(ref _runs);
            _lastRunAt = DateTime.UtcNow;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Logger?.LogWarning(ex, "后台任务 {Job} 执行失败", Name);
        }
    }
}
