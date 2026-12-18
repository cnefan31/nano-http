using System.Text.RegularExpressions;

namespace NanoHttp.Mcp.Internal;

/// <summary>
/// RFC 6570 级别的简化 URI 模板匹配：支持 <c>{var}</c>、<c>{+var}</c>、<c>{#var}</c> 与字面量段。
/// </summary>
internal static partial class UriTemplateMatcher
{
    /// <summary>把模板编译为正则并尝试匹配目标 URI。</summary>
    public static bool Match(string template, string uri)
    {
        if (template == uri) return true;
        if (template.IndexOf('{') < 0) return false;

        string pattern = "^" + Compile(template) + "$";
        try
        {
            return Regex.IsMatch(uri, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Compile(string template)
    {
        var sb = new System.Text.StringBuilder(template.Length * 2 + 8);
        int i = 0;
        while (i < template.Length)
        {
            char c = template[i];
            if (c == '{')
            {
                int close = template.IndexOf('}', i + 1);
                if (close < 0) { sb.Append(Regex.Escape(template[i..])); break; }

                string spec = template[(i + 1)..close];
                bool reserved = spec.StartsWith('+') || spec.StartsWith('#');
                string varSpec = spec.TrimStart('+', '#');

                // {var*,%2F} 之类的后缀：忽略前缀修饰符，按可变段处理。
                bool fold = varSpec.EndsWith('*') || varSpec.Contains(':');
                int comma = varSpec.IndexOf(',');
                if (comma >= 0) varSpec = varSpec[..comma];
                varSpec = varSpec.TrimEnd('*');

                if (fold) sb.Append(reserved ? ".+" : "[^/]+");
                else sb.Append(reserved ? ".+" : "[^/]+");

                i = close + 1;
                continue;
            }

            sb.Append(Regex.Escape(c.ToString()));
            i++;
        }
        return sb.ToString();
    }
}
