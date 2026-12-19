using NanoHttp.Launcher.Domain;

namespace NanoHttp.Launcher.Jobs;

/// <summary>后台任务注册表（供 HTTP / MCP 查询）。</summary>
public sealed class JobRegistry
{
    private readonly IReadOnlyList<PeriodicJob> _jobs;

    /// <summary>用任务集合构造。</summary>
    public JobRegistry(IEnumerable<PeriodicJob> jobs) => _jobs = jobs.ToList();

    /// <summary>全部后台任务。</summary>
    public IReadOnlyList<PeriodicJob> Jobs => _jobs;

    /// <summary>按名取任务。</summary>
    public PeriodicJob? Find(string name)
        => _jobs.FirstOrDefault(j => string.Equals(j.Name, name, StringComparison.OrdinalIgnoreCase));
}
