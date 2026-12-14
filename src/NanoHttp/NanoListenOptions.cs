using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NanoHttp;

/// <summary>单个监听端点的选项。用于启用 TLS。</summary>
public sealed class NanoListenOptions
{
    internal bool IsHttps { get; private set; }
    internal X509Certificate2? Certificate { get; private set; }
    internal SslProtocols SslProtocols { get; private set; } = SslProtocols.None;
    internal bool ClientCertificateRequired { get; private set; }

    /// <summary>启用 TLS（HTTPS）。ALPN 固定只宣告 http/1.1。</summary>
    public NanoListenOptions UseHttps(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        IsHttps = true;
        Certificate = certificate;
        return this;
    }

    /// <summary>启用 TLS 并微调协议选项。</summary>
    public NanoListenOptions UseHttps(X509Certificate2 certificate, Action<NanoTlsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(configure);

        IsHttps = true;
        Certificate = certificate;

        var tls = new NanoTlsOptions();
        configure(tls);
        SslProtocols = tls.SslProtocols;
        ClientCertificateRequired = tls.ClientCertificateRequired;
        return this;
    }
}

/// <summary>TLS 细项。</summary>
public sealed class NanoTlsOptions
{
    /// <summary>允许的 TLS 协议；默认 <see cref="SslProtocols.None"/>，由操作系统选择最优组合。</summary>
    public SslProtocols SslProtocols { get; set; } = SslProtocols.None;

    /// <summary>是否要求客户端证书（双向 TLS）。</summary>
    public bool ClientCertificateRequired { get; set; }
}
