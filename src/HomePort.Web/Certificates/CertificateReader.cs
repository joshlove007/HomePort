using System.Formats.Asn1;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Integrations;
using HomePort.Web.Admin;

namespace HomePort.Web.Certificates;

/// <summary>
/// An uploaded certificate, checked: the certificate, the intermediates it needs in order, and its private key as PKCS#8
/// (wiped when disposed). <see cref="Key"/> is null for a certificate that answers a signing request.
/// </summary>
internal sealed class ReadCertificate(IReadOnlyList<X509Certificate2> chain, byte[]? key, CertificateVersion facts) : IDisposable
{
    public IReadOnlyList<X509Certificate2> Chain => chain;

    public byte[]? Key => key;

    public CertificateVersion Facts => facts;

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        foreach (var certificate in chain)
        {
            certificate.Dispose();
        }
    }
}

/// <summary>
/// Reads what an Admin uploads: PEM (certificates, a private key with or without a passphrase, in one file or two), PFX or
/// DER. Uploads may be broken or hostile, so sizes, counts and passphrase work are limited before anything is decoded,
/// and every problem is one of the sentences here, never a library's message (which could quote the input).
/// </summary>
internal static class CertificateReader
{
    /// <summary>The largest file accepted, certificate or key.</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>The most certificates in one upload.</summary>
    public const int MaxCertificates = 10;

    /// <summary>The most names in one certificate.</summary>
    public const int MaxNames = 250;

    /// <summary>
    /// The most passphrase rounds HomePort works through for one upload (a file may ask for billions). A PFX's are split
    /// between checking its password and opening it. It holds for the whole upload because only one thing with a
    /// passphrase is opened (<see cref="Found.Opens"/>).
    /// </summary>
    public const int MaxIterations = 1_000_000;

    public const int MinRsaBits = 2048;
    public const int MaxRsaBits = 8192;

    private const string RsaOid = "1.2.840.113549.1.1.1";
    private const string NotInOrder = "Each certificate in the chain has to be signed by the next one, with nothing else in between.";
    private const string PssOid = "1.2.840.113549.1.1.10";
    private const string EcOid = "1.2.840.10045.2.1";

    /// <summary>A host name among the subject alternative names (dNSName, RFC 5280).</summary>
    private static readonly Asn1Tag DnsName = new(TagClass.ContextSpecific, 2);
    private const string AnyUsageOid = "2.5.29.37.0";

    // The curves browsers accept.
    private static readonly Dictionary<string, string> Curves = new(StringComparer.Ordinal)
    {
        ["1.2.840.10045.3.1.7"] = "P-256",
        ["1.3.132.0.34"] = "P-384",
        ["1.3.132.0.35"] = "P-521",
    };

    private static readonly Pkcs12LoaderLimits PfxLimits = new()
    {
        MacIterationLimit = MaxIterations / 2,
        IndividualKdfIterationLimit = MaxIterations / 2,
        TotalKdfIterationLimit = MaxIterations / 2,
        MaxCertificates = MaxCertificates,
        MaxKeys = MaxCertificates,
    };

    private const string TooBig = "That file is larger than 64 KB, which is more than a certificate or key needs.";
    private const string Unreadable = "That file can't be read as a certificate. Upload PEM (.pem, .crt, .cer, .key) or PFX (.pfx, .p12).";
    private const string OnlyOnePassphrase = "There's more than one key or file with a passphrase. Upload one certificate with its own key.";
    private const string WrongIssuer =
        "An intermediate in there has the right name, but it didn't sign the certificate it should have. The authority may have renewed it: download the intermediates that belong to this certificate.";

    private const string WrongKeyType = "HomePort needs an RSA or ECDSA (P-256, P-384 or P-521) key: browsers don't accept others.";

    /// <summary>A certificate with its key, from one file or a certificate file and a key file.</summary>
    public static (ReadCertificate? Certificate, string? Problem) Read(byte[] certificateFile, byte[]? keyFile, string? passphrase, DateTime now)
    {
        if (certificateFile.Length > MaxFileBytes || keyFile?.Length > MaxFileBytes)
        {
            return (null, TooBig);
        }

        var found = new Found();
        try
        {
            if ((Collect(certificateFile, passphrase, found) ?? (keyFile is null ? null : Collect(keyFile, passphrase, found))) is { } problem)
            {
                return (null, problem);
            }

            if (found.Certificates.Count == 0)
            {
                return (null, "There's no certificate in that file.");
            }

            if (found.Key is null)
            {
                return (null, "There's no private key with that certificate. Add the key file, or upload a PFX that includes the key.");
            }

            return Finish(found, found.Key, now, keepKey: true);
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return (null, Unreadable);
        }
        finally
        {
            found.Dispose();
        }
    }

