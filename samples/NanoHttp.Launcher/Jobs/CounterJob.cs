using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Jobs;

/// <summary>计数器任务：每秒递增 <c>counter</c> 点位，并向事件日志写一条心跳。</summary>
public sealed class CounterJob : PeriodicJob
{
    private readonly DeviceState _state;
    private long _counter;

    /// <summary>构造。</summary>
    public CounterJob(DeviceState state, ILogger<CounterJob>? logger = null)
        : base(TimeSpan.FromSeconds(1), logger)
    {
        _state = state;
    }

    /// <inheritdoc/>
    public override string Name => "counter";

    /// <inheritdoc/>
    public override string Description => "每 1 秒递增 counter 点位并写一条心跳事件。";

    /// <inheritdoc/>
    protected override void Execute()
    {
        RunGuarded(() =>
        {
            _counter++;
            _state.UpdateFromJob("counter", _counter);
            _state.AppendEvent("heartbeat", $"counter = {_counter}");
        });
    }
}
