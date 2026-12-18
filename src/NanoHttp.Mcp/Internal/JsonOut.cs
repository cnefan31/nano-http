using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NanoHttp.Mcp.Internal;

/// <summary>零反射的 JSON 写出helper：所有协议 JSON 都由 <see cref="Utf8JsonWriter"/> 手工写。</summary>
internal static class JsonOut
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>写一个 JSON 值并返回其文本。</summary>
    public static string Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>把一段 JSON 原样写进当前对象（属性名 + 原始值）。非法 JSON 抛 <see cref="JsonException"/>。</summary>
    public static void WriteRawProperty(this Utf8JsonWriter writer, string name, string rawJson)
    {
        writer.WritePropertyName(name);
        writer.WriteRawValue(rawJson, skipInputValidation: false);
    }
}
