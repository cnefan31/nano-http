using System.Net;
using System.Net.WebSockets;
using NanoHttp.Parsing;

namespace NanoHttp.Http;

/// <summary>
/// 一次 HTTP 请求。只读模型，由连接层在解析完成后填充。
/// </summary>
public sealed class NanoRequest
{
    private readonly Internal.NanoConnection _connection;

    internal NanoRequest(Internal.NanoConnection connection) => _connection = connection;

    /// <summary>请求方法名，如 GET / POST / 自定义方法。</summary>
    public string Method { get; internal set; } = "GET";

    /// <summary>原始请求目标（含查询串），如 <c>/api/items?page=2</c>。</summary>
    public string Target { get; internal set; } = "/";

    /// <summary>原始路径部分（百分号编码未被解码，不含查询串），如 <c>/a%20b</c>。</summary>
    public string Path { get; internal set; } = "/";

    /// <summary>查询串（含前导 <c>?</c>）；无查询串时为空串。</summary>
    public string QueryString { get; internal set; } = string.Empty;

    /// <summary>协议方案：<c>http</c> 或 <c>https</c>。</summary>
    public string Scheme { get; internal set; } = "http";

    /// <summary>Host 头原值。</summary>
    public string Host { get; internal set; } = string.Empty;

    /// <summary>HTTP 协议版本。</summary>
    public HttpVersion HttpVersion { get; internal set; } = HttpVersion.Http11;

    /// <summary>
    /// 请求头集合（名字大小写不敏感）。
    /// <para>直接引用连接层的解析结果，不复制：早期实现每请求枚举复制一遍，
    /// 实测 20 个头即多花 ~2 KB。请求对象只在本次处理期间有效，不可跨请求缓存。</para>
    /// </summary>
    public NanoHeaderCollection Headers
    {
        get => _headers ??= new NanoHeaderCollection();
        internal set => _headers = value;
    }
    private NanoHeaderCollection? _headers;

    /// <summary>请求体流。无请求体时为空流。读取到 Content-Length/chunked 边界即结束。</summary>
    public Stream InputStream { get; internal set; } = Stream.Null;

    /// <summary>Content-Length 值；无该头时为 -1。</summary>
    public long ContentLength64 { get; internal set; } = -1;

    /// <summary>Content-Type 头。</summary>
    public string? ContentType => Headers["Content-Type"];

    /// <summary>是否有请求体（Content-Length &gt; 0 或 chunked）。</summary>
    public bool HasEntityBody { get; internal set; }

    /// <summary>对端地址。</summary>
    public IPEndPoint? RemoteEndPoint { get; internal set; }

    /// <summary>本端地址。</summary>
    public IPEndPoint? LocalEndPoint { get; internal set; }

    /// <summary>连接断开或收到停机信号时取消。</summary>
    public CancellationToken RequestAborted { get; internal set; }

    /// <summary>是否 WebSocket 升级请求（GET + Upgrade: websocket + Connection: Upgrade）。</summary>
    public bool IsWebSocketRequest
        => HttpVersion == HttpVersion.Http11
           && string.Equals(Method, "GET", StringComparison.OrdinalIgnoreCase)
           && (Headers["Upgrade"]?.Contains("websocket", StringComparison.OrdinalIgnoreCase) ?? false)
           && (Headers["Connection"]?.Contains("upgrade", StringComparison.OrdinalIgnoreCase) ?? false);

    private Dictionary<string, string>? _query;
    private Dictionary<string, string>? _cookies;
    private Dictionary<string, string>? _routeValues;

    private static readonly IReadOnlyDictionary<string, string> EmptyRouteValues =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 路由路径参数（如 <c>/api/items/{id}</c> 命中 <c>/api/items/42</c> 时 <c>RouteValues["id"] == "42"</c>）。
    /// 键忽略大小写；未命中参数路由时为空字典，零分配。请求对象复用时会在下次请求前清空。
    /// </summary>
    public IReadOnlyDictionary<string, string> RouteValues => _routeValues ?? EmptyRouteValues;

    /// <summary>由路由匹配填入捕获值；只在命中含参数路由时分配。</summary>
    internal void SetRouteValues(string[]? names, string[]? values)
    {
        if (names is null || names.Length == 0 || values is null) return;
        var dict = new Dictionary<string, string>(names.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length && i < values.Length; i++) dict[names[i]] = values[i];
        _routeValues = dict;
    }

