using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dsh.Tests;

/** A throwaway self-signed root and its localhost server certificate, so real TLS fixtures never touch a user certificate store. */
internal static class TestNetCertificates
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const int SerialNumberLength = 16;
    private static readonly TimeSpan CertificateClockSkew = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CertificateLifetime = TimeSpan.FromHours(1);

    public static (string RootPem, X509Certificate2 Server) CreateLocalhostServer(string rootCommonName)
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest($"CN={rootCommonName}", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = rootRequest.CreateSelfSigned(now - CertificateClockSkew, now + CertificateLifetime);
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ServerAuthenticationOid) }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        using var certificate = serverRequest.Create(root, now - CertificateClockSkew, now + CertificateLifetime,
            RandomNumberGenerator.GetBytes(SerialNumberLength));
        return (root.ExportCertificatePem(), certificate.CopyWithPrivateKey(serverKey));
    }
}
