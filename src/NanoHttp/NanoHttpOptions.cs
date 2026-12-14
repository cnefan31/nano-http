using Microsoft.Extensions.Logging;

namespace NanoHttp;

/// <summary>服务器级选项。</summary>
public sealed class NanoHttpOptions
{
    /// <summary>连接与请求限额。</summary>
    public NanoHttpLimits Limits { get; } = new();

    /// <summary>可选的日志器；未设置时不记录。上层可注入任意 ILogger 实现。</summary>
    public ILogger? Logger { get; set; }

    /// <summary>监听端点上是否默认启用 TCP_NODELAY（关闭 Nagle，降延迟）。</summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>accept 出现瞬时错误时的退避毫秒数。</summary>
    public int AcceptRetryDelayMilliseconds { get; set; } = 10;

    /// <summary>优雅停机时等待在途请求结束的最长时间。</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(10);
}
