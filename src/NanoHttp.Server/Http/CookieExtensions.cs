using System.Text;
using NanoHttp.Http;

namespace NanoHttp.Server.Http;

/// <summary>Cookie 读写与下发。</summary>
public static class CookieExtensions
{
    /// <summary>Cookie 选项。</summary>
    public sealed class CookieOptions
    {
        /// <summary>作用域域名。</summary>
        public string? Domain { get; set; }

        /// <summary>作用路径，默认根。</summary>
        public string Path { get; set; } = "/";

        /// <summary>绝对过期时间。为空表示会话 Cookie。</summary>
        public DateTimeOffset? Expires { get; set; }

        /// <summary>true 时 JS 读不到，可降低 XSS 窃取风险。</summary>
        public bool HttpOnly { get; set; }

        /// <summary>true 时仅 HTTPS 传输。</summary>
        public bool Secure { get; set; }

        /// <summary>SameSite 策略，默认 Lax。</summary>
        public SameSiteMode SameSite { get; set; } = SameSiteMode.Lax;
    }

    /// <summary>SameSite 取值。</summary>
    public enum SameSiteMode
    {
        Unspecified = 0,
        None = 1,
        Lax = 2,
        Strict = 3,
    }

    /// <summary>下发 Cookie（同名多值以多条 Set-Cookie 追加）。</summary>
    public static void AppendCookie(this NanoResponse response, string key, string value, CookieOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        options ??= new CookieOptions();

        string header = BuildSetCookieHeader(key, value, options);
        response.Headers.Add("Set-Cookie", header);
    }

    /// <summary>下发删除 Cookie 的指令（Max-Age=0）。</summary>
    public static void DeleteCookie(this NanoResponse response, string key, string? path = "/", string? domain = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        var options = new CookieOptions
        {
            Path = string.IsNullOrEmpty(path) ? "/" : path,
            Domain = domain,
            Expires = DateTimeOffset.UnixEpoch,
        };
        response.Headers.Add("Set-Cookie", BuildSetCookieHeader(key, string.Empty, options, maxAge: 0));
    }

    /// <summary>清除全部 Set-Cookie 头。</summary>
    public static void ClearCookies(this NanoResponse response) => response.Headers.Remove("Set-Cookie");

    private static string BuildSetCookieHeader(string key, string value, CookieOptions options, int? maxAge = null)
    {
        var sb = new StringBuilder();
        sb.Append(key).Append('=').Append(value);

        if (!string.IsNullOrEmpty(options.Domain)) sb.Append("; Domain=").Append(options.Domain);
        sb.Append("; Path=").Append(string.IsNullOrEmpty(options.Path) ? "/" : options.Path);
        if (options.Expires is { } expires) sb.Append("; Expires=").Append(expires.UtcDateTime.ToString("r"));
        if (maxAge is int m) sb.Append("; Max-Age=").Append(m);
        if (options.HttpOnly) sb.Append("; HttpOnly");
        if (options.Secure) sb.Append("; Secure");

        sb.Append("; SameSite=").Append(options.SameSite switch
        {
            SameSiteMode.None => "None",
            SameSiteMode.Strict => "Strict",
            SameSiteMode.Lax => "Lax",
            _ => "Lax",
        });

        return sb.ToString();
    }
}
