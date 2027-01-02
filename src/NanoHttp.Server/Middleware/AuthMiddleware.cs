using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NanoHttp.Http;
using NanoHttp.Server.Http;
using NanoHttp.Server.Logging;
using NanoHttp.Server.Routing;
using NanoHttp.Server.Security;

namespace NanoHttp.Server.Middleware;

/// <summary>鉴权中间件工厂。</summary>
public static class AuthMiddleware
{
    /// <summary>简单 Token 校验：比对 Authorization 头的原值（不剥离 Bearer 前缀）。</summary>
    public static MiddlewareDelegate SimpleToken(string expectedToken, IReadOnlySet<string> whiteList, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedToken);
        ArgumentNullException.ThrowIfNull(whiteList);

        return (request, response) =>
        {
            if (IsWhiteListed(request, whiteList)) return Task.FromResult(true);

            string? raw = request.Headers["Authorization"];
            if (string.Equals(raw, expectedToken, StringComparison.Ordinal))
            {
                return Task.FromResult(true);
            }

            NanoLogger.AuthRejected(logger ?? NullLogger.Instance, request.Method, request.Path, "token 不匹配");
            response.StatusCode = 401;
            return DenyAsync(response);
        };
    }

    /// <summary>Bearer Token 校验：剥离 <c>Bearer </c> 前缀后比对。</summary>
    public static MiddlewareDelegate BearerToken(string expectedToken, IReadOnlySet<string> whiteList, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedToken);
        ArgumentNullException.ThrowIfNull(whiteList);

        return (request, response) =>
        {
            if (IsWhiteListed(request, whiteList)) return Task.FromResult(true);

            string? token = request.ExtractToken();
            if (string.Equals(token, expectedToken, StringComparison.Ordinal))
            {
                return Task.FromResult(true);
            }

            response.StatusCode = 401;
            return DenyAsync(response);
        };
    }

    /// <summary>JWT 校验：验签 + 验 exp + 查黑名单。</summary>
    public static MiddlewareDelegate Jwt(
        string secret,
        IReadOnlySet<string> whiteList,
        ITokenRevocationStore? blacklist = null,
        TimeSpan? clockSkew = null,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        ArgumentNullException.ThrowIfNull(whiteList);

        return (request, response) =>
        {
            if (IsWhiteListed(request, whiteList)) return Task.FromResult(true);

            string? token = request.ExtractToken();
            if (string.IsNullOrEmpty(token))
            {
                NanoLogger.AuthRejected(logger ?? NullLogger.Instance, request.Method, request.Path, "缺少 token");
                response.StatusCode = 401;
                return DenyAsync(response);
            }

            if (!Security.Jwt.Verify(token, secret, clockSkew))
            {
                NanoLogger.AuthRejected(logger ?? NullLogger.Instance, request.Method, request.Path, "签名或有效期校验失败");
                response.StatusCode = 401;
                return DenyAsync(response);
            }

            if (blacklist is not null && blacklist.Contains(token))
            {
                NanoLogger.AuthRejected(logger ?? NullLogger.Instance, request.Method, request.Path, "token 已吊销");
                response.StatusCode = 401;
                return DenyAsync(response);
            }

            return Task.FromResult(true);
        };
    }

    private static bool IsWhiteListed(NanoRequest request, IReadOnlySet<string> whiteList)
        => whiteList.Contains(RouteTable.NormalizePath(request.Path));

    private static async Task<bool> DenyAsync(NanoResponse response)
    {
        int status = response.StatusCode;
        await response.WriteAsync(
            status == 401 ? "Unauthorized" : "Forbidden",
            ContentTypes.Plain,
            status).ConfigureAwait(false);
        return false;
    }
}
