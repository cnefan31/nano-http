using System.Buffers;
using System.Text;
using NanoHttp.Parsing;
using Xunit;

namespace NanoHttp.Tests;

/// <summary>解析器语料（移植自 Kestrel HttpParserTests 的核心用例）。</summary>
public class ParserTests
{
    private sealed class Handler : IHttpHeadersHandler, IHttpRequestLineHandler
    {
        public HttpMethod Method;
        public HttpVersion Version;
        public string Target = "";
        public string Path = "";
        public readonly List<(string Name, string Value)> Headers = new();
        public bool HeadersComplete;

        public void OnStartLine(HttpVersionAndMethod versionAndMethod, TargetOffsetPathLength targetPath, Span<byte> startLine)
        {
            Method = versionAndMethod.Method;
            Version = versionAndMethod.Version;
            Target = Encoding.ASCII.GetString(startLine[targetPath.Offset..]);
            Path = Encoding.ASCII.GetString(startLine.Slice(targetPath.Offset, targetPath.Length));
        }

        public void OnHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
            => Headers.Add((Encoding.ASCII.GetString(name), Encoding.Latin1.GetString(value)));

        public void OnHeadersComplete(bool endStream) => HeadersComplete = true;
    }

    private static (bool Ok, Handler Handler, long Consumed, NanoBadRequestException? Error) Parse(string request)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(request);
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
        var handler = new Handler();
        var parser = new HttpParser<Handler>();
        try
        {
            if (!parser.ParseRequestLine(handler, ref reader)) return (false, handler, reader.Consumed, null);
            bool done = parser.ParseHeaders(handler, ref reader);
            return (done, handler, reader.Consumed, null);
        }
        catch (NanoBadRequestException ex)
        {
            return (false, handler, reader.Consumed, ex);
        }
    }

    [Fact]
    public void ParsesSimpleGet()
    {
        var (ok, h, _, err) = Parse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n");
        Assert.True(ok);
        Assert.Null(err);
        Assert.Equal(HttpMethod.Get, h.Method);
        Assert.Equal(HttpVersion.Http11, h.Version);
        Assert.Equal("/", h.Path);
        Assert.Single(h.Headers);
        Assert.Equal(("Host", "example.com"), h.Headers[0]);
    }

    [Fact]
    public void ParsesAllKnownMethods()
    {
        foreach (string method in new[] { "GET", "POST", "PUT", "DELETE", "HEAD", "PATCH", "OPTIONS", "TRACE" })
        {
            var (ok, h, _, _) = Parse($"{method} /x HTTP/1.1\r\nHost: a\r\n\r\n");
            Assert.True(ok, method);
            Assert.Equal(method, h.Method.ToString().ToUpperInvariant());
        }
    }

    [Fact]
    public void ParsesCustomMethod()
    {
        var (ok, h, _, _) = Parse("WIBBLE /x HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.True(ok);
        Assert.Equal(HttpMethod.Custom, h.Method);
    }

    [Fact]
    public void ParsesHttp10AndQuery()
    {
        var (ok, h, _, _) = Parse("GET /a/b?x=1&y=2 HTTP/1.0\r\nHost: a\r\n\r\n");
        Assert.True(ok);
        Assert.Equal(HttpVersion.Http10, h.Version);
        Assert.Equal("/a/b", h.Path);
        Assert.Equal("/a/b?x=1&y=2", h.Target);
    }

    [Fact]
    public void TrimsHeaderValueWhitespace()
    {
        var (ok, h, _, _) = Parse("GET / HTTP/1.1\r\nHost: a\r\nX-A:   spaced value   \r\n\r\n");
        Assert.True(ok);
        Assert.Equal("spaced value", h.Headers[1].Value);
    }

    [Fact]
    public void EmptyRequestLineIsRejected()
    {
        var (ok, _, _, err) = Parse("\r\n");
        Assert.False(ok);
        Assert.IsType<NanoBadRequestException>(err);
        Assert.Equal(400, err!.StatusCode);
    }

    [Fact]
    public void InvalidHeaderWithoutColonIsRejected()
    {
        var (ok, _, _, err) = Parse("GET / HTTP/1.1\r\nHost: a\r\nBadHeader\r\n\r\n");
        Assert.False(ok);
        Assert.Equal(400, err!.StatusCode);
    }

    [Fact]
    public void InvalidCharactersInMethodIsRejected()
    {
        var (ok, _, _, err) = Parse("GE(T / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.False(ok);
        Assert.Equal(400, err!.StatusCode);
    }

    [Fact]
    public void UnknownHttpVersionIsRejectedWith505()
    {
        var (ok, _, _, err) = Parse("GET / HTTP/2.0\r\nHost: a\r\n\r\n");
        Assert.False(ok);
        Assert.Equal(505, err!.StatusCode);
    }

    [Fact]
    public void TlsHandshakeOverHttpIsRejected()
    {
        var (ok, _, _, err) = Parse("\x16\x03\x01\x00\x00\r\n");
        Assert.False(ok);
        Assert.Equal(400, err!.StatusCode);
    }

    [Fact]
    public void IncompleteRequestNeedsMoreData()
    {
        var (ok, _, _, err) = Parse("GET / HTTP/1.1\r\nHost: a\r\n");
        Assert.False(ok);
        Assert.Null(err);
    }

    [Fact]
    public void ParsesHeaderValueWithPercent()
    {
        var (ok, h, _, _) = Parse("GET /%E4%B8%AD HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.True(ok);
        Assert.Equal(HttpMethod.Get, h.Method);
    }

    [Fact]
    public void ObsFoldIsRejected()
    {
        var (ok, _, _, err) = Parse("GET / HTTP/1.1\r\nHost: a\r\nX-T: 1\r\n 2\r\n\r\n");
        Assert.False(ok);
        Assert.Equal(400, err!.StatusCode);
    }
}
