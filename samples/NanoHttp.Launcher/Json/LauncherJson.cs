using System.Text.Json.Serialization;

namespace NanoHttp.Launcher.Json;

/// <summary>Launcher 的 AOT 友好 JSON 上下文（NativeAOT 不允许反射式序列化）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(PointsResponse))]
[JsonSerializable(typeof(PointResponse))]
[JsonSerializable(typeof(WriteRequest))]
[JsonSerializable(typeof(WriteResponse))]
[JsonSerializable(typeof(EventsResponse))]
[JsonSerializable(typeof(JobsResponse))]
[JsonSerializable(typeof(JobResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(DiResponse))]
public partial class LauncherJson : JsonSerializerContext
{
}
