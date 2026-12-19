using NanoHttp.Launcher.Json;

namespace NanoHttp.Launcher.Domain;

/// <summary>
/// 依赖注入生命周期探针：构造时从同一个容器取单例 / 作用域 / 瞬态三个服务，
/// 记下各自的实例号与「被取到的次数」。跨协议共用一个 <c>IServiceProvider</c>。
/// </summary>
public sealed class ScopeProbe
{
    /// <summary>构造函数注入三个生命周期的探针。</summary>
    public ScopeProbe(SingletonProbe singleton, ScopedProbe scoped, TransientProbe transient)
    {
        SingletonId = singleton.Id;
        ScopedId = scoped.Id;
        TransientId = transient.Id;
        SingletonCalls = singleton.Calls;
        ScopedCalls = scoped.Calls;
        TransientCalls = transient.Calls;
    }

    /// <summary>单例服务的实例号。</summary>
    public int SingletonId { get; }

    /// <summary>作用域服务的实例号。</summary>
    public int ScopedId { get; }

    /// <summary>瞬态服务的实例号。</summary>
    public int TransientId { get; }

    /// <summary>单例被取到的次数。</summary>
    public int SingletonCalls { get; }

    /// <summary>作用域被取到的次数。</summary>
    public int ScopedCalls { get; }

    /// <summary>瞬态被取到的次数。</summary>
    public int TransientCalls { get; }
}

/// <summary>单例探针。</summary>
public sealed class SingletonProbe
{
    private static int s_next;
    private int _calls;

    /// <summary>构造。</summary>
    public SingletonProbe() => Id = Interlocked.Increment(ref s_next);

    /// <summary>实例号。</summary>
    public int Id { get; }

    /// <summary>被取到的次数。</summary>
    public int Calls => Interlocked.Increment(ref _calls);
}

/// <summary>作用域探针。</summary>
public sealed class ScopedProbe
{
    private static int s_next;
    private int _calls;

    /// <summary>构造。</summary>
    public ScopedProbe() => Id = Interlocked.Increment(ref s_next);

    /// <summary>实例号。</summary>
    public int Id { get; }

    /// <summary>被取到的次数。</summary>
    public int Calls => Interlocked.Increment(ref _calls);
}

/// <summary>瞬态探针。</summary>
public sealed class TransientProbe
{
    private static int s_next;
    private int _calls;

    /// <summary>构造。</summary>
    public TransientProbe() => Id = Interlocked.Increment(ref s_next);

    /// <summary>实例号。</summary>
    public int Id { get; }

    /// <summary>被取到的次数。</summary>
    public int Calls => Interlocked.Increment(ref _calls);
}
