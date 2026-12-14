using Microsoft.Extensions.Logging;

namespace NanoHttp.Server.Logging;

/// <summary>
/// 服务端内部日志的轻量封装：依赖 <see cref="ILogger"/> 抽象，源生成零装箱。
/// </summary>
public static partial class NanoLogger
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "NanoHttp.Server 启动：{Prefix}（模式 {Mode}）")]
    public static partial void ServerStarted(ILogger logger, string prefix, string mode);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Information, Message = "NanoHttp.Server 停止：{Prefix}")]
    public static partial void ServerStopped(ILogger logger, string prefix);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "{Method} {Path} {Status} {ElapsedMs}ms")]
    public static partial void RequestCompleted(ILogger logger, string method, string path, int status, double elapsedMs);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning, Message = "路由未命中：{Method} {Path}")]
    public static partial void RouteNotFound(ILogger logger, string method, string path);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "方法不允许：{Method} {Path}（允许 {Allowed}）")]
    public static partial void MethodNotAllowed(ILogger logger, string method, string path, string allowed);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Error, Message = "请求处理异常：{Method} {Path}")]
    public static partial void UnhandledException(ILogger logger, Exception ex, string method, string path);

    [LoggerMessage(EventId = 4001, Level = LogLevel.Warning, Message = "鉴权失败：{Method} {Path}（{Reason}）")]
    public static partial void AuthRejected(ILogger logger, string method, string path, string reason);

    [LoggerMessage(EventId = 5001, Level = LogLevel.Warning, Message = "拒绝 dotfile 访问：{Path}")]
    public static partial void DotFileRejected(ILogger logger, string path);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Warning, Message = "拒绝越权路径：{Path}")]
    public static partial void PathOutsideRootRejected(ILogger logger, string path);

    [LoggerMessage(EventId = 6001, Level = LogLevel.Information, Message = "WebSocket 连接建立：{ClientId}（在线 {Online}）")]
    public static partial void WebSocketConnected(ILogger logger, string clientId, int online);

    [LoggerMessage(EventId = 6002, Level = LogLevel.Information, Message = "WebSocket 连接关闭：{ClientId}（在线 {Online}）")]
    public static partial void WebSocketDisconnected(ILogger logger, string clientId, int online);

    [LoggerMessage(EventId = 6003, Level = LogLevel.Warning, Message = "WebSocket 连接数达到上限 {Max}，拒绝新连接")]
    public static partial void WebSocketRejected(ILogger logger, int max);

    [LoggerMessage(EventId = 6004, Level = LogLevel.Warning, Message = "WebSocket 消息过大：{ClientId}，已断开")]
    public static partial void WebSocketMessageTooLarge(ILogger logger, string clientId);

    [LoggerMessage(EventId = 6005, Level = LogLevel.Debug, Message = "WebSocket 心跳超时：{ClientId}，已断开")]
    public static partial void WebSocketHeartbeatTimeout(ILogger logger, string clientId);

    [LoggerMessage(EventId = 7001, Level = LogLevel.Warning, Message = "SSRF 拦截：{Url}（{Verdict}）")]
    public static partial void SsrfBlocked(ILogger logger, string url, string verdict);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Warning, Message = "限流触发：{Key}")]
    public static partial void RateLimited(ILogger logger, string key);

    [LoggerMessage(EventId = 7003, Level = LogLevel.Warning, Message = "CORS 拒绝未授权来源：{Origin}")]
    public static partial void CorsRejected(ILogger logger, string origin);
}
