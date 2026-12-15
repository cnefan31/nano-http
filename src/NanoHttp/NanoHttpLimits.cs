namespace NanoHttp;

/// <summary>
/// 连接与请求限额。默认值与 Kestrel 对齐（见仓库 docs/PERFORMANCE.md 与上游
/// <c>KestrelServerLimits</c> 的默认值）。
/// </summary>
public sealed class NanoHttpLimits
{
    /// <summary>最大并发连接数，超出后新连接直接关闭。</summary>
    public int MaxConcurrentConnections { get; set; } = 1024;

    /// <summary>请求行最大字节数（含方法、目标、版本）。超限回 414。</summary>
    public int MaxRequestLineSize { get; set; } = 8 * 1024;

    /// <summary>全部请求头总字节上限。超限回 431。</summary>
    public int MaxRequestHeadersTotalSize { get; set; } = 32 * 1024;

    /// <summary>请求头个数上限。超限回 431。</summary>
    public int MaxRequestHeaderCount { get; set; } = 100;

    /// <summary>请求体最大字节数。超限回 413。</summary>
    public long MaxRequestBodySize { get; set; } = 30L * 1024 * 1024;

    /// <summary>从连接建立/上一请求结束到请求头读完的最长时间。超时回 408。</summary>
    public TimeSpan RequestHeadersTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>keep-alive 空闲等待时间。超时静默关闭连接。</summary>
    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(130);

    /// <summary>请求体相邻两次读取之间的最长等待时间。超时回 408 并断开。</summary>
    public TimeSpan RequestBodyTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>请求体最小数据率（字节/秒），慢速攻击防护。0 表示关闭该检查。</summary>
    public long MinRequestBodyDataRateBytesPerSecond { get; set; } = 240;

    /// <summary>最小数据率检查的宽限期（自首次读取请求体起算）。</summary>
    public TimeSpan MinRequestBodyDataRateGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>单次从 socket 读取的缓冲区大小。</summary>
    public int ReadBufferSize { get; set; } = 4096;

    /// <summary>handler 未消费完请求体时，最多代为排空多少字节；超出则关闭连接（防走私）。</summary>
    public int MaxDrainBytes { get; set; } = 64 * 1024;

    /// <summary>响应是否附带 Server 头。</summary>
    public bool AddServerHeader { get; set; } = true;

    /// <summary>Server 头的值。</summary>
    public string ServerHeader { get; set; } = "NanoHttp";
}
