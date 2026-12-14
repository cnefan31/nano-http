using NanoHttp.Http;

namespace NanoHttp.Server;

/// <summary>
/// 当前请求的依赖注入作用域。
/// <para>
/// 用 <see cref="AsyncLocal{T}"/> 承载当前逻辑调用链的作用域，语义与
/// ASP.NET Core 的 <c>HttpContext.RequestServices</c> 一致：同请求内多层 await 共享，并发请求隔离。
/// </para>
/// </summary>
public static class RequestScope
{
    private static readonly AsyncLocal<IServiceProvider?> CurrentProvider = new();

    /// <summary>当前请求的服务提供者。未启用依赖注入时为 null。</summary>
    public static IServiceProvider? Current
    {
        get => CurrentProvider.Value;
        internal set => CurrentProvider.Value = value;
    }

    /// <summary>从当前请求作用域解析服务；未启用 DI 或未注册时返回 null。</summary>
    public static T? Resolve<T>() where T : class
        => Current?.GetService(typeof(T)) as T;

    /// <summary>从当前请求作用域解析必需服务；未注册则抛异常。</summary>
    public static T Require<T>() where T : class
        => Current?.GetService(typeof(T)) as T
           ?? throw new InvalidOperationException(
               $"服务 {typeof(T).FullName} 未注册，或当前请求不在依赖注入作用域内。");
}

/// <summary>供处理器便捷取服务的扩展。</summary>
public static class RequestScopeExtensions
{
    /// <summary>取当前请求的服务提供者。</summary>
    public static IServiceProvider Services(this NanoRequest request)
    {
        _ = request;
        return RequestScope.Current
               ?? throw new InvalidOperationException(
                   "当前请求没有依赖注入作用域。请用 AddNanoServer 注册（通用主机模式），或手动设置 NanoWebServer.ServiceProvider。");
    }

    /// <summary>取当前请求作用域内的服务；未注册返回 null。</summary>
    public static T? GetService<T>(this NanoRequest request) where T : class
    {
        _ = request;
        return RequestScope.Resolve<T>();
    }

    /// <summary>取当前请求作用域内的必需服务；未注册抛异常。</summary>
    public static T RequireService<T>(this NanoRequest request) where T : class
    {
        _ = request;
        return RequestScope.Require<T>();
    }
}
