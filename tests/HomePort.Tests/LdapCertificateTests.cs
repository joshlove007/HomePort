using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class LdapCertificateTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Subject names and the hashes `openssl x509 -subject_hash` printed for them (OpenSSL 3): UTF8String and
    // PrintableString values; leading, trailing and repeated whitespace (a tab too), upper case, non-ASCII letters and
    // an IA5String email; DC components and a multi-valued RDN; a name .NET encodes (PrintableString throughout).
    [Theory]
    [InlineData("MDsxCzAJBgNVBAYTAlVTMRUwEwYDVQQKDAxFeGFtcGxlIENvcnAxFTATBgNVBAMMDENvcnAgUm9vdCBDQQ==", "cbcd6e89")]
    [InlineData("MFoxHTAbBgNVBAMMFCAgTWl4ZWQgICBDQVNFCU5hbWUgMRcwFQYDVQQKDA7DnG7Dr2NvZGUgw5ZSRzEgMB4GCSqGSIb3DQEJARYRQWRtaW5ARXhhbXBsZS5DT00=", "1118582e")]
    [InlineData("MEoxFDASBgoJkiaJk/IsZAEZFgRDb3JwMRQwEgYKCZImiZPyLGQBGRYEVGVzdDEcMAwGA1UEAwwFTXVsdGkwDAYDVQQLDAVWYWx1ZQ==", "11da7254")]
    [InlineData("MF4xCzAJBgNVBAYTAkRFMREwDwYDVQQKEwhIb21lUG9ydDEcMBoGA1UECxMTRGlyZWN0b3J5ICBTZXJ2aWNlczEeMBwGA1UEAxMVSG9tZVBvcnQgTERBUCBUZXN0IENB", "5c4a7dba")]
    public void The_subject_hash_matches_openssl(string subject, string expected) =>
        Assert.Equal(expected, LdapCertificateAuthority.SubjectHash(new X500DistinguishedName(Convert.FromBase64String(subject))));

    [Fact]
    public void A_directory_certificate_is_trusted_only_from_the_uploaded_ca_and_for_its_own_host_name()
    {
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        using var otherCa = TestCertificates.CreateCa("CN=Somebody Else");
        using var server = TestCertificates.CreateServer(ca, "dc1.corp.test", "*.dc.corp.test");
        using var expired = TestCertificates.CreateServer(ca, "dc1.corp.test", notAfter: DateTimeOffset.UtcNow.AddDays(-1));
        using var clientOnly = TestCertificates.CreateServer(ca, "dc1.corp.test", usage: "1.3.6.1.5.5.7.3.2");
        using var otherIssuer = TestCertificates.CreateServer(otherCa, "dc1.corp.test");
        var roots = new X509Certificate2Collection(ca);

        Assert.True(LdapCertificateAuthority.IsTrusted(server, roots, "dc1.corp.test"));
        Assert.True(LdapCertificateAuthority.IsTrusted(server, roots, "DC1.Corp.Test."));
        Assert.True(LdapCertificateAuthority.IsTrusted(server, roots, "dc2.dc.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(server, roots, "dc2.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(server, roots, "10.0.0.5"));
        Assert.False(LdapCertificateAuthority.IsTrusted(server, [], "dc1.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(server, new X509Certificate2Collection(otherCa), "dc1.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(otherIssuer, roots, "dc1.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(expired, roots, "dc1.corp.test"));
        Assert.False(LdapCertificateAuthority.IsTrusted(clientOnly, roots, "dc1.corp.test"));
    }

    [Fact]
    public async Task Only_certificates_are_stored_and_the_trust_folder_holds_exactly_them()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        using var intermediate = TestCertificates.CreateCa("CN=Corp Issuing CA", ca);
        using var other = TestCertificates.CreateCa("CN=Other Root");
        var key = Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + "\n" + new string(ECDsa.Create().ExportPkcs8PrivateKeyPem()));

        Assert.Null(authority.TrustDirectory());
        Assert.NotNull(await authority.SaveAsync(key, Cancel));
        Assert.NotNull(await authority.SaveAsync("not a certificate"u8.ToArray(), Cancel));
        Assert.NotNull(await authority.SaveAsync(new byte[70 * 1024], Cancel));
        Assert.False(File.Exists(authority.FilePath));

        Assert.Null(await authority.SaveAsync(Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + "\n" + intermediate.ExportCertificatePem()), Cancel));
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await File.ReadAllTextAsync(authority.FilePath, Cancel), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(data.Path, "certs", "ldap-ca.pem"), authority.FilePath);
        var first = authority.TrustDirectory();
        Assert.NotNull(first);
        Assert.Equal(
            new[] { LdapCertificateAuthority.SubjectHash(ca.SubjectName) + ".0", LdapCertificateAuthority.SubjectHash(intermediate.SubjectName) + ".0" }.Order(StringComparer.Ordinal),
            Directory.GetFiles(first).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A new upload replaces it: a new folder, the old one gone, and nothing else in the trust root.
        Assert.Null(await authority.SaveAsync(other.RawData, Cancel));
        var second = authority.TrustDirectory();
        Assert.NotEqual(first, second);
        Assert.False(Directory.Exists(first));
        Assert.Equal([second], Directory.GetDirectories(Path.GetDirectoryName(second)!));
        Assert.Equal(other.RawData, X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(second!)), Cancel)).RawData);

        authority.Remove();
        Assert.False(authority.IsUploaded);
        Assert.Null(authority.TrustDirectory());
    }

    [Fact]
    public async Task A_ca_file_that_no_longer_parses_refuses_tls_instead_of_trusting_something_else()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        Directory.CreateDirectory(Path.Combine(data.Path, "certs"));
        await File.WriteAllTextAsync(authority.FilePath, "edited by hand", Cancel);
        var settings = new LdapSettings { Enabled = true, Hosts = ["ldaps://127.0.0.1:1"] };

        var result = await new LdapGateway(authority).BindAsync(settings, "someone", "password", null, Cancel);

        Assert.True(authority.IsUnreadable);
        Assert.Equal(LdapBindStatus.Failed, result.Status);
        Assert.Contains("CA certificate can't be read", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_current_admin_can_upload_or_remove_the_ldap_ca()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("ca-admin", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("ca-coadmin", GroupLevels.CoAdmin);
        using var adminClient = await factory.SignedInClientAsync(admin);
        using var coAdminClient = await factory.SignedInClientAsync(coAdmin);
        var authority = factory.Services.GetRequiredService<LdapCertificateAuthority>();
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        var page = await adminClient.GetStringAsync(new Uri("/admin/signin", UriKind.Relative), Cancel);
        Assert.Contains("Upload CA certificate", page, StringComparison.Ordinal);
        Assert.Contains("turning this off only works on Windows", page, StringComparison.Ordinal);

        async Task<string?> UploadAsync(User user) => await WithDbAsync(factory, async db =>
            await SigninSettingsPage.SaveLdapCaAsync(db, await CallerAsync(db, user), TimeProvider.System, authority, ca.RawData, Cancel));

        Assert.Equal("Only admins can do that.", await UploadAsync(coAdmin));
        Assert.False(authority.IsUploaded);

        Assert.Null(await UploadAsync(admin));
        Assert.True(authority.IsUploaded);
        Assert.Equal(Path.Combine(factory.DataPath, "certs", "ldap-ca.pem"), authority.FilePath);

        Assert.Equal("Only admins can do that.", await WithDbAsync(factory, async db =>
            await SigninSettingsPage.RemoveLdapCaAsync(db, await CallerAsync(db, coAdmin), TimeProvider.System, authority, Cancel)));
        Assert.True(authority.IsUploaded);

        // Demoted since the page opened: refused too.
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Cancel));
        Assert.Equal("Only admins can do that.", await UploadAsync(admin));

        var audit = await WithDbAsync(factory, db => db.AuditLog.Where(a => a.Action == "ldap.ca").Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Equal(["LDAP CA certificate uploaded"], audit);
    }

    private static async Task<CurrentUser> CallerAsync(HomePortDb db, User user) =>
        new(user.Id, user.Username, user.GroupId, await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Cancel));

    private static async Task<T> WithDbAsync<T>(HomePortFactory factory, Func<HomePortDb, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}

