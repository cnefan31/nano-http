using System.Text.Json.Serialization;

namespace NanoHttp.Sample;

/// <summary>AOT 友好的 JSON 序列化上下文（NativeAOT 不允许反射式序列化）。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RuntimeInfo))]
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(DiInfo))]
[JsonSerializable(typeof(InfoResponse))]
public partial class SampleJson : JsonSerializerContext
{
}

/// <summary>DI 演示响应。</summary>
public sealed record DiInfo(int Counter);

/// <summary>请求信息响应。</summary>
public sealed record InfoResponse(string Method, string Path, string Query, string Scheme, string Http, string? Remote);
