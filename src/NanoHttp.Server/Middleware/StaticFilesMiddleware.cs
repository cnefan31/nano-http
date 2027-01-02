
using NanoHttp.Server.Routing;
using NanoHttp.Http;
using NanoHttp.Server.Http;
using NanoHttp.Server.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace NanoHttp.Server.Middleware;

/// <summary>一条静态文件重写规则（精确路径匹配，忽略大小写）。</summary>
public sealed class StaticFileRewriteRule
{
    /// <summary>要匹配的请求路径（如 <c>/_next/static/chunks/manifest.txt</c>）。</summary>
    public required string Path { get; init; }

    /// <summary>内部重写到的本地静态路径（如 <c>/index.html</c>）。与 <see cref="RedirectTo"/> 二选一。</summary>
    public string? RewriteTo { get; init; }

    /// <summary>外部重定向目标；只允许站点内绝对路径（以 '/' 开头且非 '//'，防开放重定向）。</summary>
    public string? RedirectTo { get; init; }

    /// <summary>重定向状态码，默认 302。</summary>
    public int RedirectStatusCode { get; init; } = 302;
}

/// <summary>静态托管扩展选项：精确 rewrite / redirect 与 SPA fallback（issue #1 第 6 项）。</summary>
public sealed class StaticFileOptions
{
    /// <summary>精确路径重写规则列表；优先于普通文件查找与 fallback。</summary>
    public IReadOnlyList<StaticFileRewriteRule> Rewrites { get; set; } = Array.Empty<StaticFileRewriteRule>();

    /// <summary>SPA 兜底文件（如 <c>/index.html</c>）；为 null 时关闭兜底。</summary>
    public string? FallbackFile { get; set; }

    /// <summary>兜底触发条件；为 null 用 <see cref="DefaultFallbackPredicate"/>。</summary>
    public Func<NanoRequest, bool>? FallbackPredicate { get; set; }

    /// <summary>
    /// 默认兜底条件：GET/HEAD 且 <c>Sec-Fetch-Dest: document</c>（浏览器导航请求，
    /// Fetch Metadata 标准头）。这样绝不会把 API 的 <c>fetch()</c>（<c>empty</c>）、
    /// 静态资源（<c>script</c>/<c>style</c>）或 curl 请求误兜底成 index.html。
    /// 老客户端请显式提供 <see cref="FallbackPredicate"/>。
    /// </summary>
    public static bool DefaultFallbackPredicate(NanoRequest request)
    {
        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? dest = request.Headers["Sec-Fetch-Dest"];
        if (!string.Equals(dest, "document", StringComparison.OrdinalIgnoreCase)) return false;

        ReadOnlySpan<char> path = request.Path.AsSpan().TrimEnd('/');
        int lastSlash = path.LastIndexOf('/');
        ReadOnlySpan<char> lastSegment = lastSlash >= 0 ? path[(lastSlash + 1)..] : path;
        return !lastSegment.Contains('.');
    }
}

/// <summary>
/// 静态文件托管。
/// <para>
/// 关键防护：
/// ① 路径解析走 GetFullPath + 前缀包含判定，挡 `..` 与编码绕过；
/// ② 隐藏文件（以 '.' 开头）一律拒绝；
/// ③ ETag 由「修改时间刻度 + 文件长度」构成，变更即变，无需读内容；
/// ④ If-None-Match 命中返回 304，省掉整个文件传输。
/// </para>
/// 注意：文件**不存在**时不终结请求而是放行（return true），让后续路由有机会处理该路径。
/// </summary>
public sealed class StaticFilesMiddleware
{
    private readonly string _urlPrefix;
    private readonly string _rootFullPath;
    private readonly int _maxAgeSeconds;
    private readonly StaticFileOptions? _options;

    /// <summary>日志器。默认 NullLogger，零开销。</summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <param name="urlPrefix">对外路由前缀，如 "/" 或 "/assets"。</param>
    /// <param name="rootFolder">本地文件夹。</param>
    /// <param name="maxAgeSeconds">强缓存秒数，0 表示只用 ETag 协商。</param>
    /// <param name="options">可选的 rewrite / redirect / SPA fallback 规则。</param>
    public StaticFilesMiddleware(string urlPrefix, string rootFolder, int maxAgeSeconds = 0, StaticFileOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootFolder);

        _urlPrefix = RouteTable.NormalizePath(urlPrefix ?? "/");
        if (_urlPrefix != "/" && !_urlPrefix.EndsWith('/')) _urlPrefix += "/";

