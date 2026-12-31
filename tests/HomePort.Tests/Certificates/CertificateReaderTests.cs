using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Web.Certificates;

namespace HomePort.Tests.Certificates;

/// <summary>Uploaded certificates and keys: every usual kind is read, and a broken or hostile one gets a plain answer.</summary>
public sealed class CertificateReaderTests : IDisposable
{
    private static readonly PbeParameters Protection = new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 2000);

    private readonly MadeCertificates _made = new();

    public void Dispose() => _made.Dispose();

    [Theory]
    [InlineData(true, "SHA256")]
    [InlineData(true, "SHA384")]
    [InlineData(true, "SHA512")]
    [InlineData(false, "SHA256")]
    [InlineData(false, "SHA384")]
    [InlineData(false, "SHA512")]
    public void A_signature_is_checked_with_the_key_that_made_it(bool isRsa, string hash)
    {
        using var signed = Authority(new HashAlgorithmName(hash));
        using var other = Authority(new HashAlgorithmName(hash));
        Assert.True(CertificateReader.IsSignedBy(signed, signed));
        Assert.False(CertificateReader.IsSignedBy(signed, other));
        Assert.False(CertificateReader.IsSignedBy(signed, _made.Intermediate));

        X509Certificate2 Authority(HashAlgorithmName with)
        {
            using var rsa = RSA.Create(2048);
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var request = isRsa ? new CertificateRequest("CN=Example Root", rsa, with, RSASignaturePadding.Pkcs1) : new CertificateRequest("CN=Example Root", ecdsa, with);
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }
    }

    /// <summary>Made with OpenSSL: a certificate and its authority, with an RSA-PSS key that's only for that in "psskey".</summary>
    [Theory]
    [InlineData("pss256", true)]
    [InlineData("pss384", true)]
    [InlineData("pss512", true)]
    [InlineData("psskey", true)]
    [InlineData("salt20", null)]
    [InlineData("mgfother", null)]
    [InlineData("ed25519", null)]
    [InlineData("sha1", null)]
    public void Another_tools_signature_is_checked_or_called_unknown(string name, bool? isSigned)
    {
        var (leaf, authority) = Load(name);
        Assert.Equal(isSigned, CertificateReader.IsSignedBy(leaf, authority));
        Assert.Equal(isSigned, CertificateReader.IsSignedBy(authority, authority));
        if (isSigned == true)
        {
            // Another key, and one changed bit in the signature or in what's signed.
            Assert.False(CertificateReader.IsSignedBy(leaf, Load(name == "pss256" ? "psskey" : "pss256").Authority));
            var changed = leaf.RawData;
            changed[^1] ^= 1;
            using var broken = X509CertificateLoader.LoadCertificate(changed);
            Assert.False(CertificateReader.IsSignedBy(broken, authority));
            changed[^1] ^= 1;
            changed[changed.AsSpan().IndexOf("app.example.com"u8)] = (byte)'z';
            using var renamed = X509CertificateLoader.LoadCertificate(changed);
            Assert.False(CertificateReader.IsSignedBy(renamed, authority));
        }

        static (X509Certificate2 Leaf, X509Certificate2 Authority) Load(string name)
        {
            var both = new X509Certificate2Collection();
            both.ImportFromPemFile(Path.Combine(AppContext.BaseDirectory, "Certificates", "Signed", name + ".pem"));
            return (both[0], both[1]);
        }
    }

    [Fact]
    public void An_authority_that_signs_with_rsa_pss_is_fine_and_an_unknown_signature_is_not_blamed_on_it()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Example Office", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var far = RSA.Create(2048);
        using var office = request.Create(new X500DistinguishedName("CN=Example Far Away"), X509SignatureGenerator.CreateForRSA(far, RSASignaturePadding.Pss),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(99), [1]);

        using (var read = Read(X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pss)).Certificate!)
        {
            Assert.Equal(2, read.Chain.Count);
        }

        var problem = Read(new UnknownSignature(key)).Problem!;
        Assert.Contains("Ed25519", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("didn't sign", problem, StringComparison.Ordinal);
        Assert.Contains("didn't sign", Read(X509SignatureGenerator.CreateForRSA(far, RSASignaturePadding.Pss)).Problem, StringComparison.Ordinal);

        (ReadCertificate? Certificate, string? Problem) Read(X509SignatureGenerator signer)
        {
            using var own = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var asked = new CertificateRequest("CN=example", own, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("app.example.com");
            asked.CertificateExtensions.Add(names.Build());
            using var leaf = asked.Create(office.SubjectName, signer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), [2]);
            return CertificateReader.Read(MadeCertificates.Bytes(leaf.ExportCertificatePem(), office.ExportCertificatePem(), own.ExportPkcs8PrivateKeyPem()), null, null, DateTime.UtcNow);
        }
    }

    // Says it's Ed25519, which .NET can neither make nor check.
    private sealed class UnknownSignature(RSA key) : X509SignatureGenerator
    {
        public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) => [0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x70];

        public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) => RandomNumberGenerator.GetBytes(64);

        protected override PublicKey BuildPublicKey() => new(key);
    }

    [Fact]
    public void An_intermediate_counts_only_when_it_signed_the_certificate_before_it()
    {
        // The authority renewed "One" under the same name with a new key, and the file has the old one first.
        using var two = MadeCertificates.Authority("CN=Example Two");
        using var oldOne = MadeCertificates.Authority("CN=Example One", two);
        using var one = MadeCertificates.Authority("CN=Example One", two);
        using var leaf = _made.Leaf(["app.example.com"], signer: one);
        Assert.True(CertificateReader.IsSignedBy(leaf, one));
        Assert.False(CertificateReader.IsSignedBy(leaf, oldOne));

        using var both = Read(oldOne, one, two).Certificate!;
        Assert.Equal([leaf.Thumbprint, one.Thumbprint, two.Thumbprint], both.Chain.Select(c => c.Thumbprint));
        Assert.Contains("didn't sign", Read(oldOne, two).Problem, StringComparison.Ordinal);

        (ReadCertificate? Certificate, string? Problem) Read(params X509Certificate2[] intermediates) => CertificateReader.Read(
            MadeCertificates.Bytes([leaf.ExportCertificatePem(), .. intermediates.Select(i => i.ExportCertificatePem()), MadeCertificates.KeyPem(leaf)]), null, null, DateTime.UtcNow);
    }

    [Fact]
    public void Pem_in_one_file_or_two_is_read_in_the_order_browsers_need_without_the_root()
    {
        using var leaf = _made.Leaf(["*.example.com", "example.com"]);
        var key = MadeCertificates.KeyPem(leaf);

        // Shuffled, with the root and Windows line ends and a byte order mark, as real files come.
        var all = string.Concat(_made.Root.ExportCertificatePem(), "\n", _made.Intermediate.ExportCertificatePem(), "\n", leaf.ExportCertificatePem(), "\n", key).Replace("\n", "\r\n", StringComparison.Ordinal);
        using var one = Good(CertificateReader.Read([0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes(all)], null, null, DateTime.UtcNow));
        Assert.Equal([leaf.Thumbprint, _made.Intermediate.Thumbprint], one.Chain.Select(c => c.Thumbprint));
        Assert.All(one.Chain, c => Assert.False(c.HasPrivateKey));
        Assert.Equal(["*.example.com", "example.com"], one.Facts.Names);
        Assert.Equal("Example Intermediate", one.Facts.Issuer);
        Assert.Equal("ECDSA P-256", one.Facts.KeyType);
        Assert.Equal(CertificateTrust.Private, one.Facts.Trust);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(leaf.RawData)), one.Facts.Fingerprint);
        Assert.True(CertificateReader.IsKeyOf(one.Key!, leaf));

        using var two = Good(CertificateReader.Read(MadeCertificates.Bytes(leaf.ExportCertificatePem()), MadeCertificates.Bytes(key), null, DateTime.UtcNow));
        Assert.Equal(one.Facts.Fingerprint, two.Facts.Fingerprint);
        using var der = Good(CertificateReader.Read(leaf.RawData, MadeCertificates.Bytes(key), null, DateTime.UtcNow));
        Assert.Equal(one.Facts.Fingerprint, der.Facts.Fingerprint);
    }

    [Fact]
    public void The_older_key_kinds_and_keys_with_a_passphrase_are_read()
    {
        using var rsa = RSA.Create(2048);
        using var rsaLeaf = _made.Leaf(["example.com"], key: rsa);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var ecLeaf = _made.Leaf(["example.com"], key: ecdsa);

        using (var read = Good(Read(rsaLeaf, rsa.ExportRSAPrivateKeyPem())))
        {
            Assert.Equal("RSA 2048", read.Facts.KeyType);
        }

        using (var read = Good(Read(ecLeaf, "-----BEGIN EC PARAMETERS-----\nBgUrgQQAIg==\n-----END EC PARAMETERS-----\n" + ecdsa.ExportECPrivateKeyPem())))
        {
            Assert.Equal("ECDSA P-384", read.Facts.KeyType);
        }

        foreach (var (leaf, key) in new (X509Certificate2, AsymmetricAlgorithm)[] { (rsaLeaf, rsa), (ecLeaf, ecdsa) })
        {
            var locked = key.ExportEncryptedPkcs8PrivateKeyPem("correct horse", Protection);
            using var read = Good(Read(leaf, locked, "correct horse"));
            Assert.Contains("passphrase. Type it", Read(leaf, locked).Problem, StringComparison.Ordinal);
            Assert.Contains("Check its passphrase", Read(leaf, locked, "wrong horse").Problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_pfx_is_read_with_its_password_and_leaves_nothing_in_the_windows_store()
    {
        using var rsa = RSA.Create(2048);
        using var leaf = _made.Leaf(["pfx.example.com"], key: rsa);
        var pfx = new X509Certificate2Collection { leaf, _made.Intermediate.CopyPublic() }.Export(X509ContentType.Pfx, "correct horse")!;

        using var read = Good(CertificateReader.Read(pfx, null, "correct horse", DateTime.UtcNow));
        Assert.Equal([leaf.Thumbprint, _made.Intermediate.Thumbprint], read.Chain.Select(c => c.Thumbprint));
        Assert.True(CertificateReader.IsKeyOf(read.Key!, leaf));
        Assert.Contains("type it", CertificateReader.Read(pfx, null, null, DateTime.UtcNow).Problem, StringComparison.Ordinal);
        Assert.Contains("Check the password", CertificateReader.Read(pfx, null, "wrong", DateTime.UtcNow).Problem, StringComparison.Ordinal);

        if (OperatingSystem.IsWindows())
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            Assert.Empty(store.Certificates.Find(X509FindType.FindByThumbprint, leaf.Thumbprint, validOnly: false));
        }
    }

    [Fact]
    public void A_certificate_that_would_not_work_is_refused_with_the_reason()
    {
        using var good = _made.Leaf(["example.com"]);
        using var other = _made.Leaf(["example.com"]);
        Refused("doesn't belong", Read(good, MadeCertificates.KeyPem(other)));
        Refused("more than one private key", Read(good, MadeCertificates.KeyPem(good) + MadeCertificates.KeyPem(other)));
        Refused("no private key", CertificateReader.Read(MadeCertificates.Bytes(good.ExportCertificatePem()), null, null, DateTime.UtcNow));
        Refused("no certificate", CertificateReader.Read(MadeCertificates.Bytes(MadeCertificates.KeyPem(good)), null, null, DateTime.UtcNow));

        using var expired = _made.Leaf(["example.com"], days: -1, startsIn: -30);
        Refused("expired on", Read(expired));
        using var early = _made.Leaf(["example.com"], startsIn: 5);
        Refused("isn't valid until", Read(early));
        using var nameless = _made.Leaf([]);
        Refused("no host names", Read(nameless));
        using var client = _made.Leaf(["example.com"], usage: "1.3.6.1.5.5.7.3.2");
        Refused("isn't meant for websites", Read(client));
        using var small = RSA.Create(1024);
        using var weak = _made.Leaf(["example.com"], key: small);
        Refused("needs an RSA or ECDSA", Read(weak));
        using var bitcoin = ECDsa.Create(ECCurve.CreateFromValue("1.3.132.0.10"));
        using var odd = _made.Leaf(["example.com"], key: bitcoin);
        Refused("needs an RSA or ECDSA", Read(odd));

        Refused("signing request", CertificateReader.Read(MadeCertificates.Bytes(
            new CertificateRequest("CN=example.com", bitcoin, HashAlgorithmName.SHA256).CreateSigningRequestPem()), null, null, DateTime.UtcNow));
        Refused("old kind of passphrase", Read(good, "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\nAAAA\n-----END RSA PRIVATE KEY-----"));
    }

    [Fact]
    public void Files_that_are_too_big_or_ask_for_too_much_work_are_refused_before_doing_it()
    {
        using var leaf = _made.Leaf(["example.com"]);
        using var key = leaf.GetECDsaPrivateKey()!;
        Refused("larger than 64 KB", CertificateReader.Read(new byte[CertificateReader.MaxFileBytes + 1], null, null, DateTime.UtcNow));
        Refused("larger than 64 KB", CertificateReader.Read(leaf.RawData, new byte[CertificateReader.MaxFileBytes + 1], null, DateTime.UtcNow));

        var crowd = Enumerable.Range(0, CertificateReader.MaxCertificates + 1).Select(_ =>
        {
            using var one = _made.Leaf(["example.com"]);
            return one.ExportCertificatePem();
        }).ToArray();
        Refused("more than 10 certificates", CertificateReader.Read(MadeCertificates.Bytes(crowd), null, null, DateTime.UtcNow));

        // Two billion rounds, which would take many minutes if anything tried it.
        var locked = key.ExportEncryptedPkcs8PrivateKey("correct horse", Protection);
        Assert.True(CertificateReader.IsReasonableWork(locked));
        var endless = WithRounds(int.MaxValue);
        Assert.False(CertificateReader.IsReasonableWork(endless));
        Refused("can't open the way that key is protected", Read(leaf, new string(PemEncoding.Write("ENCRYPTED PRIVATE KEY", endless)), "correct horse"));

        Refused("too much work", CertificateReader.Read(WithMacRounds(leaf.Export(X509ContentType.Pfx, "correct horse"), int.MaxValue), null, "correct horse", DateTime.UtcNow));
    }

    [Fact]
    public void Only_one_passphrase_is_worked_out_for_an_upload()
    {
        using var leaf = _made.Leaf(["example.com"]);
        using var key = leaf.GetECDsaPrivateKey()!;
        var certificate = leaf.ExportCertificatePem();
        var one = key.ExportEncryptedPkcs8PrivateKeyPem("x", Protection);

        // The same key locked again has another salt, so it would be the same work again.
        var two = key.ExportEncryptedPkcs8PrivateKeyPem("x", Protection);
        Refused("more than one key or file with a passphrase", CertificateReader.Read(MadeCertificates.Bytes(certificate, one, two), null, "x", DateTime.UtcNow));
        Refused("more than one key or file with a passphrase", CertificateReader.Read(MadeCertificates.Bytes(certificate, one), MadeCertificates.Bytes(two), "x", DateTime.UtcNow));
        Refused("more than one key or file with a passphrase", CertificateReader.Read(leaf.Export(X509ContentType.Pfx, "x"), MadeCertificates.Bytes(one), "x", DateTime.UtcNow));

        // An exact copy, the key in both files, isn't opened twice.
        using var read = Good(CertificateReader.Read(MadeCertificates.Bytes(certificate, one), MadeCertificates.Bytes(one), "x", DateTime.UtcNow));
    }

    [Fact]
    public async Task One_upload_is_read_at_a_time()
    {
        var hold = new TaskCompletionSource();
        var reads = 0;
        using var uploads = new CertificateUploads
        {
            Reader = (_, _, _, _) =>
            {
                // Only the first waits, so a second one that wrongly gets in fails the test instead of hanging it.
                if (Interlocked.Increment(ref reads) == 1)
                {
                    hold.Task.Wait(TestContext.Current.CancellationToken);
                }

                return (null, "read");
            },
        };
        var first = uploads.ReadAsync([], null, null, DateTime.UtcNow);
        var second = await uploads.ReadAsync([], null, null, DateTime.UtcNow);
        hold.SetResult();
        Assert.Equal(CertificateUploads.Busy, second.Problem);
        Assert.Equal("read", (await first).Problem);
        Assert.Equal("read", (await uploads.ReadAsync([], null, null, DateTime.UtcNow)).Problem);
    }

    [Fact]
    public void Broken_files_never_throw_and_never_repeat_what_was_in_them()
    {
        using var rsa = RSA.Create(2048);
        using var leaf = _made.Leaf(["example.com"], key: rsa);
        var keyPem = MadeCertificates.KeyPem(leaf);
        var lines = keyPem.Split('\n').Where(line => line.Length > 20).ToList();
        var random = new Random(261);
        byte[][] files =
        [
            MadeCertificates.Bytes(leaf.ExportCertificatePem(), keyPem),
            leaf.Export(X509ContentType.Pfx, "x"),
            leaf.RawData,
            MadeCertificates.Bytes(leaf.ExportCertificatePem(), rsa.ExportEncryptedPkcs8PrivateKeyPem("x", Protection)),
        ];

        foreach (var file in files)
        {
            for (var i = 0; i < 120; i++)
            {
                var broken = (byte[])file.Clone();
                for (var flips = random.Next(1, 6); flips > 0; flips--)
                {
                    broken[random.Next(broken.Length)] = (byte)random.Next(256);
                }

                broken = i % 3 == 0 ? broken[..random.Next(broken.Length)] : broken;
                var (certificate, problem) = CertificateReader.Read(broken, null, "x", DateTime.UtcNow);
                using (certificate)
                {
                    Assert.True(certificate is null != problem is null);
                    // One of the reader's own sentences, never a piece of the file or an exception's text.
                    Assert.DoesNotContain("MII", problem ?? string.Empty, StringComparison.Ordinal);
                    Assert.False(problem is not null && lines.Any(line => problem.Contains(line, StringComparison.Ordinal)));
                }
            }
        }

        foreach (var junk in new[] { "", "hello", "-----BEGIN CERTIFICATE-----", "-----BEGIN CERTIFICATE-----\n!!!\n-----END CERTIFICATE-----", "\0\0\0", "0\u0080" })
        {
            Assert.NotNull(CertificateReader.Read(Encoding.Latin1.GetBytes(junk), null, null, DateTime.UtcNow).Problem);
        }
    }

    [Fact]
    public void A_self_signed_certificate_is_taken_and_marked_so()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=nas.example.com", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("NAS.example.com");
        request.CertificateExtensions.Add(names.Build());
        using var own = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var read = Good(Read(own));

        Assert.Equal(CertificateTrust.SelfSigned, read.Facts.Trust);
        Assert.Equal(["nas.example.com"], read.Facts.Names);
        Assert.Single(read.Chain);
    }

    // The same PFX, asking for this many rounds to check its password.
    private static byte[] WithMacRounds(byte[] pfx, int rounds)
    {
        var parts = new AsnReader(pfx, AsnEncodingRules.BER).ReadSequence();
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteEncodedValue(parts.ReadEncodedValue().Span);
            writer.WriteEncodedValue(parts.ReadEncodedValue().Span);
            var mac = parts.ReadSequence();
            using (writer.PushSequence())
            {
                writer.WriteEncodedValue(mac.ReadEncodedValue().Span);
                writer.WriteEncodedValue(mac.ReadEncodedValue().Span);
                writer.WriteInteger(rounds);
            }
        }

        return writer.Encode();
    }

    private static byte[] WithRounds(int rounds)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("1.2.840.113549.1.5.13");
                using (writer.PushSequence())
                {
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("1.2.840.113549.1.5.12");
                        using (writer.PushSequence())
                        {
                            writer.WriteOctetString(new byte[16]);
                            writer.WriteInteger(rounds);
                        }
                    }

                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("2.16.840.1.101.3.4.1.42");
                        writer.WriteOctetString(new byte[16]);
                    }
                }
            }

            writer.WriteOctetString(new byte[160]);
        }

        return writer.Encode();
    }

    private static (ReadCertificate? Certificate, string? Problem) Read(X509Certificate2 certificate, string? key = null, string? passphrase = null) =>
        CertificateReader.Read(MadeCertificates.Bytes(certificate.ExportCertificatePem()), MadeCertificates.Bytes(key ?? MadeCertificates.KeyPem(certificate)), passphrase, DateTime.UtcNow);

    private static ReadCertificate Good((ReadCertificate? Certificate, string? Problem) read)
    {
        Assert.Null(read.Problem);
        return read.Certificate!;
    }

    private static void Refused(string reason, (ReadCertificate? Certificate, string? Problem) read)
    {
        Assert.Null(read.Certificate);
        Assert.Contains(reason, read.Problem, StringComparison.Ordinal);
    }
}

file static class CertificateExtensions
{
    public static X509Certificate2 CopyPublic(this X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);
}
