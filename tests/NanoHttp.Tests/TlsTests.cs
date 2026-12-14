using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NanoHttp.Http;
using Xunit;

namespace NanoHttp.Tests;

public class TlsTests
{
    private static X509Certificate2 CreateCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public async Task HttpsRequestWorks()
    {
        X509Certificate2 cert = CreateCertificate();
        var server = new NanoHttpServer();
        server.Handler = (req, res) => res.WriteAsync("secure:" + req.Scheme);
        server.Listen(IPAddress.Loopback, 0, o => o.UseHttps(cert));
        await server.StartAsync();
        try
        {
            int port = server.BoundEndpoints[0].Port;
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler);
            string body = await client.GetStringAsync($"https://127.0.0.1:{port}/");
            Assert.Equal("secure:https", body);
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(2));
            await server.DisposeAsync();
            cert.Dispose();
        }
    }
}