    /// <summary>The certificate that answers a signing request, for the key HomePort made (<paramref name="key"/>, PKCS#8).</summary>
    public static (ReadCertificate? Certificate, string? Problem) ReadAnswer(byte[] certificateFile, byte[] key, DateTime now)
    {
        if (certificateFile.Length > MaxFileBytes)
        {
            return (null, TooBig);
        }

        var found = new Found();
        try
        {
            if (Collect(certificateFile, null, found) is { } problem)
            {
                return (null, problem);
            }

            if (found.Key is not null)
            {
                return (null, "That includes a private key, which HomePort doesn't need: it already has the key for this request. Upload only the certificate.");
            }

            return found.Certificates.Count == 0 ? (null, "There's no certificate in that text or file.") : Finish(found, key, now, keepKey: false);
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return (null, Unreadable);
        }
        finally
        {
            found.Dispose();
        }
    }

    /// <summary>
    /// The certificate HomePort has already (<paramref name="certificate"/>, DER), with the intermediates in
    /// <paramref name="file"/>. The file may have the certificate in it too, but no key.
    /// </summary>
    public static (ReadCertificate? Certificate, string? Problem) ReadChain(byte[] file, IReadOnlyList<byte[]> stored, byte[] key, DateTime now)
    {
        if (file.Length > MaxFileBytes)
        {
            return (null, TooBig);
        }

        var found = new Found();
        try
        {
            found.AddStored(stored.Skip(1));
            if ((found.AddCertificate(stored[0]) ?? Collect(file, null, found)) is { } problem)
            {
                return (null, problem);
            }

            return found.Key is null
                ? Finish(found, key, now, keepKey: false)
                : (null, "That includes a private key, which HomePort doesn't need: it already has this certificate's. Upload only the certificates.");
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return (null, Unreadable);
        }
        finally
        {
            found.Dispose();
        }
    }

