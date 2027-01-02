using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Middleware;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>响应压缩中间件（issue #1 第 4 项）测试。</summary>
public class CompressionTests
{
    private static readonly string BigJson = "{\"data\":\"" + "abcdefghij" + "ABCDEFGHIJ0123456789" +
                                             "你好世界NanoHttp响应压缩测试" + "\",\"n\":" + new string('1', 2000) + "}";

    private static async Task<(NanoWebServer Web, int Port)> StartAsync(Action<NanoWebServer>? configure = null)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.UseCompression();
        configure?.Invoke(web);
        web.MapGet("/big", (req, res) =>
        {
            res.Headers["ETag"] = "\"v1\"";
            return res.WriteAsync(BigJson, ContentTypes.Json);
        });
        web.MapGet("/small", (_, res) => res.WriteAsync("ok", ContentTypes.Plain));
        web.MapGet("/binary", (_, res) => res.WriteAsync(new string('x', 5000), "application/octet-stream"));
        web.MapGet("/range", (req, res) =>
        {
            byte[] payload = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJ");
            res.StatusCode = 206;
            res.Headers["Content-Range"] = $"bytes 0-9/{payload.Length}";
            res.ContentLength = 10;
            return res.Body.WriteAsync(payload.AsMemory(0, 10)).AsTask();
        });
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    private sealed record RawResponse(string Head, byte[] Body)
    {
        public string Status => Head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static async Task<RawResponse> GetAsync(int port, string target, string? acceptEncoding = null,
        string? range = null, string? ifNoneMatch = null)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var stream = new NetworkStream(socket, ownsSocket: false);

        var sb = new StringBuilder();
        sb.Append($"GET {target} HTTP/1.1\r\nHost: a\r\nConnection: close\r\n");
        if (acceptEncoding is not null) sb.Append($"Accept-Encoding: {acceptEncoding}\r\n");
        if (range is not null) sb.Append($"Range: {range}\r\n");
        if (ifNoneMatch is not null) sb.Append($"If-None-Match: {ifNoneMatch}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));

        using var cts = new CancellationTokenSource(5000);
        var all = new List<byte>();
        byte[] buf = new byte[8192];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf.AsMemory(), cts.Token);
                if (n == 0) break;
                for (int i = 0; i < n; i++) all.Add(buf[i]);
            }
        }
        catch (OperationCanceledException) { }

        byte[] bytes = all.ToArray();
        int sep = IndexOfHeaderEnd(bytes);
        string head = Encoding.ASCII.GetString(bytes, 0, sep);
        byte[] body = bytes[(sep + 4)..];
        if (head.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = DecodeChunked(body);
        }
        return new RawResponse(head, body);
    }

    private static byte[] DecodeChunked(byte[] data)
    {
        using var ms = new MemoryStream();
        int pos = 0;
        while (pos < data.Length)
        {
            int lineEnd = Array.IndexOf(data, (byte)'\n', pos);
            if (lineEnd < 0) break;
            string sizeLine = Encoding.ASCII.GetString(data, pos, lineEnd - pos).Trim();
            int semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi];
            if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out int size)) break;
            pos = lineEnd + 1;
            if (size == 0) break;
            ms.Write(data, pos, Math.Min(size, data.Length - pos));
            pos += size + 2; // 跳过数据后的 CRLF
        }
        return ms.ToArray();
    }

    private static int IndexOfHeaderEnd(byte[] bytes)
    {
        for (int i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                return i;
        }
        return bytes.Length;
    }

    private static string Decompress(byte[] body, string encoding)
    {
        using var ms = new MemoryStream(body);
        using Stream dec = encoding == "br" ? new BrotliStream(ms, CompressionMode.Decompress)
                                            : new GZipStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        dec.CopyTo(outMs);
        return Encoding.UTF8.GetString(outMs.ToArray());
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("br", "br")]
    [InlineData("br, gzip;q=0.8", "br")]
    [InlineData("gzip;q=0, br;q=0", null)]
    [InlineData("*", "br")]
    [InlineData("deflate", null)]
    public void NegotiateReturnsPreferredEncoding(string accept, string? expected)
    {
        Assert.Equal(expected, ResponseCompressionMiddleware.Negotiate(accept, new CompressionOptions()));
    }

    [Theory]
    [InlineData("gzip", "gzip")]
    [InlineData("br", "br")]
    public async Task LargeJsonIsCompressedAndDecompressible(string encoding, string normalized)
    {
        var (web, port) = await StartAsync();
        try
        {
            RawResponse r = await GetAsync(port, "/big", encoding);
            Assert.Contains("200 OK", r.Status);
            Assert.Contains($"Content-Encoding: {normalized}", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Vary: Accept-Encoding", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length:", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ETag: \"v1-" + normalized + "\"", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(BigJson, Decompress(r.Body, normalized));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task SmallResponseIsNotCompressed()
    {
        var (web, port) = await StartAsync();
        try
        {
            RawResponse r = await GetAsync(port, "/small", "gzip, br");
            Assert.Contains("200 OK", r.Status);
            Assert.DoesNotContain("Content-Encoding:", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("ok", Encoding.UTF8.GetString(r.Body));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task RangeRequestBypassesCompression()
    {
        var (web, port) = await StartAsync();
        try
        {
            RawResponse r = await GetAsync(port, "/range", "gzip, br", range: "bytes=0-9");
            Assert.Contains("206", r.Status);
            Assert.Contains("Content-Range: bytes 0-9/20", r.Head);
            Assert.DoesNotContain("Content-Encoding:", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("0123456789", Encoding.UTF8.GetString(r.Body));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task NonCompressibleContentTypeBypassesCompression()
    {
        var (web, port) = await StartAsync();
        try
        {
            RawResponse r = await GetAsync(port, "/binary", "gzip, br");
            Assert.Contains("200 OK", r.Status);
            Assert.DoesNotContain("Content-Encoding:", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new string('x', 5000), Encoding.UTF8.GetString(r.Body));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task NoAcceptEncodingLeavesBodyUntouched()
    {
        var (web, port) = await StartAsync();
        try
        {
            RawResponse r = await GetAsync(port, "/big");
            Assert.Contains("200 OK", r.Status);
            Assert.DoesNotContain("Content-Encoding:", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(BigJson, Encoding.UTF8.GetString(r.Body));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }
}
