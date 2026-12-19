using Microsoft.Extensions.Logging;
using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Jobs;

/// <summary>采样任务：模拟传感器读数并按周期更新 <see cref="DeviceState"/>。</summary>
public sealed class SamplerJob : PeriodicJob
{
    private readonly DeviceState _state;
    private readonly Random _random = new(20261219);
    /// <summary>构造。</summary>
    public SamplerJob(DeviceState state, ILogger<SamplerJob>? logger = null)
        : base(TimeSpan.FromSeconds(1), logger)
    {
        _state = state;
    }

    /// <inheritdoc/>
    public override string Name => "sampler";

    /// <inheritdoc/>
    public override string Description => "每 1 秒模拟一次传感器读数（temperature / pressure / humidity）。";

    /// <inheritdoc/>
    protected override void Execute()
    {
        RunGuarded(() =>
        {
            // temperature 在 20~26 之间做缓慢正弦漂移
            double t = DateTime.UtcNow.TimeOfDay.TotalSeconds;
            double temp = 23 + 3 * Math.Sin(t / 30.0);
            _state.UpdateFromJob("temperature", Math.Round(temp, 3));

            // pressure 在 100~105 抖动
            _state.UpdateFromJob("pressure", Math.Round(102.5 + _random.NextDouble() * 2.5, 3));

            // humidity 在 45~55 抖动
            _state.UpdateFromJob("humidity", Math.Round(50 + _random.NextDouble() * 5, 3));
        });
    }
}
