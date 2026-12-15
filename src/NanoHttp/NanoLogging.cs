using Microsoft.Extensions.Logging;

namespace NanoHttp;

/// <summary>库内部日志消息，全部走 <see cref="LoggerMessageAttribute"/> 源生成，零装箱。</summary>
internal static partial class NanoLogging
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "NanoHttp 启动：{Endpoints}")]
    public static partial void ServerStarted(ILogger logger, string endpoints);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Information, Message = "NanoHttp 停止")]
    public static partial void ServerStopped(ILogger logger);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "accept 中断，{DelayMs}ms 后重试：{Reason}")]
    public static partial void AcceptLoopRetry(ILogger logger, int delayMs, string reason);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Debug, Message = "请求被拒绝（{Status}）：{Reason} {Detail}")]
    public static partial void RequestRejected(ILogger logger, int status, string reason, string detail);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Error, Message = "连接处理异常")]
    public static partial void ConnectionError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Error, Message = "请求处理器异常")]
    public static partial void HandlerError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Warning, Message = "写 100-continue 失败：{Reason}")]
    public static partial void ContinueWriteFailed(ILogger logger, string reason);
}

/// <summary>日志器为空时的空实现。</summary>
internal static class NullLoggerHolder
{
    public static readonly ILogger Instance = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
}
