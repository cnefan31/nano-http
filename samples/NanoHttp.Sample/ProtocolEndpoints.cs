using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Http;

namespace NanoHttp.Sample;

/// <summary>
/// 协议级自测端点：用**裸 socket** 向自己发畸形请求，断言拒绝路径。
/// <para>
/// 浏览器 fetch 无法构造非法请求行、重复 Host、非法 Content-Length，
/// 因此这些断言只能在服务端做——以本机回环再打一次自己的监听端口。
/// 端口取自当前请求的 LocalEndPoint，换端口不用改配置。
/// </para>
/// </summary>
public static class ProtocolEndpoints
{
    public static void Map(NanoWebServer server)
    {
        server.MapGet("/api/protocol/selftest", async (req, res) =>
        {
            int port = req.LocalEndPoint?.Port ?? 8091;

            ProtocolCase[] cases = BuildCases(port);
            var results = new List<ProtocolResult>(cases.Length);

            foreach (ProtocolCase c in cases)
            {
                (int status, string raw) = await SendRawAsync(port, c.Request).ConfigureAwait(false);
                bool ok = c.Check(status, raw);
                results.Add(new ProtocolResult(c.Name, c.Expect, status, ok, c.Detail));
            }

            ProtocolResult[] items = results.ToArray();
            int pass = items.Count(r => r.Ok);
            var summary = new ProtocolSummary(pass, items.Length - pass, items);

            await res.WriteJsonAsync(JsonSerializer.Serialize(summary, SampleJson.Default.ProtocolSummary))
                .ConfigureAwait(false);
        });
    }

    private sealed record ProtocolCase(string Name, string Request, int Expect, string Detail, Func<int, string, bool>? Custom = null)
    {
        public bool Check(int status, string raw) => Custom?.Invoke(status, raw) ?? status == Expect;
    }

    private static ProtocolCase[] BuildCases(int port)
    {
        string host = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        string longLine = "GET /" + new string('a', 9000) + " HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n";
        string hugeHeaders = "GET /api/health HTTP/1.1\r\nHost: a\r\nX-Fill: " + new string('a', 40000) + "\r\n\r\n";

        return
        [
            new("缺少 Host -> 400", "GET /api/health HTTP/1.1\r\n\r\n", 400, "HTTP/1.1 必须携带唯一 Host"),
            new("重复 Host -> 400", "GET /api/health HTTP/1.1\r\nHost: a\r\nHost: b\r\nConnection: close\r\n\r\n", 400, "RFC 9112 §3.2"),
            new("非法 Host -> 400", "GET /api/health HTTP/1.1\r\nHost: a b\r\nConnection: close\r\n\r\n", 400, "含空格"),
            new("HTTP/2.0 -> 505", "GET /api/health HTTP/2.0\r\nHost: a\r\nConnection: close\r\n\r\n", 505, "不支持的版本"),
            new("非法 Content-Length -> 400", "POST /api/echo HTTP/1.1\r\nHost: a\r\nContent-Length: abc\r\nConnection: close\r\n\r\n", 400, "非数字"),
            new("重复 Content-Length -> 400", "POST /api/echo HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello", 400, "走私判定"),
            new("Transfer-Encoding 非 chunked -> 400", "POST /api/echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: gzip\r\nConnection: close\r\n\r\n", 400, "末编码必须是 chunked"),
            new("obs-fold 折叠头 -> 400", "GET /api/health HTTP/1.1\r\nHost: a\r\nX-T: 1\r\n 2\r\nConnection: close\r\n\r\n", 400, "已废弃的续行语法"),
            new("TLS 握手打明文 -> 400", "\u0016\u0003\u0001\u0002\u0000\u0001\u0000\u0001\u00fc\u0003\u0003", 400, "https 打到 http 端口"),
            new("超长请求行 -> 414", longLine, 414, "限额 8KB"),
            new("超大头总量 -> 431", hugeHeaders, 431, "限额 32KB"),
            new("LF 行结束符 -> 200", "GET /api/health HTTP/1.1\nHost: a\nConnection: close\n\n", 200, "Kestrel 默认允许（AppContext 开关）"),
            new("HTTP/1.0 无 Host -> 200", "GET /api/health HTTP/1.0\r\n\r\n", 200, "1.0 允许无 Host"),
            new("自定义方法 -> 405", "WIBBLE /api/health HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n", 405, "路由层回 405 并带 Allow"),
        ];
    }

    /// <summary>发一段原始请求并读回完整响应（连接关闭或超时为止）。</summary>
    private static async Task<(int Status, string Raw)> SendRawAsync(int port, string request)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await socket.ConnectAsync("127.0.0.1", port, cts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            byte[] bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);

            var sb = new StringBuilder();
            byte[] buffer = new byte[4096];
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (read == 0) break;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            string raw = sb.ToString();
            int status = ParseStatus(raw);
            return (status, raw);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            return (0, string.Empty);
        }
    }

    private static int ParseStatus(string raw)
    {
        int end = raw.IndexOf("\r\n", StringComparison.Ordinal);
        string line = end < 0 ? raw : raw[..end];
        int sp = line.IndexOf(' ');
        if (sp < 0) return 0;
        string rest = line[(sp + 1)..];
        int sp2 = rest.IndexOf(' ');
        if (sp2 >= 0) rest = rest[..sp2];
        return int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int code) ? code : 0;
    }
}
