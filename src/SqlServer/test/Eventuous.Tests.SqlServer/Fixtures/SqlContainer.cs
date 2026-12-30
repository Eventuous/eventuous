using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Testcontainers.MsSql;

namespace Eventuous.Tests.SqlServer.Fixtures;

public static class SqlContainer {
    const string CertificatePath = "/etc/mssql-tls/cert.pem";
    const string KeyPath         = "/etc/mssql-tls/key.pem";

    const string Config = $"""
                           [network]
                           tlscert = {CertificatePath}
                           tlskey = {KeyPath}

                           """;

    static readonly (byte[] Certificate, byte[] Key) Tls = CreateCertificate();

    // Without a certificate, SQL Server generates one when it starts. That fails now and then with error 17190
    // "Initializing the FallBack certificate failed", and the container exits.
    public static MsSqlContainer Create()
        => new MsSqlBuilder()
            .WithImage("mcr.microsoft.com/mssql/server:2022-latest")
            .WithResourceMapping(Tls.Certificate, CertificatePath)
            .WithResourceMapping(Tls.Key, KeyPath)
            .WithResourceMapping(Encoding.UTF8.GetBytes(Config), "/var/opt/mssql/mssql.conf")
            .Build();

    static (byte[] Certificate, byte[] Key) CreateCertificate() {
        using var key         = RSA.Create(2048);
        var       request     = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        return (Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()), Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
    }
}
