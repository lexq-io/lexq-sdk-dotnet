using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LexQ.Tests;

/// <summary>A certificate for 127.0.0.1, and the authority that issued it.</summary>
internal static class Certificates
{
    private static readonly (X509Certificate2 Server, X509Certificate2 Authority) s_issued = Issue();

    /// <summary>The certificate and its key.</summary>
    internal static X509Certificate2 Server => s_issued.Server;

    /// <summary>Has a handler trust that authority and no other.</summary>
    internal static void Trust(SocketsHttpHandler handler)
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(s_issued.Authority);
        handler.SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy };
    }

    private static (X509Certificate2, X509Certificate2) Issue()
    {
        DateTimeOffset from = DateTimeOffset.UtcNow.AddDays(-1), until = from.AddDays(3);
        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var authorityRequest = new CertificateRequest("CN=Test authority", authorityKey, HashAlgorithmName.SHA384);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        X509Certificate2 authority = authorityRequest.CreateSelfSigned(from, until);

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var serverRequest = new CertificateRequest("CN=Test server", serverKey, HashAlgorithmName.SHA384);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        using X509Certificate2 issued = serverRequest.Create(authority, from, until, [1]);
        using X509Certificate2 withKey = issued.CopyWithPrivateKey(serverKey);
        return (X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null), authority);
    }
}
