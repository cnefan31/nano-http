using System.Net;
using System.Net.Sockets;
using System.Text;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Http;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>multipart/form-data 流式解析（issue #1 第 2 项）测试。</summary>
public class MultipartTests
{
    private static async Task<(NanoWebServer Web, int Port)> StartAsync(
        NanoRequestHandler handler, NanoMultipartOptions? options = null)
    {
        var web = new NanoWebServer();
        web.AccessLog.Enabled = false;
        web.MapPost("/upload", async (req, res) =>
        {
            try
            {
                await using var form = req.ParseMultipart(options);
                var sb = new StringBuilder();
                await foreach (NanoMultipartPart part in form.ReadPartsAsync(req.RequestAborted))
                {
                    if (part.IsFile)
                    {
                        using var ms = new MemoryStream();
                        await part.CopyToAsync(ms, req.RequestAborted);
                        sb.Append($"FILE:{part.Name}:{part.FileName}:{part.ContentType}:{ms.Length}:");
                        sb.Append(Convert.ToHexString(ms.ToArray()));
                        sb.Append('|');
                    }
                    else
                    {
                        sb.Append($"FIELD:{part.Name}:{await part.ReadAsStringAsync(req.RequestAborted)}|");
                    }
                }
                await res.WriteAsync(sb.ToString(), ContentTypes.Plain);
            }
            catch (InvalidDataException ex)
            {
                res.StatusCode = 413;
                await res.WriteAsync(ex.Message, ContentTypes.Plain, 413);
            }
        });
        web.Listen("127.0.0.1", 0);
        await web.StartAsync();
        return (web, web.Http.BoundEndpoints[0].Port);
    }

    private static async Task<string> PostAsync(int port, string contentType, byte[] body, int timeoutMs = 5000)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var stream = new NetworkStream(socket, ownsSocket: false);

        string head = $"POST /upload HTTP/1.1\r\nHost: a\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        var sb = new StringBuilder();
        byte[] buffer = new byte[8192];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
        }
        catch (OperationCanceledException) { }
        return sb.ToString();
    }

    private static byte[] BuildBody(string boundary, params (string Headers, byte[] Content)[] parts)
    {
        using var ms = new MemoryStream();
        void W(string s) { byte[] b = Encoding.UTF8.GetBytes(s); ms.Write(b); }
        foreach (var (headers, content) in parts)
        {
            W("--" + boundary + "\r\n");
            W(headers + "\r\n\r\n");
            ms.Write(content);
            W("\r\n");
        }
        W("--" + boundary + "--\r\n");
        return ms.ToArray();
    }

    [Fact]
    public async Task FieldsAndFileAreParsed()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            byte[] file = [1, 2, 3, 0, 255, 13, 10, 45, 45];
            byte[] body = BuildBody("Bnd123",
                ("Content-Disposition: form-data; name=\"title\"", Encoding.UTF8.GetBytes("你好")),
                ("Content-Disposition: form-data; name=\"file\"; filename=\"a.bin\"\r\nContent-Type: application/octet-stream", file));

            string resp = await PostAsync(port, "multipart/form-data; boundary=Bnd123", body);
            Assert.Contains("200 OK", resp);
            Assert.Contains("FIELD:title:你好|", resp);
            Assert.Contains($"FILE:file:a.bin:application/octet-stream:9:{Convert.ToHexString(file)}|", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task ContentResemblingBoundaryIsNotTruncated()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            // 文件内容里故意包含 "\r\n--Bnd123X"（不是完整分隔符，因为后面不是 CRLF 或 "--"）
            byte[] file = Encoding.ASCII.GetBytes("A\r\n--Bnd123-not-a-boundary\r\nB");
            byte[] body = BuildBody("Bnd123",
                ("Content-Disposition: form-data; name=\"f\"; filename=\"x.txt\"", file));

            string resp = await PostAsync(port, "multipart/form-data; boundary=\"Bnd123\"", body);
            Assert.Contains("200 OK", resp);
            Assert.Contains($"FILE:f:x.txt::{file.Length}:{Convert.ToHexString(file)}|", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task LargeFileSpanningMultipleReads()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            byte[] file = new byte[100_000];
            new Random(42).NextBytes(file);
            byte[] body = BuildBody("BigBnd",
                ("Content-Disposition: form-data; name=\"blob\"; filename=\"big.bin\"", file));

            string resp = await PostAsync(port, "multipart/form-data; boundary=BigBnd", body, timeoutMs: 15000);
            Assert.Contains("200 OK", resp);
            Assert.Contains($"FILE:blob:big.bin::{file.Length}:{Convert.ToHexString(file)}|", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task PartSizeLimitEnforced()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask,
            new NanoMultipartOptions { MaxPartSize = 100 });
        try
        {
            byte[] body = BuildBody("Bnd123",
                ("Content-Disposition: form-data; name=\"f\"; filename=\"x\"", new byte[200]));

            string resp = await PostAsync(port, "multipart/form-data; boundary=Bnd123", body);
            Assert.Contains("413", resp);
            Assert.Contains("part 超过上限", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task PartCountLimitEnforced()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask,
            new NanoMultipartOptions { MaxParts = 2 });
        try
        {
            byte[] body = BuildBody("Bnd123",
                ("Content-Disposition: form-data; name=\"a\"", "1"u8.ToArray()),
                ("Content-Disposition: form-data; name=\"b\"", "2"u8.ToArray()),
                ("Content-Disposition: form-data; name=\"c\"", "3"u8.ToArray()));

            string resp = await PostAsync(port, "multipart/form-data; boundary=Bnd123", body);
            Assert.Contains("413", resp);
            Assert.Contains("part 数超过上限", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task InvalidBoundaryAndContentTypeRejected()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            byte[] body = BuildBody("Bnd123", ("Content-Disposition: form-data; name=\"a\"", "1"u8.ToArray()));

            Assert.Contains("413", await PostAsync(port, "application/json", body));
            Assert.Contains("413", await PostAsync(port, "multipart/form-data", body));
            Assert.Contains("413", await PostAsync(port, "multipart/form-data; boundary=\"bad\\r\\nboundary\"", body));
            Assert.Contains("413", await PostAsync(port, "multipart/form-data; boundary=" + new string('x', 80), body));
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task UnterminatedBodyRejected()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            byte[] body = Encoding.ASCII.GetBytes(
                "--Bnd123\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nhello");
            string resp = await PostAsync(port, "multipart/form-data; boundary=Bnd123", body);
            Assert.Contains("413", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public async Task EmptyMultipartYieldsNoParts()
    {
        var (web, port) = await StartAsync((_, _) => Task.CompletedTask);
        try
        {
            byte[] body = Encoding.ASCII.GetBytes("--Bnd123--\r\n");
            string resp = await PostAsync(port, "multipart/form-data; boundary=Bnd123", body);
            Assert.Contains("200 OK", resp);
            Assert.DoesNotContain("FIELD:", resp);
            Assert.DoesNotContain("FILE:", resp);
        }
        finally { await web.StopAsync(); await web.DisposeAsync(); }
    }

    [Fact]
    public void ExtractBoundaryHandlesQuotesAndCase()
    {
        Assert.Equal("abc123", MultipartRequestExtensions.ExtractBoundary("multipart/form-data; BOUNDARY=\"abc123\""));
        Assert.Equal("abc123", MultipartRequestExtensions.ExtractBoundary("multipart/form-data; boundary=abc123; charset=utf-8"));
        Assert.Null(MultipartRequestExtensions.ExtractBoundary("multipart/form-data"));
    }
}