        string root = Path.GetFullPath(rootFolder);
        _rootFullPath = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        _maxAgeSeconds = Math.Max(0, maxAgeSeconds);
        _options = options;
    }

    public Task<bool> InvokeAsync(NanoRequest request, NanoResponse response)
        => InvokeAsync(request, response, CancellationToken.None);

    public async Task<bool> InvokeAsync(NanoRequest request, NanoResponse response, CancellationToken ct)
    {
        // NanoRequest.Path 已在解析层做过百分号解码与点段折叠，这里直接用。
        string path = request.Path;

        if (!MatchesPrefix(path)) return true;

        if (_options?.Rewrites is { Count: > 0 } rules)
        {
            foreach (StaticFileRewriteRule rule in rules)
            {
                if (!string.Equals(RouteTable.NormalizePath(rule.Path), path, StringComparison.OrdinalIgnoreCase)) continue;

                if (rule.RedirectTo is not null)
                {
                    // 只允许站点内绝对路径：既不允许 "http://evil"，也不允许 "//evil"（协议相对）
                    string target = rule.RedirectTo;
                    if (!target.StartsWith('/') || target.StartsWith("//") || target.Contains('\r') || target.Contains('\n'))
                    {
                        response.StatusCode = 400;
                        return false;
                    }
                    response.StatusCode = rule.RedirectStatusCode is >= 300 and <= 399 ? rule.RedirectStatusCode : 302;
                    response.Headers["Location"] = target;
                    response.ContentLength = 0;
                    await response.CompleteAsync(ct).ConfigureAwait(false);
                    return false;
                }

                if (rule.RewriteTo is not null)
                {
                    path = RouteTable.NormalizePath(rule.RewriteTo);
                    break;
                }
            }
        }

        string relative = path.Length >= _urlPrefix.Length ? path[_urlPrefix.Length..] : string.Empty;
        relative = relative.TrimStart('/', '\\');

        // 目录式访问（空或以 / 结尾）自动找 index.html。
        if (relative.Length == 0 || relative.EndsWith('/') || relative.EndsWith('\\'))
        {
            relative += "index.html";
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(_rootFullPath, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            response.StatusCode = 400;
            return false;
        }

        // 容纳校验：解析后的绝对路径必须仍在根目录内。
        if (!fullPath.StartsWith(_rootFullPath, StringComparison.Ordinal))
        {
            response.StatusCode = 403;
            return false;
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            // SPA fallback：仅对满足条件的请求把本地查找指向 index.html 等兜底文件，
            // 不改写 request.Path（日志与后续路由仍看到原始路径）。
            if (_options?.FallbackFile is not null)
            {
                Func<NanoRequest, bool> predicate = _options.FallbackPredicate ?? StaticFileOptions.DefaultFallbackPredicate;
                if (predicate(request))
                {
                    string fallbackRelative = RouteTable.NormalizePath(_options.FallbackFile).TrimStart('/');
                    string fallbackFullPath;
                    try { fallbackFullPath = Path.GetFullPath(Path.Combine(_rootFullPath, fallbackRelative)); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        response.StatusCode = 400;
                        return false;
                    }
                    if (fallbackFullPath.StartsWith(_rootFullPath, StringComparison.Ordinal))
                    {
                        var fallbackInfo = new FileInfo(fallbackFullPath);
                        if (fallbackInfo.Exists && !fallbackInfo.Name.StartsWith('.'))
                        {
                            info = fallbackInfo;
                            fullPath = fallbackFullPath;
                        }
                    }
                }
            }
            if (!info.Exists) return true;
        }

        // 隐藏文件拒绝（.env / .git / .config 等）。
        if (info.Name.StartsWith('.'))
        {
            response.StatusCode = 403;
            return false;
        }

        string etag = BuildETag(info);
        response.Headers["ETag"] = etag;

        if (_maxAgeSeconds > 0)
        {
            response.Headers["Cache-Control"] = $"public, max-age={_maxAgeSeconds}";
        }
        else
        {
            // 不设强缓存，但仍允许协商缓存。
            response.Headers["Cache-Control"] = "no-cache";
        }

        string? ifNoneMatch = request.Headers["If-None-Match"];
        if (!string.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch.Contains(etag, StringComparison.Ordinal))
        {
            response.StatusCode = 304;
            response.ContentLength = 0;
            await response.CompleteAsync().ConfigureAwait(false);
            return false;
        }

        await response.SendFileAsync(fullPath, asAttachment: false, request, ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// 前缀匹配。根前缀 "/" 匹配一切；
    /// 其他前缀要求按段边界匹配，避免 "/assets" 误吃 "/assets-private"。
    /// </summary>
    private bool MatchesPrefix(string path)
    {
        if (_urlPrefix == "/") return true;
        if (!path.StartsWith(_urlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // 允许精确等于去掉尾斜杠的前缀。
            return string.Equals(path, _urlPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    /// <summary>ETag 由修改时间与长度构成：任一变化即视为内容变化。</summary>
    private static string BuildETag(FileInfo info)
        => $"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}\"";
}