/// <summary>Throwaway CAs and server certificates for TLS tests.</summary>
internal static class TestCertificates
{
    public static X509Certificate2 CreateCa(string subject, X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var (notBefore, notAfter) = (DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddYears(5));
        if (issuer is null)
        {
            return request.CreateSelfSigned(notBefore, notAfter);
        }

        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        using var signed = request.Create(issuer, notBefore, notAfter, RandomNumberGenerator.GetBytes(12));
        return signed.CopyWithPrivateKey(key);
    }

    /// <summary>A server certificate for <paramref name="name"/> (and <paramref name="extraName"/>; DNS names or IP addresses) issued by <paramref name="ca"/>.</summary>
    public static X509Certificate2 CreateServer(
        X509Certificate2 ca, string name, string? extraName = null, DateTimeOffset? notAfter = null, string usage = "1.3.6.1.5.5.7.3.1") =>
        CreateServerWithKey(ca, name, extraName, notAfter, usage).Certificate;

    /// <summary>Like <see cref="CreateServer"/>, with the private key as PKCS#8 PEM for a server that needs it as a file.</summary>
    public static (X509Certificate2 Certificate, string KeyPem) CreateServerWithKey(
        X509Certificate2 ca, string name, string? extraName = null, DateTimeOffset? notAfter = null, string usage = "1.3.6.1.5.5.7.3.1")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var entry in new[] { name, extraName }.OfType<string>())
        {
            if (System.Net.IPAddress.TryParse(entry, out var address))
            {
                names.AddIpAddress(address);
            }
            else
            {
                names.AddDnsName(entry);
            }
        }

        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var end = notAfter ?? DateTimeOffset.UtcNow.AddYears(1);
        using var signed = request.Create(ca, end < DateTimeOffset.UtcNow ? end.AddDays(-19) : DateTimeOffset.UtcNow.AddDays(-1), end, RandomNumberGenerator.GetBytes(12));
        return (signed.CopyWithPrivateKey(key), key.ExportPkcs8PrivateKeyPem());
    }
}
