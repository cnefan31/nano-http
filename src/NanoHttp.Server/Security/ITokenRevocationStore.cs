namespace NanoHttp.Server.Security;

/// <summary>
/// JWT 令牌撤销存储接口（issue #1 第 7 项持久化抽象）。
/// <para>
/// 默认实现是进程内 <see cref="TokenBlacklist"/>，重启即丢；应用可实现 Redis / SQLite / 文件
/// 等持久后端并在 <c>NanoWebServer.UseJwtAuth</c> 注入。方法保持同步，与每请求鉴权热路径一致；
/// 持久实现可在内存缓存命中后异步落库，或借 <see cref="CleanExpired"/> 定期清理。
/// </para>
/// <para>
/// <c>expireAtUnixSeconds</c> 是<b>绝对 Unix 秒时间戳</b>（通常取 token 的 exp），不是 TTL。
/// </para>
/// </summary>
public interface ITokenRevocationStore
{
    /// <summary>把 <paramref name="tokenId"/> 加入撤销名单，直到 <paramref name="expireAtUnixSeconds"/>。</summary>
    void Add(string tokenId, long expireAtUnixSeconds);

    /// <summary>是否已撤销；已过期的条目可顺带清理并返回 false。</summary>
    bool Contains(string? tokenId);

    /// <summary>移出撤销名单（误封时用）。</summary>
    bool Remove(string tokenId);

    /// <summary>清理所有已过期条目，返回清理数量。</summary>
    int CleanExpired();
}