    /// <summary>查询参数（键忽略大小写，值取首个）。惰性解析并缓存。</summary>
    public IReadOnlyDictionary<string, string> Query => _query ??= ParseQueryString(QueryString);

    /// <summary>Cookie（键忽略大小写）。惰性解析并缓存。</summary>
    public IReadOnlyDictionary<string, string> Cookies => _cookies ??= ParseCookies(Headers["Cookie"]);

    /// <summary>取 Cookie 值；不存在返回 null。</summary>
    public string? GetCookie(string name)
        => name is not null && Cookies.TryGetValue(name, out string? value) ? value : null;

    /// <summary>协议版本字符串，如 <c>HTTP/1.1</c>。</summary>
    public string ProtocolVersion => HttpVersion switch
    {
        HttpVersion.Http10 => "HTTP/1.0",
        HttpVersion.Http11 => "HTTP/1.1",
        _ => "HTTP/1.1",
    };

    /// <summary>
    /// 接受 WebSocket 升级：写出 101 握手响应并返回已连接的 <see cref="WebSocket"/>。
    /// <para>
    /// 调用前应校验 <see cref="IsWebSocketRequest"/>。握手完成后本连接不再回到 keep-alive 循环。
    /// </para>
    /// <para>
    /// <b>重要（生命周期）</b>：WebSocket 的收包循环必须写在 <b>本请求的处理器内部</b>——
    /// 处理器返回即视为请求结束，连接会被关闭。也就是说不要写
    /// <c>var ws = await req.AcceptWebSocketAsync(); return;</c>（连接会被立即拆掉），
    /// 而要像 <c>WebSocketHub.AcceptAsync</c> 那样在处理器内 await 收包循环直到关闭。
    /// </para>
    /// </summary>
    public Task<WebSocket> AcceptWebSocketAsync(string? subProtocol = null, CancellationToken ct = default)
        => _connection.UpgradeToWebSocketAsync(subProtocol, ct);

    private static Dictionary<string, string> ParseQueryString(string queryString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (queryString.Length == 0) return result;

        ReadOnlySpan<char> query = queryString.AsSpan();
        if (query[0] == '?') query = query[1..];

        int index = 0;
        while (index < query.Length)
        {
            int amp = query[index..].IndexOf('&');
            ReadOnlySpan<char> pair = amp < 0 ? query[index..] : query.Slice(index, amp);
            index = amp < 0 ? query.Length : index + amp + 1;

            if (pair.IsEmpty) continue;

            int eq = pair.IndexOf('=');
            string key = eq < 0 ? UrlDecode(pair) : UrlDecode(pair[..eq]);
            string value = eq < 0 ? string.Empty : UrlDecode(pair[(eq + 1)..]);
            if (key.Length == 0) continue;
            result.TryAdd(key, value);
        }

        return result;
    }

    private static string UrlDecode(ReadOnlySpan<char> text)
    {
        // '+' 在查询串与表单编码里表示空格。
        return Uri.UnescapeDataString(text.ToString().Replace('+', ' '));
    }

    private static Dictionary<string, string> ParseCookies(string? cookieHeader)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(cookieHeader)) return result;

        foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string key = part[..eq].Trim();
            string value = part[(eq + 1)..].Trim();
            if (key.Length == 0) continue;
            result[key] = value;
        }

        return result;
    }

    /// <summary>
    /// 继续读取请求体中尚未消费的字节，用于 handler 未读完请求体时清理连接（防走私）。
    /// 返回 false 表示残留过多、连接应被关闭。
    /// </summary>
    internal ValueTask<bool> DrainBodyAsync() => _connection.DrainBodyAsync();

    /// <summary>
    /// 复位以便同一条 keep-alive 连接复用本对象（与 Kestrel 复用 HttpProtocol 同思路）。
    /// 因此 <see cref="NanoRequest"/> 只在本次请求处理期间有效，不可缓存到下次请求。
    /// </summary>
    internal void Reset()
    {
        Method = "GET";
        Target = "/";
        Path = "/";
        QueryString = string.Empty;
        Scheme = "http";
        Host = string.Empty;
        HttpVersion = HttpVersion.Http11;
        ContentLength64 = -1;
        HasEntityBody = false;
        InputStream = Stream.Null;
        RemoteEndPoint = null;
        LocalEndPoint = null;
        RequestAborted = default;
        _query = null;
        _cookies = null;
        _routeValues = null;
    }
}
