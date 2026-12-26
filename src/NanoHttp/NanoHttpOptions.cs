using System.Net;
using System.Net.Sockets;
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

    /// <summary>监听套接字的连接排队上限（listen backlog）。默认 512，与 Kestrel 的 <c>SocketTransportOptions.Backlog</c> 一致。</summary>
    public int Backlog { get; set; } = 512;

    /// <summary>
    /// 自定义监听套接字的创建方式：入参是要绑定的端点，实现者负责 <c>Bind</c>（与 Kestrel 的
    /// <c>SocketTransportOptions.CreateBoundListenSocket</c> 同语义）。为 null 时用库内默认实现。
    /// <para>
    /// 用途与 Kestrel 相同：需要在监听 socket 上设置特殊选项（如 <c>SO_REUSEPORT</c> 让多个进程
    /// 共享端口）时，在这里返回自建的 <see cref="Socket"/>。注意 <c>SO_REUSEPORT</c> 的端口共享
    /// 语义由内核决定——macOS 上连接会全部落到最后绑定的 socket，Linux 上才按四元组散列分发。
    /// </para>
    /// <para>返回 null 时回退到默认实现（便于「只在某些环境启用」的用法）。</para>
    /// </summary>
    public Func<IPEndPoint, Socket?>? CreateBoundListenSocket { get; set; }

    /// <summary>优雅停机时等待在途请求结束的最长时间。</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 允许 HTTP/1 请求 target 中出现字面量 <c>#</c>（origin-form 与 absolute-form）。默认 <c>false</c>（拒绝，回 400）。
    /// <para>
    /// 对齐 Kestrel v10.0.16 修复（上游 PR #70578）：RFC 9112 path-and-query 语法不允许字面量 <c>#</c>，
    /// 若前端代理把 <c>#</c> 当片段分隔符而后端当路径字符，会造成路由/鉴权解析不一致。
    /// <c>%23</c> 编码不受影响。对应上游 AppContext 开关 <c>Microsoft.AspNetCore.Server.Kestrel.AllowFragmentInRequestTarget</c>。
    /// </para>
    /// </summary>
    public bool AllowFragmentInRequestTarget { get; set; }

    /// <summary>
    /// 收到同时含 <c>Transfer-Encoding</c> 与 <c>Content-Length</c> 的请求后，处理完当前请求仍保持 keep-alive。
    /// 默认 <c>false</c>：以 TE 为准处理当前请求，响应后关闭连接（回 <c>Connection: close</c>）。
    /// <para>
    /// 对齐 Kestrel v10.0.14 修复（上游 PR #66671，RFC 9112 §6.1）：两种长度头并存可能是请求走私尝试，
    /// 无论按哪种框架处理当前请求，都必须关闭连接。对应上游 AppContext 开关
    /// <c>Microsoft.AspNetCore.Server.Kestrel.AllowKeepAliveAfterCLTE</c>。
    /// </para>
    /// </summary>
    public bool AllowKeepAliveAfterClTe { get; set; }
}
