using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Data;
using HomePort.Integrations;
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
    // an IA5String email; DC components and a multi-valued RDN; a name .NET encodes (PrintableString throughout);
    // characters their string types don't allow, which OpenSSL reads as Latin-1: "AT&T_" in a PrintableString and
    // bytes above 0x7F in an IA5String; a UniversalString (UCS-4) with repeated spaces, upper case, non-ASCII letters and
    // a character outside the BMP.
    [Theory]
    [InlineData("MDsxCzAJBgNVBAYTAlVTMRUwEwYDVQQKDAxFeGFtcGxlIENvcnAxFTATBgNVBAMMDENvcnAgUm9vdCBDQQ==", "cbcd6e89")]
    [InlineData("MFoxHTAbBgNVBAMMFCAgTWl4ZWQgICBDQVNFCU5hbWUgMRcwFQYDVQQKDA7DnG7Dr2NvZGUgw5ZSRzEgMB4GCSqGSIb3DQEJARYRQWRtaW5ARXhhbXBsZS5DT00=", "1118582e")]
    [InlineData("MEoxFDASBgoJkiaJk/IsZAEZFgRDb3JwMRQwEgYKCZImiZPyLGQBGRYEVGVzdDEcMAwGA1UEAwwFTXVsdGkwDAYDVQQLDAVWYWx1ZQ==", "11da7254")]
    [InlineData("MF4xCzAJBgNVBAYTAkRFMREwDwYDVQQKEwhIb21lUG9ydDEcMBoGA1UECxMTRGlyZWN0b3J5ICBTZXJ2aWNlczEeMBwGA1UEAxMVSG9tZVBvcnQgTERBUCBUZXN0IENB", "5c4a7dba")]
    [InlineData("MCsxFzAVBgNVBAMTDkFUJlRfIFJvb3QgIENBMRAwDgYDVQQKDAdFeGFtcGxl", "27ba6cf2")]
    [InlineData("MCoxEjAQBgNVBAMWCUNhZukgUtZPVDEUMBIGCgmSJomT8ixkARkWBENvcnA=", "9fd4ce20")]
    [InlineData("MGoxUTBPBgNVBAMcSAAAACAAAAAgAAAA3AAAAG4AAADvAAAAIAAAACAAAAAgAAAAUgAAAE8AAABPAAAAVAAAACAAAABDAAAAQQAAACAAAdUYAAAAIDEVMBMGA1UECgwMRXhhbXBsZSBDb3Jw", "cc3aa303")]
    public void The_subject_hash_matches_openssl(string subject, string expected) =>
        Assert.Equal(expected, LdapCertificateAuthority.SubjectHash(new X500DistinguishedName(Convert.FromBase64String(subject))));

    [Fact]
    public void A_universal_string_that_is_not_ucs4_cannot_be_hashed()
    {
        // CN as a UniversalString of three bytes, and of one code point above U+10FFFF.
        byte[] truncated = [0x30, 0x0E, 0x31, 0x0C, 0x30, 0x0A, 0x06, 0x03, 0x55, 0x04, 0x03, 0x1C, 0x03, 0x00, 0x00, 0x41];
        byte[] outOfRange = [0x30, 0x0F, 0x31, 0x0D, 0x30, 0x0B, 0x06, 0x03, 0x55, 0x04, 0x03, 0x1C, 0x04, 0x00, 0x11, 0x00, 0x00];

        Assert.ThrowsAny<ArgumentException>(() => LdapCertificateAuthority.CanonicalName(truncated));
        Assert.ThrowsAny<ArgumentException>(() => LdapCertificateAuthority.CanonicalName(outOfRange));
    }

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

        Assert.Equal(LdapTrustState.None, authority.GetTrust(withDirectory: true).State);
        Assert.False((await authority.SaveAsync(key, Cancel)).Saved);
        Assert.False((await authority.SaveAsync("not a certificate"u8.ToArray(), Cancel)).Saved);
        Assert.False((await authority.SaveAsync(new byte[70 * 1024], Cancel)).Saved);
        Assert.False(File.Exists(authority.FilePath));

        Assert.Equal((true, null), await authority.SaveAsync(Encoding.ASCII.GetBytes(ca.ExportCertificatePem() + "\n" + intermediate.ExportCertificatePem()), Cancel));
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await File.ReadAllTextAsync(authority.FilePath, Cancel), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(data.Path, "certs", "ldap-ca.pem"), authority.FilePath);
        var first = authority.GetTrust(withDirectory: true).Directory;
        Assert.NotNull(first);
        Assert.Equal(
            new[] { LdapCertificateAuthority.SubjectHash(ca.SubjectName) + ".0", LdapCertificateAuthority.SubjectHash(intermediate.SubjectName) + ".0" }.Order(StringComparer.Ordinal),
            Directory.GetFiles(first).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A new upload gets a new folder. The old one stays while this process runs (a bind may still be reading it) and
        // goes when the next process prepares its folder.
        Assert.Equal((true, null), await authority.SaveAsync(other.RawData, Cancel));
        var second = authority.GetTrust(withDirectory: true).Directory;
        Assert.NotEqual(first, second);
        Assert.True(Directory.Exists(first));
        Assert.Equal(other.RawData, X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(second!)), Cancel)).RawData);
        var restarted = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        Assert.Equal(second, restarted.GetTrust(withDirectory: true).Directory);
        Assert.False(Directory.Exists(first));
        Assert.Equal([second], Directory.GetDirectories(Path.GetDirectoryName(second)!));

        authority.Remove();
        Assert.False(authority.IsUploaded);
        Assert.Equal(LdapTrust.None, authority.GetTrust(withDirectory: true));
    }

    [Fact]
    public async Task An_upload_whose_pem_would_exceed_the_limit_is_refused_and_keeps_the_previous_ca()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        Assert.Equal((true, null), await authority.SaveAsync(ca.RawData, Cancel));
        var before = await File.ReadAllTextAsync(authority.FilePath, Cancel);

        // About 55 KB as DER, about 75 KB as PEM.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Bulky CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.55555.1", new byte[55 * 1024], false));
        using var bulky = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        Assert.True(bulky.RawData.Length < CustomCertificateAuthority.MaxFileBytes);

        var (saved, error) = await authority.SaveAsync(bulky.RawData, Cancel);

        Assert.False(saved);
        Assert.NotNull(error);
        Assert.Equal(before, await File.ReadAllTextAsync(authority.FilePath, Cancel));
        Assert.Equal(LdapTrustState.Ready, authority.GetTrust().State);
    }

    [Fact]
    public async Task Unusual_names_upload_and_get_the_file_names_openssl_expects()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        using var printable = TestCertificates.CreateCa(new X500DistinguishedName(Convert.FromBase64String("MCsxFzAVBgNVBAMTDkFUJlRfIFJvb3QgIENBMRAwDgYDVQQKDAdFeGFtcGxl")));
        using var highBytes = TestCertificates.CreateCa(new X500DistinguishedName(Convert.FromBase64String("MCoxEjAQBgNVBAMWCUNhZukgUtZPVDEUMBIGCgmSJomT8ixkARkWBENvcnA=")));
        using var universal = TestCertificates.CreateCa(new X500DistinguishedName(Convert.FromBase64String(
            "MGoxUTBPBgNVBAMcSAAAACAAAAAgAAAA3AAAAG4AAADvAAAAIAAAACAAAAAgAAAAUgAAAE8AAABPAAAAVAAAACAAAABDAAAAQQAAACAAAdUYAAAAIDEVMBMGA1UECgwMRXhhbXBsZSBDb3Jw")));

        var saved = await authority.SaveAsync(
            Encoding.ASCII.GetBytes(printable.ExportCertificatePem() + "\n" + highBytes.ExportCertificatePem() + "\n" + universal.ExportCertificatePem()), Cancel);

        Assert.Equal((true, null), saved);
        var trust = authority.GetTrust(withDirectory: true);
        Assert.Equal(LdapTrustState.Ready, trust.State);
        Assert.Equal(["27ba6cf2.0", "9fd4ce20.0", "cc3aa303.0"], Directory.GetFiles(trust.Directory!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_certificate_whose_name_cannot_be_hashed_is_refused_at_upload()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        // A self-signed CA whose CN is a UTF8String holding 0xFF, which isn't UTF-8 (OpenSSL can't hash it either). On
        // Windows it loads and its name is refused; .NET on Linux already refuses to load it.
        var broken = Convert.FromBase64String(
            "MIIBKDCBzqADAgECAgkAryArvw0FzDgwCgYIKoZIzj0EAwIwDzENMAsGA1UEAwwEQUL/QzAeFw0yNjAxMDEwMDAwMDBaFw00NjAxMDEwMDAwMDBaMA8xDTALBgNVBAMMBEFC/0MwWTATBgcqhkjOPQIBBggqhkjOPQMBBwNCAAQdHdfJZ8RCYLmive2z3zcPv1bhKddpr6DACiSecHF2RKU5ujkwacn0WaqF0YD+UzrQ7uUySzz71ClQifMC8YqYoxMwETAPBgNVHRMBAf8EBTADAQH/MAoGCCqGSM49BAMCA0kAMEYCIQDYFrYiWu56xRL6CIBOgFDiP7hoc6ozsHQZPWrwLnWchAIhAOChUMMUeTI5QKbFxxi5HEH4ZYzMqMDyhz8eTbxsF/4f");

        var (saved, error) = await authority.SaveAsync(broken, Cancel);

        Assert.False(saved);
        Assert.NotNull(error);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("name can't be read", error, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(authority.FilePath));
    }

    [Fact]
    public async Task A_ca_that_is_there_but_cannot_be_read_or_prepared_refuses_tls_instead_of_using_the_system_roots()
    {
        using var data = new TempDirectory();
        var certs = Path.Combine(data.Path, "certs");
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        Assert.Equal((true, null), await new LdapCertificateAuthority(certs).SaveAsync(ca.RawData, Cancel));
        var settings = new LdapSettings { Enabled = true, Hosts = ["ldaps://127.0.0.1:1"] };

        // The trust folder can't be written (here a file is in its way): Linux connections need it.
        Directory.Delete(Path.Combine(certs, "ldap-ca.d"), recursive: true);
        await File.WriteAllTextAsync(Path.Combine(certs, "ldap-ca.d"), "in the way", Cancel);
        var noFolder = new LdapCertificateAuthority(certs);
        Assert.Equal(LdapTrustState.Error, noFolder.GetTrust(withDirectory: true).State);
        Assert.Equal(LdapTrustState.Ready, noFolder.GetTrust().State);

        // The CA file can't be read right now (held open by someone else): refused on every platform.
        await using (new FileStream(Path.Combine(certs, LdapCertificateAuthority.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = new LdapCertificateAuthority(certs);
            var trust = locked.GetTrust();
            var result = await new LdapGateway(locked).BindAsync(settings, "someone", "password", null, Cancel);

            Assert.Equal(LdapTrustState.Error, trust.State);
            Assert.Equal(LdapBindStatus.Failed, result.Status);
            Assert.Contains("CA certificate can't be read", result.Error, StringComparison.Ordinal);
        }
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

        Assert.Equal(LdapTrustState.Error, authority.GetTrust().State);
        Assert.Equal(LdapBindStatus.Failed, result.Status);
        Assert.Contains("CA certificate can't be read", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_settings_page_shows_the_ca_the_way_connections_on_this_platform_see_it()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("ca-status-admin", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        var certs = Directory.CreateDirectory(Path.Combine(factory.DataPath, "certs")).FullName;
        using var ca = TestCertificates.CreateCa("CN=Corp Root CA");
        await File.WriteAllTextAsync(Path.Combine(certs, LdapCertificateAuthority.FileName), ca.ExportCertificatePem(), Cancel);
        // The CA reads fine, but the folder OpenLDAP needs on Linux can't be written (a file is in its way).
        await File.WriteAllTextAsync(Path.Combine(certs, "ldap-ca.d"), "in the way", Cancel);

        var page = await client.GetStringAsync(new Uri("/admin/signin", UriKind.Relative), Cancel);

        Assert.Contains(OperatingSystem.IsWindows() ? "A CA certificate is uploaded" : "LDAPS and StartTLS are refused", page, StringComparison.Ordinal);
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

        async Task<string?> SaveAsync(User user, byte[]? upload)
        {
            var caller = await WithDbAsync(factory, db => CallerAsync(db, user));
            return (await AdminPage.RunAsCallerAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, (services, current) =>
                HomePort.Web.Auth.SigninSettingsAdmin.SaveCaAsync(HomePort.Web.Admin.AdminCall.ForPage(services, current), upload, null, _ => { }, Cancel)))?.Message;
        }

        Task<string?> UploadAsync(User user) => SaveAsync(user, ca.RawData);

        Assert.Equal("Only admins can do that.", await UploadAsync(coAdmin));
        Assert.False(authority.IsUploaded);

        // An Admin confirms it's them first.
        Assert.NotNull(await UploadAsync(admin));
        Assert.False(authority.IsUploaded);
        HomePort.Web.Auth.Oidc.SignInProof.RememberPassword(factory.Services, (await WithDbAsync(factory, db => CallerAsync(db, admin))).SessionId!, admin.SecurityStamp);
        Assert.Null(await UploadAsync(admin));
        Assert.True(authority.IsUploaded);
        Assert.Equal(Path.Combine(factory.DataPath, "certs", "ldap-ca.pem"), authority.FilePath);

        Assert.Equal("Only admins can do that.", await SaveAsync(coAdmin, null));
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
    public static X509Certificate2 CreateCa(string subject, X509Certificate2? issuer = null) => CreateCa(new X500DistinguishedName(subject), issuer);

    public static X509Certificate2 CreateCa(X500DistinguishedName subject, X509Certificate2? issuer = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        // An intermediate ends with its issuer (computing "now + 5 years" again could land a second after it).
        var (notBefore, notAfter) = (DateTimeOffset.UtcNow.AddDays(-30), issuer is null ? DateTimeOffset.UtcNow.AddYears(5) : new DateTimeOffset(issuer.NotAfter));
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
