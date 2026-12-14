using System.Text.Json.Serialization;

namespace NanoHttp.Sample;

/// <summary>AOT 友好的 JSON 序列化上下文（NativeAOT 不允许反射式序列化）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(RuntimeInfo))]
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(TaskListResponse))]
[JsonSerializable(typeof(TaskCreateResponse))]
[JsonSerializable(typeof(TaskDeleteResponse))]
[JsonSerializable(typeof(CookieResponse))]
[JsonSerializable(typeof(UploadResponse))]
[JsonSerializable(typeof(UpstreamResponse))]
[JsonSerializable(typeof(DiInfo))]
[JsonSerializable(typeof(InfoResponse))]
[JsonSerializable(typeof(ProtocolSummary))]
[JsonSerializable(typeof(ProtocolResult))]
public partial class SampleJson : JsonSerializerContext
{
}

/// <summary>健康检查响应。</summary>
public sealed record HealthResponse(string Status, string Runtime);

/// <summary>运行时信息。</summary>
public sealed record RuntimeInfo(string Runtime, int Cpus, bool IsAot);

/// <summary>登录响应。</summary>
public sealed record LoginResponse(string Token, long Exp);

/// <summary>任务列表响应。</summary>
public sealed record TaskListResponse(int Code, int Total, TaskItem[] Items);

/// <summary>任务项。</summary>
public sealed record TaskItem(string Id, string Title, bool Done);

/// <summary>新建任务响应。</summary>
public sealed record TaskCreateResponse(string Id, string Title, bool Done);

/// <summary>删除任务响应。</summary>
public sealed record TaskDeleteResponse(int Code, string Deleted);

/// <summary>Cookie 响应。</summary>
public sealed record CookieResponse(int Code, string Sid, bool Reused);

/// <summary>上传响应。</summary>
public sealed record UploadResponse(int Code, string Name);

/// <summary>上游探活响应。</summary>
public sealed record UpstreamResponse(int Code, int Status);

/// <summary>DI 演示响应。</summary>
public sealed record DiInfo(int Counter);

/// <summary>请求信息响应。</summary>
public sealed record InfoResponse(string Method, string Path, string Query, string Scheme, string Http, string? Remote);

/// <summary>协议级自测汇总。</summary>
public sealed record ProtocolSummary(int Pass, int Fail, ProtocolResult[] Items);

/// <summary>协议级自测单项结果。</summary>
public sealed record ProtocolResult(string Name, int Expect, int Actual, bool Ok, string Detail);
