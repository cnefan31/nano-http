using System.Net;
using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>NanoRequest 的读取扩展。所有方法对异常输入返回安全默认值，不抛。</summary>
public static class RequestExtensions
{
    /// <summary>同步读取请求体为 UTF-8 文本。仅用于小体量场景；大文件请用 SaveFileAsync。</summary>
    public static string ReadBodyAsString(this NanoRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return reader.ReadToEnd();
    }

    /// <summary>异步读取请求体为 UTF-8 文本，不阻塞线程池线程。</summary>
    public static async Task<string> ReadBodyAsStringAsync(this NanoRequest request, CancellationToken ct = default)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <summary>取查询参数原始字符串；不存在返回 null。键忽略大小写。</summary>
    public static string? GetQuery(this NanoRequest request, string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        return request.Query.TryGetValue(key, out string? value) ? value : null;
    }

    /// <summary>
    /// 强类型读取查询参数。转换失败或缺失时返回 default。
    /// 支持 string/int/long/double/decimal/bool/DateTime/Guid/枚举。
    /// </summary>
    public static T? GetQuery<T>(this NanoRequest request, string key)
    {
        string? raw = request.GetQuery(key);
        return string.IsNullOrEmpty(raw) ? default : ConvertValue<T>(raw);
    }

    /// <summary>
    /// 强类型读取路径参数（配合 <c>{name}</c> 路由捕获）。转换失败或缺失时返回 default。
    /// 支持 string/int/long/double/decimal/bool/DateTime/Guid/枚举，零反射、AOT 友好。
    /// </summary>
    public static T? GetRouteValue<T>(this NanoRequest request, string name)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (name is null || !request.RouteValues.TryGetValue(name, out string? raw)) return default;
        return string.IsNullOrEmpty(raw) ? default : ConvertValue<T>(raw);
    }

    /// <summary>零反射字符串到标量与枚举的转换；失败返回 default。</summary>
    internal static T? ConvertValue<T>(string raw)
    {
        Type t = typeof(T);
        Type target = Nullable.GetUnderlyingType(t) ?? t;

        try
        {
            if (target == typeof(string)) return (T)(object)raw;
            if (target == typeof(int)) return (T)(object)int.Parse(raw);
            if (target == typeof(long)) return (T)(object)long.Parse(raw);
            if (target == typeof(double)) return (T)(object)double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
            if (target == typeof(decimal)) return (T)(object)decimal.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
            if (target == typeof(bool))
            {
                string v = raw.Trim().ToLowerInvariant();
                bool parsed = v is "1" or "true" or "yes" or "on";
                return (T)(object)parsed;
            }
            if (target == typeof(DateTime)) return (T)(object)DateTime.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
            if (target == typeof(Guid)) return (T)(object)Guid.Parse(raw);
            if (target.IsEnum) return (T)Enum.Parse(target, raw, ignoreCase: true);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // 转换失败返回默认值，不向调用方抛。
        }
        return default;
    }

    /// <summary>解析查询串为字典（键忽略大小写，值取首个）。</summary>
    public static Dictionary<string, string> ParseQuery(this NanoRequest request)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> pair in request.Query)
        {
            result[pair.Key] = pair.Value;
        }
        return result;
    }

    /// <summary>解析 application/x-www-form-urlencoded 表单体。非表单类型或读取失败时返回空字典。</summary>
    public static Dictionary<string, string> ParseForm(this NanoRequest request)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!request.HasEntityBody) return result;

        string? contentType = request.ContentType;
        if (contentType is null ||
            !contentType.StartsWith(ContentTypes.FormUrlEncoded, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        try
        {
            string body = request.ReadBodyAsString();
            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string k = WebUtility.UrlDecode(pair[..eq]);
                string v = WebUtility.UrlDecode(pair[(eq + 1)..]);
                if (k.Length > 0) result[k] = v;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 连接中断等：返回已解析部分。
        }
        return result;
    }

    /// <summary>取请求头中的 Token。会剥离 <c>Bearer </c> / <c>Basic </c> 前缀。</summary>
    public static string? GetToken(this NanoRequest request)
    {
        string? raw = request.Headers["Authorization"];
        if (string.IsNullOrEmpty(raw)) return null;

        if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return raw[7..].Trim();
        if (raw.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return raw[6..].Trim();
        return raw.Trim();
    }

    /// <summary>按优先级提取 token：Authorization 头 → <c>?token=</c> → <c>nano_token</c> cookie。</summary>
    public static string? ExtractToken(this NanoRequest request)
    {
        string? fromHeader = request.GetToken();
        if (!string.IsNullOrEmpty(fromHeader)) return fromHeader;

        string? fromQuery = request.GetQuery("token");
        if (!string.IsNullOrEmpty(fromQuery)) return fromQuery;

        string? fromCookie = request.GetCookie("nano_token");
        if (!string.IsNullOrEmpty(fromCookie)) return fromCookie;

        return null;
    }

    /// <summary>取 Cookie 值。存在返回 true 并输出值，否则 false。</summary>
    public static bool TryGetCookie(this NanoRequest request, string key, out string? value)
    {
        value = null;
        if (string.IsNullOrEmpty(key)) return false;
        if (request.Cookies.TryGetValue(key, out string? found))
        {
            value = found;
            return true;
        }
        return false;
    }
}
