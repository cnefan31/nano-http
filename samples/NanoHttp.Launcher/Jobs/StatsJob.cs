using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Jobs;

/// <summary>事件清理任务：每 30 秒记录一次运行统计。</summary>
public sealed class StatsJob : PeriodicJob
{
    private readonly DeviceState _state;

    /// <summary>构造。</summary>
    public StatsJob(DeviceState state, ILogger<StatsJob>? logger = null)
        : base(TimeSpan.FromSeconds(30), logger)
    {
        _state = state;
    }

    /// <inheritdoc/>
    public override string Name => "stats";

    /// <inheritdoc/>
    public override string Description => "每 30 秒写一条运行统计事件（uptime / 点位数）。";

    /// <inheritdoc/>
    protected override void Execute()
    {
        RunGuarded(() =>
        {
            _state.AppendEvent("stats",
                FormattableString.Invariant($"uptime={_state.UptimeSeconds:F1}s points={_state.Snapshot().Count}"));
        });
    }
}
