using Microsoft.Extensions.Logging;

namespace NanoHttp.OpcUa;

/// <summary>库内部日志（<see cref="LoggerMessageAttribute"/> 源生成，零装箱）。未设置 logger 时全部跳过。</summary>
internal static partial class OpcUaLogging
{
    /// <summary>服务已启动。</summary>
    [LoggerMessage(EventId = 1101, Level = LogLevel.Information, Message = "NanoHttp.OpcUa 启动：{Endpoint}")]
    public static partial void ServerStarted(ILogger logger, string endpoint);

    /// <summary>服务已停止。</summary>
    [LoggerMessage(EventId = 1102, Level = LogLevel.Information, Message = "NanoHttp.OpcUa 停止")]
    public static partial void ServerStopped(ILogger logger);

    /// <summary>接受连接失败（瞬时错误）。</summary>
    [LoggerMessage(EventId = 1103, Level = LogLevel.Warning, Message = "accept 中断：{Reason}")]
    public static partial void AcceptFailed(ILogger logger, string reason);

    /// <summary>连接处理异常。</summary>
    [LoggerMessage(EventId = 3101, Level = LogLevel.Error, Message = "OPC UA 连接处理异常")]
    public static partial void ConnectionError(ILogger logger, Exception ex);

    /// <summary>客户端被拒绝（超过限额或协议错误）。</summary>
    [LoggerMessage(EventId = 2101, Level = LogLevel.Debug, Message = "连接被拒绝：{Reason}")]
    public static partial void ConnectionRejected(ILogger logger, string reason);

    /// <summary>会话创建 / 激活 / 关闭。</summary>
    [LoggerMessage(EventId = 2102, Level = LogLevel.Debug, Message = "会话 {Event}：user={User}")]
    public static partial void SessionEvent(ILogger logger, string @event, string? user);

    /// <summary>明文口令告警：SecurityPolicy None 下启用用户名认证。</summary>
    [LoggerMessage(EventId = 1104, Level = LogLevel.Warning,
        Message = "已启用用户名认证，但安全策略是 None：用户名与口令在网络上明文传输，只能用于内网或回环。需要加密请前置 TLS 隧道")]
    public static partial void UserNameOverPlaintext(ILogger logger);
}