    /// <summary>What a certificate says about itself. Throws <see cref="CryptographicException"/> (or the like) for one that can't be read.</summary>
    public static CertificateVersion FactsOf(X509Certificate2 certificate) => new()
    {
        Names = NamesOf(certificate),
        Issuer = Printable(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true)),
        NotBefore = certificate.NotBefore.ToUniversalTime(),
        NotAfter = certificate.NotAfter.ToUniversalTime(),
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.RawData)),
        KeyType = KeyTypeOf(certificate) ?? string.Empty,
    };

    /// <summary>Whether <paramref name="key"/> (PKCS#8) is the certificate's own key, shown by signing with it.</summary>
    public static bool IsKeyOf(byte[] key, X509Certificate2 certificate)
    {
        try
        {
            var data = RandomNumberGenerator.GetBytes(32);
            if (certificate.PublicKey.Oid.Value == RsaOid)
            {
                using var known = certificate.GetRSAPublicKey();
                using var rsa = RSA.Create();
                rsa.ImportPkcs8PrivateKey(key, out _);
                return known is not null && known.KeySize == rsa.KeySize &&
                    known.VerifyData(data, rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            using var publicKey = certificate.GetECDsaPublicKey();
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(key, out _);
            return publicKey is not null && publicKey.KeySize == ecdsa.KeySize && publicKey.VerifyData(data, ecdsa.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return false;
        }
    }

    /// <summary>What decoding a broken or hostile file throws.</summary>
    internal static bool IsBadInput(Exception exception) =>
        exception is CryptographicException or AsnContentException or ArgumentException or FormatException or OverflowException or NotSupportedException or InvalidOperationException;

    private static (ReadCertificate? Certificate, string? Problem) Finish(Found found, byte[] key, DateTime now, bool keepKey)
    {
        var usable = found.Certificates.Where(c => KeyTypeOf(c) is not null).ToList();
        if (usable.Count == 0)
        {
            return (null, WrongKeyType);
        }

        if (usable.Find(c => IsKeyOf(key, c)) is not { } leaf)
        {
            return (null, keepKey
                ? "The private key doesn't belong to that certificate. Check that both files are from the same order or folder."
                : "That certificate wasn't made from this signing request. Use the one your certificate authority sent for it.");
        }

        var facts = FactsOf(leaf);
        if (Unfit(leaf, facts) is { } unfit)
        {
            return (null, unfit);
        }

        if (facts.NotAfter <= now)
        {
            return (null, $"That certificate expired on {Day(facts.NotAfter)}.");
        }

        if (facts.NotBefore > now)
        {
            return (null, $"That certificate isn't valid until {Day(facts.NotBefore)}.");
        }

        var (chain, problem) = InOrder(leaf, found.Certificates, [], now);
        if (problem is not null)
        {
            return (null, problem);
        }

        facts.Trust = TrustOf(leaf, chain.Skip(1));
        if (facts.Trust != CertificateTrust.Public && found.Stored.Count > 0)
        {
            // The upload alone doesn't get there: the intermediates HomePort has already may be the rest of the way.
            (chain, problem) = InOrder(leaf, found.Certificates, found.Stored, now);
            if (problem is not null)
            {
                return (null, problem);
            }

            facts.Trust = TrustOf(leaf, chain.Skip(1));
        }

        found.Release(chain);
        return (new ReadCertificate(chain, keepKey ? found.TakeKey() : null, facts), null);
    }

    // Why browsers wouldn't take it for any address, whenever they look.
    private static string? Unfit(X509Certificate2 leaf, CertificateVersion facts) =>
        facts.Names.Count == 0 ? "That certificate has no host names in it (subject alternative names), so browsers wouldn't accept it for any address."
        : facts.Names.Count > MaxNames ? $"That certificate has more than {MaxNames} names, which is more than HomePort takes."
        : leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is { } usage &&
            !usage.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value is CustomCertificateAuthority.ServerAuthenticationOid or AnyUsageOid)
            ? "That certificate isn't meant for websites (it lacks \"TLS Web Server Authentication\"), so browsers wouldn't accept it."
        : null;

    /// <summary>
    /// The certificates in a chain sent through the API, in its order, without a root at the end (devices use their own
    /// copy). Null when it isn't PEM with only certificates in it, each of them once.
    /// </summary>
    public static List<byte[]>? ReadPem(string pem)
    {
        var chain = new List<byte[]>();
        ReadOnlySpan<char> text = pem;
        try
        {
            while (PemEncoding.TryFind(text, out var found))
            {
                if (text[found.Label] is not "CERTIFICATE" || chain.Count == MaxCertificates)
                {
                    return null;
                }

                var der = Convert.FromBase64String(text[found.Base64Data].ToString());
                using var certificate = X509CertificateLoader.LoadCertificate(der);
                chain.Add(certificate.RawData);
                text = text[found.Location.End..];
            }

            // One that's cut off or damaged is skipped above, which would leave a hole nobody hears about.
            if (chain.Count == 0 || pem.AsSpan().Count("-----BEGIN ") != chain.Count)
            {
                return null;
            }

            // Before the root goes, or a second one would pass as the root's own signer.
            if (chain.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Count() != chain.Count)
            {
                return null;
            }

            using var last = X509CertificateLoader.LoadCertificate(chain[^1]);
            return chain.Count > 1 && IsSelfIssued(last) && NotSignedBy(chain[^2], last) is null ? chain[..^1] : chain;
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// A chain from <see cref="ReadPem"/> with every check of contract C26 (docs/admin-api.md, "Send the chain"): the
    /// certificate made with <paramref name="key"/> (PKCS#8) for exactly <paramref name="names"/>, valid now, each one signed
    /// by the next, up to an authority in <paramref name="roots"/> (null: those this system trusts).
    /// </summary>
    public static (ReadCertificate? Certificate, string? Code, string? Problem) ReadIssued(
        IReadOnlyList<byte[]> sent, byte[] key, IReadOnlyCollection<string> names, X509Certificate2Collection? roots, DateTime now)
    {
        var chain = sent.Select(der => X509CertificateLoader.LoadCertificate(der)).ToList();
        ReadCertificate? read = null;
        try
        {
            var (code, problem) = Check(out var facts);
            read = code is null ? new ReadCertificate(chain, null, facts) : null;
            return (read, code, problem);
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return (null, "certificates.invalid-chain", Unreadable);
        }
        finally
        {
            if (read is null)
            {
                chain.ForEach(certificate => certificate.Dispose());
            }
        }

        (string? Code, string? Problem) Check(out CertificateVersion facts)
        {
            var leaf = chain[0];
            facts = FactsOf(leaf);
            if (KeyTypeOf(leaf) is null || !IsKeyOf(key, leaf))
            {
                return chain.Skip(1).Any(other => KeyTypeOf(other) is not null && IsKeyOf(key, other))
                    ? ("certificates.invalid-chain", "The certificate has to come first in the chain, then each one's issuer.")
                    : ("certificates.key-mismatch", "That certificate wasn't made from this request's CSR.");
            }

            if (HasOtherNames(leaf) || !facts.Names.ToHashSet(StringComparer.Ordinal).SetEquals(names))
            {
                return ("certificates.names-mismatch", "The certificate's names aren't exactly the ones this request asked for.");
            }

            if (Unfit(leaf, facts) is { } unfit)
            {
                return ("certificates.invalid-chain", unfit);
            }

            if (now < facts.NotBefore || facts.NotAfter <= now)
            {
                return ("certificates.not-valid-now", now < facts.NotBefore ? $"The certificate isn't valid until {Day(facts.NotBefore)}." : $"The certificate expired on {Day(facts.NotAfter)}.");
            }

            for (var i = 1; i < chain.Count; i++)
            {
                if (NotSignedBy(sent[i - 1], chain[i]) is { } problem)
                {
                    return ("certificates.invalid-chain", problem);
                }
            }

            facts.Trust = TrustOf(leaf, chain.Skip(1), roots);
            return facts.Trust == CertificateTrust.Public ? (null, null)
                : ("certificates.not-trusted", "The chain doesn't lead to an authority HomePort trusts. An intermediate may be missing or expired.");
        }
    }

    private static string? NotSignedBy(byte[] signed, X509Certificate2 issuer)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(signed);
        return certificate.IssuerName.RawData.AsSpan().SequenceEqual(issuer.SubjectName.RawData) ? IsSignedBy(certificate, issuer) switch
        {
            true => null,
            null => CannotCheck(certificate),
            false => NotInOrder,
        } : NotInOrder;
    }

    // The certificates and key in one file, added to found; what's wrong, if anything.
    private static string? Collect(byte[] file, string? passphrase, Found found)
    {
        // Past a byte order mark, which some editors add.
        var start = file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        var text = Encoding.ASCII.GetChars(file, start, file.Length - start);
        try
        {
            return text.AsSpan().Contains("-----BEGIN ", StringComparison.Ordinal) ? CollectPem(text, passphrase, found) : CollectBinary(file, passphrase, found);
        }
        finally
        {
            Array.Clear(text);
        }
    }

    private static string? CollectPem(ReadOnlySpan<char> text, string? passphrase, Found found)
    {
        if (text.Contains("Proc-Type:", StringComparison.Ordinal))
        {
            return "That key uses an old kind of passphrase protection HomePort can't read. Convert it first: openssl pkey -in old.key -aes256 -out new.key";
        }

        var request = false;
        while (PemEncoding.TryFind(text, out var pem))
        {
            var label = text[pem.Label];
            if (label is "CERTIFICATE" or "PRIVATE KEY" or "ENCRYPTED PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY")
            {
                var data = new byte[pem.DecodedDataLength];
                try
                {
                    if (!Convert.TryFromBase64Chars(text[pem.Base64Data], data, out var length) || length != data.Length)
                    {
                        return Unreadable;
                    }

                    if ((label is "CERTIFICATE" ? found.AddCertificate(data) : CollectKey(label, data, passphrase, found)) is { } problem)
                    {
                        return problem;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(data);
                }
            }
            else if (label.EndsWith("PRIVATE KEY", StringComparison.Ordinal))
            {
                return WrongKeyType;
            }

            request |= label.EndsWith("CERTIFICATE REQUEST", StringComparison.Ordinal);
            text = text[pem.Location.End..];
        }

        return request && found.Certificates.Count == 0
            ? "That's a signing request, not a certificate. Send it to your certificate authority and upload what they send back."
            : null;
    }

    private static string? CollectBinary(byte[] file, string? passphrase, Found found)
    {
        // Both are a SEQUENCE: a PFX starts with its version number, a certificate with another SEQUENCE.
        var content = new AsnReader(file, AsnEncodingRules.BER).ReadSequence();
        if (content.PeekTag() != Asn1Tag.Integer)
        {
            return found.AddCertificate(file);
        }

        if (!found.Opens(file, out var again))
        {
            return again ? null : OnlyOnePassphrase;
        }

        X509Certificate2Collection loaded;
        try
        {
            // In memory only: nothing goes into Windows' certificate store.
            loaded = X509CertificateLoader.LoadPkcs12Collection(file, passphrase, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable, PfxLimits);
        }
        catch (Pkcs12LoadLimitExceededException)
        {
            return "That PFX holds too much, or asks for too much work to open. Export it again with one certificate, its chain and its key.";
        }
        catch (CryptographicException)
        {
            return string.IsNullOrEmpty(passphrase)
                ? "That PFX couldn't be opened. If it has a password, type it."
                : "That PFX couldn't be opened. Check the password.";
        }

        try
        {
            foreach (var certificate in loaded)
            {
                if (certificate.HasPrivateKey)
                {
                    using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
                    if ((key is null ? WrongKeyType : found.AddKey(key.ExportPkcs8PrivateKey())) is { } problem)
                    {
                        return problem;
                    }
                }

                if (found.AddCertificate(certificate.RawData) is { } refused)
                {
                    return refused;
                }
            }

            return null;
        }
        finally
        {
            foreach (var certificate in loaded)
            {
                certificate.Dispose();
            }
        }
    }

    private static string? CollectKey(ReadOnlySpan<char> label, byte[] data, string? passphrase, Found found)
    {
        const string badKey = "The private key can't be read. It may be cut short or damaged.";
        if (label is "ENCRYPTED PRIVATE KEY")
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                return "The private key has a passphrase. Type it to add the certificate.";
            }

            if (!IsReasonableWork(data))
            {
                return "HomePort can't open the way that key is protected. Convert it first: openssl pkey -in old.key -aes256 -out new.key";
            }

            if (!found.Opens(data, out var again))
            {
                return again ? null : OnlyOnePassphrase;
            }

            // Opened once, then read as whatever kind it is: trying each kind would do the work each time.
            byte[]? opened = null;
            try
            {
                opened = Open(data, passphrase);
                return CollectKey("PRIVATE KEY", opened, null, found);
            }
            catch (Exception exception) when (IsBadInput(exception))
            {
                return "The private key couldn't be opened. Check its passphrase.";
            }
            finally
            {
                CryptographicOperations.ZeroMemory(opened);
            }
        }

        var algorithm = label switch
        {
            "RSA PRIVATE KEY" => RsaOid,
            "EC PRIVATE KEY" => EcOid,
            _ => AlgorithmOf(data),
        };
        if (algorithm is not (RsaOid or EcOid))
        {
            return WrongKeyType;
        }

        try
        {
            if (algorithm == RsaOid)
            {
                using var rsa = RSA.Create();
                if (label is "RSA PRIVATE KEY")
                {
                    rsa.ImportRSAPrivateKey(data, out _);
                }
                else
                {
                    rsa.ImportPkcs8PrivateKey(data, out _);
                }

                return found.AddKey(rsa.ExportPkcs8PrivateKey());
            }

            using var ecdsa = ECDsa.Create();
            if (label is "EC PRIVATE KEY")
            {
                ecdsa.ImportECPrivateKey(data, out _);
            }
            else
            {
                ecdsa.ImportPkcs8PrivateKey(data, out _);
            }

            return found.AddKey(ecdsa.ExportPkcs8PrivateKey());
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return badKey;
        }
    }

    private static byte[] Open(byte[] encryptedPkcs8, string passphrase)
    {
        var info = Pkcs8PrivateKeyInfo.DecryptAndDecode(passphrase.AsSpan(), encryptedPkcs8, out _);
        try
        {
            return info.Encode();
        }
        finally
        {
            if (MemoryMarshal.TryGetArray(info.PrivateKeyBytes, out var key))
            {
                CryptographicOperations.ZeroMemory(key.AsSpan());
            }
        }
    }

    // PrivateKeyInfo ::= SEQUENCE { version INTEGER, algorithm SEQUENCE { OID, ... }, ... }
    private static string? AlgorithmOf(byte[] pkcs8)
    {
        try
        {
            var info = new AsnReader(pkcs8, AsnEncodingRules.BER).ReadSequence();
            info.ReadInteger();
            return info.ReadSequence().ReadObjectIdentifier();
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether opening an encrypted key takes a sensible amount of work: .NET has no limit of its own here, and a file can
    /// ask for two billion rounds. Reads the rounds from the two layouts .NET opens, PBES2 with PBKDF2 and the older
    /// one-step kinds; anything else is refused.
    /// </summary>
    internal static bool IsReasonableWork(byte[] encryptedPkcs8)
    {
        try
        {
            var algorithm = new AsnReader(encryptedPkcs8, AsnEncodingRules.BER).ReadSequence().ReadSequence();
            var oid = algorithm.ReadObjectIdentifier();
            var parameters = algorithm.ReadSequence();
            if (oid == "1.2.840.113549.1.5.13")
            {
                var derivation = parameters.ReadSequence();
                if (derivation.ReadObjectIdentifier() != "1.2.840.113549.1.5.12")
                {
                    return false;
                }

                parameters = derivation.ReadSequence();
            }

            parameters.ReadOctetString();
            return parameters.TryReadInt32(out var rounds) && rounds is > 0 and <= MaxIterations;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    // The leaf, then each one's issuer as far as the upload has them, then as far as stored has them. A root isn't sent:
    // devices use their own copy. Authorities renew an intermediate under the same name, so a name isn't enough: only one
    // that really signed the certificate before it counts. When the upload has the name but not the signer, that's a problem.
    private static (List<X509Certificate2> Chain, string? Problem) InOrder(
        X509Certificate2 leaf, IReadOnlyList<X509Certificate2> uploaded, IReadOnlyList<X509Certificate2> stored, DateTime now)
    {
        var chain = new List<X509Certificate2> { leaf };
        while (!IsSelfIssued(chain[^1]))
        {
            var last = chain[^1];
            var named = Named(uploaded);
            if (named.Count == 0)
            {
                if (Signer(Named(stored)) is not { } known)
                {
                    return (chain, null);
                }

                chain.Add(known);
            }
            else if (Signer(named) is { } issuer)
            {
                chain.Add(issuer);
            }
            else
            {
                return (chain, IsSignedBy(last, named[0]) is null ? CannotCheck(last) : WrongIssuer);
            }

            List<X509Certificate2> Named(IEnumerable<X509Certificate2> all) =>
                [.. all.Where(c => !IsSelfIssued(c) && !chain.Exists(used => IsSame(used, c)) && c.SubjectName.RawData.AsSpan().SequenceEqual(last.IssuerName.RawData))];

            // One that's valid now goes first: the same key can have an old and a new certificate.
            X509Certificate2? Signer(List<X509Certificate2> candidates) =>
                candidates.OrderByDescending(c => c.NotBefore.ToUniversalTime() <= now && now < c.NotAfter.ToUniversalTime()).FirstOrDefault(c => IsSignedBy(last, c) == true);
        }

        return (chain, null);
    }

    private static bool IsSame(X509Certificate2 one, X509Certificate2 other) => one.RawData.AsSpan().SequenceEqual(other.RawData);

    /// <summary>
    /// Whether <paramref name="issuer"/>'s key made the signature on <paramref name="certificate"/>. Null when HomePort can't check
    /// that kind of signature, which says nothing about the issuer.
    /// </summary>
    internal static bool? IsSignedBy(X509Certificate2 certificate, X509Certificate2 issuer)
    {
        try
        {
            var parts = new AsnReader(certificate.RawData, AsnEncodingRules.DER).ReadSequence();
            var signed = parts.ReadEncodedValue().Span;
            var algorithm = parts.ReadSequence();
            var signature = parts.ReadBitString(out _);
            var (padding, hash) = algorithm.ReadObjectIdentifier() switch
            {
                "1.2.840.113549.1.1.11" => (RSASignaturePadding.Pkcs1, HashAlgorithmName.SHA256),
                "1.2.840.113549.1.1.12" => (RSASignaturePadding.Pkcs1, HashAlgorithmName.SHA384),
                "1.2.840.113549.1.1.13" => (RSASignaturePadding.Pkcs1, HashAlgorithmName.SHA512),
                PssOid => (RSASignaturePadding.Pss, PssHashOf(algorithm)),
                "1.2.840.10045.4.3.2" => (null, HashAlgorithmName.SHA256),
                "1.2.840.10045.4.3.3" => (null, HashAlgorithmName.SHA384),
                "1.2.840.10045.4.3.4" => (null, HashAlgorithmName.SHA512),
                _ => default((RSASignaturePadding? Padding, HashAlgorithmName Hash)),
            };
            if (hash.Name is null)
            {
                return null;
            }

            if (padding is null)
            {
                using var ecdsa = issuer.GetECDsaPublicKey();
                return ecdsa is not null && ecdsa.VerifyData(signed, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
            }

            // A key can be marked as for RSA-PSS only.
            if (issuer.PublicKey.Oid.Value is not (RsaOid or PssOid) || (issuer.PublicKey.Oid.Value == PssOid && padding != RSASignaturePadding.Pss))
            {
                return false;
            }

            using var rsa = RSA.Create();
            rsa.ImportRSAPublicKey(issuer.PublicKey.EncodedKeyValue.RawData, out _);
            return rsa.KeySize <= MaxRsaBits && rsa.VerifyData(signed, signature, hash, padding);
        }
        catch (Exception exception) when (IsBadInput(exception))
        {
            return false;
        }
    }

    // The hash of an RSA-PSS signature (RFC 4055), or none when its settings aren't the ones .NET can check: the same hash for
    // the mask, and a salt as long as the hash. Left out, they mean SHA-1.
    private static HashAlgorithmName PssHashOf(AsnReader algorithm)
    {
        if (!algorithm.HasData)
        {
            return default;
        }

        var settings = algorithm.ReadSequence();
        string? hash = null, mask = null;
        var (salt, trailer) = (20, 1);
        while (settings.HasData)
        {
            var tag = settings.PeekTag();
            var value = settings.ReadSequence(tag);
            switch (tag.TagValue)
            {
                case 0:
                    hash = value.ReadSequence().ReadObjectIdentifier();
                    break;
                case 1:
                    var function = value.ReadSequence();
                    mask = function.ReadObjectIdentifier() == "1.2.840.113549.1.1.8" ? function.ReadSequence().ReadObjectIdentifier() : null;
                    break;
                case 2:
                    salt = value.TryReadInt32(out var length) ? length : -1;
                    break;
                default:
                    trailer = value.TryReadInt32(out var field) ? field : -1;
                    break;
            }
        }

        return (hash == mask && trailer == 1 ? hash : null, salt) switch
        {
            ("2.16.840.1.101.3.4.2.1", 32) => HashAlgorithmName.SHA256,
            ("2.16.840.1.101.3.4.2.2", 48) => HashAlgorithmName.SHA384,
            ("2.16.840.1.101.3.4.2.3", 64) => HashAlgorithmName.SHA512,
            _ => default,
        };
    }

    private static string CannotCheck(X509Certificate2 certificate)
    {
        var kind = certificate.SignatureAlgorithm.Value switch
        {
            PssOid => "RSA-PSS with unusual settings",
            "1.3.101.112" => "Ed25519",
            "1.3.101.113" => "Ed448",
            "1.2.840.113549.1.1.5" or "1.2.840.10045.4.1" => "SHA-1",
            var other => other,
        };
        return $"HomePort can't check the signature on one of those certificates, because it's a kind it doesn't know ({kind}). " +
            "Ask the authority for a certificate signed with RSA or ECDSA and SHA-256, SHA-384 or SHA-512.";
    }

    private static bool IsSelfIssued(X509Certificate2 certificate) =>
        certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

    /// <summary>
    /// Whether a stored chain would still be taken today: nothing in it has expired, and one that led to an authority HomePort
    /// trusts still does.
    /// </summary>
    /// <param name="trust">As judged when it was added (<see cref="CertificateVersion.Trust"/>).</param>
    /// <param name="roots">Only these authorities; null for this system's own list.</param>
    public static bool StillPasses(IReadOnlyList<byte[]> stored, string trust, X509Certificate2Collection? roots, DateTime now)
    {
        var chain = stored.Select(one => X509CertificateLoader.LoadCertificate(one)).ToList();
        try
        {
            return chain.Count > 0 && chain.TrueForAll(one => one.NotBefore.ToUniversalTime() <= now && now < one.NotAfter.ToUniversalTime()) &&
                   (trust != CertificateTrust.Public || TrustOf(chain[0], chain.Skip(1), roots) == CertificateTrust.Public);
        }
        finally
        {
            chain.ForEach(one => one.Dispose());
        }
    }

    // Against this system's own list of authorities, without fetching anything. A missing intermediate counts as not trusted,
    // which is how a browser may see it too, also when this system happens to know the missing one.
    private static string TrustOf(X509Certificate2 leaf, IEnumerable<X509Certificate2> intermediates, X509Certificate2Collection? roots = null)
    {
        if (IsSelfIssued(leaf))
        {
            return CertificateTrust.SelfSigned;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CustomCertificateAuthority.ServerAuthenticationOid));
        var sent = intermediates.ToArray();
        chain.ChainPolicy.ExtraStore.AddRange(sent);
        if (roots is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        }

        try
        {
            // All but the first (the certificate) and the last (the authority's root) must be in the upload.
            return chain.Build(leaf) && chain.ChainElements.Skip(1).SkipLast(1).All(element => sent.Any(one => IsSame(one, element.Certificate)))
                ? CertificateTrust.Public
                : CertificateTrust.Private;
        }
        finally
        {
            foreach (var element in chain.ChainElements)
            {
                element.Certificate.Dispose();
            }
        }
    }

    private static List<string> NamesOf(X509Certificate2 certificate) =>
        [.. certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(names => names.EnumerateDnsNames())
            .Select(CertificateNames.Normalize).OfType<string>().Distinct(StringComparer.Ordinal).Take(MaxNames + 1)];

    // Anything NamesOf leaves out: an IP or email address, or a host name that isn't a valid one.
    private static bool HasOtherNames(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            var entries = new AsnReader(extension.RawData, AsnEncodingRules.BER).ReadSequence();
            while (entries.HasData)
            {
                if (!entries.PeekTag().HasSameClassAndValue(DnsName))
                {
                    return true;
                }

                entries.ReadEncodedValue();
            }

            if (extension.EnumerateDnsNames().Any(name => CertificateNames.Normalize(name) is null))
            {
                return true;
            }
        }

        return false;
    }

    // Null for a key browsers don't accept.
    private static string? KeyTypeOf(X509Certificate2 certificate)
    {
        switch (certificate.PublicKey.Oid.Value)
        {
            case RsaOid:
                using (var rsa = certificate.GetRSAPublicKey())
                {
                    return rsa?.KeySize is >= MinRsaBits and <= MaxRsaBits and var bits ? string.Create(CultureInfo.InvariantCulture, $"RSA {bits}") : null;
                }

            case EcOid:
                // A curve that's missing, or spelled out number by number instead of named, isn't one of these.
                if (certificate.PublicKey.EncodedParameters?.RawData is not { } parameters)
                {
                    return null;
                }

                var curve = new AsnReader(parameters, AsnEncodingRules.BER);
                return curve.PeekTag() == Asn1Tag.ObjectIdentifier && Curves.TryGetValue(curve.ReadObjectIdentifier(), out var name) ? $"ECDSA {name}" : null;
            default:
                return null;
        }
    }

    private static string Printable(string? text)
    {
        var value = string.IsNullOrWhiteSpace(text) ? "Unknown" : text.Trim();
        value = AdminCall.IsPrintable(value) ? value : new string([.. value.Select(c => char.IsAscii(c) && !char.IsControl(c) ? c : '?')]);
        return value.Length > 100 ? value[..99] + "…" : value;
    }

    private static string Day(DateTime time) => time.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>What was found so far. Holds the key until <see cref="TakeKey"/>, and wipes it otherwise.</summary>
    private sealed class Found : IDisposable
    {
        public List<X509Certificate2> Certificates { get; } = [];

        /// <summary>Intermediates HomePort has already, for what the upload doesn't have.</summary>
        public List<X509Certificate2> Stored { get; } = [];

        public byte[]? Key { get; private set; }

        private byte[]? _opened;

        /// <summary>
        /// Whether to do the work of opening <paramref name="locked"/>: only for the first thing with a passphrase in an
        /// upload. <paramref name="again"/> is true for a copy of that one (the key in both files), which is fine to skip.
        /// </summary>
        public bool Opens(byte[] locked, out bool again)
        {
            again = _opened is not null && _opened.AsSpan().SequenceEqual(locked);
            if (_opened is not null)
            {
                return false;
            }

            _opened = [.. locked];
            return true;
        }

        public string? AddCertificate(byte[] der)
        {
            if (Certificates.Exists(c => c.RawData.AsSpan().SequenceEqual(der)))
            {
                return null;
            }

            if (Certificates.Count == MaxCertificates)
            {
                return $"That's more than {MaxCertificates} certificates. Upload one certificate with only the intermediates it needs.";
            }

            Certificates.Add(X509CertificateLoader.LoadCertificate(der));
            return null;
        }

        public void AddStored(IEnumerable<byte[]> intermediates) => Stored.AddRange(intermediates.Select(der => X509CertificateLoader.LoadCertificate(der)));

        /// <summary>The caller has <paramref name="chain"/> from here on; the rest goes with this.</summary>
        public void Release(List<X509Certificate2> chain)
        {
            Certificates.RemoveAll(c => chain.Exists(used => ReferenceEquals(used, c)));
            Stored.RemoveAll(c => chain.Exists(used => ReferenceEquals(used, c)));
        }

        public string? AddKey(byte[] pkcs8)
        {
            if (Key is null)
            {
                Key = pkcs8;
                return null;
            }

            var same = CryptographicOperations.FixedTimeEquals(Key, pkcs8);
            CryptographicOperations.ZeroMemory(pkcs8);
            return same ? null : "There's more than one private key. Upload one certificate with its own key.";
        }

        public byte[]? TakeKey()
        {
            var key = Key;
            Key = null;
            return key;
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Key);
            Certificates.ForEach(certificate => certificate.Dispose());
            Stored.ForEach(certificate => certificate.Dispose());
        }
    }
}
