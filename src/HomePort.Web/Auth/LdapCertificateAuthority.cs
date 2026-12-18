using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Integrations;

namespace HomePort.Web.Auth;

/// <summary>
/// The CA certificate(s) an admin uploaded for the LDAP / Active Directory connection, stored as
/// <c>&lt;DataPath&gt;/certs/ldap-ca.pem</c>. While one is uploaded, the directory's certificate must chain to it (and
/// only to it) and match the server's host name. It is separate from the homepage's custom CA, which skips the host
/// name check and must never be trusted for sign-in.
/// <para>
/// How it's applied depends on the platform (see <see cref="LdapGateway"/>): on Windows a managed check
/// (<see cref="IsTrusted"/>) answers the LDAP library's certificate callback. On Linux that callback isn't available,
/// so OpenLDAP itself checks against <see cref="TrustDirectory"/>: a folder holding only these certificates, one per file,
/// named by their OpenSSL subject hash, which both of libldap's TLS backends read (GnuTLS loads every file in it,
/// OpenSSL looks the issuer up by that hash).
/// </para>
/// </summary>
internal sealed class LdapCertificateAuthority(string certsDirectory)
{
    public const string FileName = "ldap-ca.pem";

    private readonly Lock _lock = new();
    private (DateTime Written, long Length, X509Certificate2Collection Certificates, string? Directory)? _cached;

    /// <summary>Where the uploaded CA lives.</summary>
    public string FilePath => Path.Combine(certsDirectory, FileName);

    /// <summary>Generated per CA content; never edit it, it's rebuilt from <see cref="FilePath"/>.</summary>
    private string TrustRoot => Path.Combine(certsDirectory, "ldap-ca.d");

    public bool IsUploaded => Load() is { Count: > 0 };

    /// <summary>A CA file exists but holds no usable certificate (edited by hand?): LDAP over TLS then refuses to connect.</summary>
    public bool IsUnreadable => File.Exists(FilePath) && Current() is null;

    /// <summary>The uploaded certificates (empty when there are none).</summary>
    public X509Certificate2Collection Load() => Current()?.Certificates ?? [];

    /// <summary>
    /// A folder with only the uploaded certificates, for OpenLDAP's <c>LDAP_OPT_X_TLS_CACERTDIR</c>; null when nothing
    /// is uploaded. Each CA content gets its own folder, written completely before it is used, so a connection never
    /// sees a half-written one.
    /// </summary>
    public string? TrustDirectory() => Current(withDirectory: true)?.Directory;

    /// <summary>
    /// Stores an upload (PEM or DER, at most <see cref="CustomCertificateAuthority.MaxFileBytes"/>, certificates only, no
    /// private key) as PEM: written to a temporary file and moved over the old one, so it's never read half-written and
    /// a failed write keeps the previous CA. Returns an error message for an unusable upload, otherwise null.
    /// </summary>
    public async Task<string?> SaveAsync(byte[] upload, CancellationToken cancellationToken)
    {
        if (CustomCertificateAuthority.Parse(upload) is not { } certificates)
        {
            return "Upload a CA certificate (PEM or DER, at most 64 KB) without a private key.";
        }

        Directory.CreateDirectory(certsDirectory);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, CustomCertificateAuthority.ToPem(certificates), cancellationToken);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        Forget();
        return null;
    }

    public void Remove()
    {
        File.Delete(FilePath);
        Forget();
    }

    /// <summary>
    /// The managed check (Windows): <paramref name="certificate"/> chains to one of <paramref name="roots"/> only, is valid
    /// now, allows TLS server authentication, and its subject alternative names (or common name) match
    /// <paramref name="host"/>.
    /// </summary>
    public static bool IsTrusted(X509Certificate2 certificate, X509Certificate2Collection roots, string host)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(roots);
        if (roots.Count == 0 || string.IsNullOrWhiteSpace(host) || !CustomCertificateAuthority.ValidateChain(certificate, roots))
        {
            return false;
        }

        try
        {
            return certificate.MatchesHostname(host.Trim().TrimEnd('.'), allowWildcards: true, allowCommonName: true);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// OpenSSL's subject name hash (<c>openssl x509 -subject_hash</c>), the file name OpenSSL-based libldap looks a CA up
    /// by: the first four bytes of the SHA-1 of the name's canonical encoding, as a little-endian number in hex.
    /// </summary>
    public static string SubjectHash(X500DistinguishedName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        // A file name OpenSSL computes this way, not a security check.
#pragma warning disable CA5350
        var digest = SHA1.HashData(CanonicalName(name.RawData));
#pragma warning restore CA5350
        var value = digest[0] | ((uint)digest[1] << 8) | ((uint)digest[2] << 16) | ((uint)digest[3] << 24);
        return value.ToString("x8", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// OpenSSL's canonical name encoding: each RDN's SET re-encoded (without the outer SEQUENCE), with string values
    /// converted to UTF8String, trimmed, inner whitespace runs collapsed to one space and ASCII letters lowercased.
    /// </summary>
    internal static byte[] CanonicalName(ReadOnlyMemory<byte> der)
    {
        var output = new AsnWriter(AsnEncodingRules.DER);
        var name = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
        while (name.HasData)
        {
            var rdn = name.ReadSetOf();
            using (output.PushSetOf())
            {
                while (rdn.HasData)
                {
                    var attribute = rdn.ReadSequence();
                    using (output.PushSequence())
                    {
                        output.WriteObjectIdentifier(attribute.ReadObjectIdentifier());
                        var tag = attribute.PeekTag();
                        var value = attribute.ReadEncodedValue();
                        if (CanonicalText(tag, value) is { } text)
                        {
                            output.WriteCharacterString(UniversalTagNumber.UTF8String, text);
                        }
                        else
                        {
                            output.WriteEncodedValue(value.Span);
                        }
                    }
                }
            }
        }

        return output.Encode();
    }

    private static string? CanonicalText(Asn1Tag tag, ReadOnlyMemory<byte> encoded)
    {
        if (tag.TagClass != TagClass.Universal || tag.IsConstructed)
        {
            return null;
        }

        var reader = new AsnReader(encoded, AsnEncodingRules.BER);
        string text;
        switch ((UniversalTagNumber)tag.TagValue)
        {
            case UniversalTagNumber.UTF8String:
            case UniversalTagNumber.BMPString:
            case UniversalTagNumber.UniversalString:
            case UniversalTagNumber.PrintableString:
            case UniversalTagNumber.IA5String:
            case UniversalTagNumber.VisibleString:
                text = reader.ReadCharacterString((UniversalTagNumber)tag.TagValue);
                break;
            case UniversalTagNumber.T61String:
                // OpenSSL reads T61String bytes as Latin-1.
                text = Encoding.Latin1.GetString(reader.ReadOctetString(new Asn1Tag(UniversalTagNumber.T61String)));
                break;
            default:
                return null;
        }

        var builder = new StringBuilder(text.Length);
        var span = text.AsSpan().Trim(" \t\n\v\f\r");
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
            {
                builder.Append(' ');
                while (i + 1 < span.Length && span[i + 1] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r')
                {
                    i++;
                }
            }
            else
            {
                builder.Append(char.IsAsciiLetterUpper(c) ? (char)(c | 0x20) : c);
            }
        }

        return builder.ToString();
    }

    private void Forget()
    {
        lock (_lock)
        {
            _cached = null;
        }
    }

    private (X509Certificate2Collection Certificates, string? Directory)? Current(bool withDirectory = false)
    {
        lock (_lock)
        {
            try
            {
                var file = new FileInfo(FilePath);
                if (!file.Exists)
                {
                    _cached = null;
                    return null;
                }

                if (_cached is not { } cached || cached.Written != file.LastWriteTimeUtc || cached.Length != file.Length)
                {
                    // Unreadable content trusts nothing (see IsUnreadable) rather than falling back to something weaker.
                    var bytes = File.ReadAllBytes(file.FullName);
                    cached = (file.LastWriteTimeUtc, file.Length, CustomCertificateAuthority.Parse(bytes) ?? [], null);
                    _cached = cached;
                }

                if (cached.Certificates.Count == 0)
                {
                    return null;
                }

                if (withDirectory && cached.Directory is null)
                {
                    cached = cached with { Directory = WriteTrustDirectory(cached.Certificates) };
                    _cached = cached;
                }

                return (cached.Certificates, cached.Directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private string WriteTrustDirectory(X509Certificate2Collection certificates)
    {
        var content = certificates.SelectMany(certificate => certificate.RawData).ToArray();
        var target = Path.Combine(TrustRoot, Convert.ToHexStringLower(SHA256.HashData(content))[..16]);
        if (!Directory.Exists(target))
        {
            var temporary = Path.Combine(TrustRoot, $".{Guid.NewGuid():N}.tmp");
            Directory.CreateDirectory(temporary);
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var certificate in certificates)
            {
                var hash = SubjectHash(certificate.SubjectName);
                var index = used[hash] = used.GetValueOrDefault(hash, -1) + 1;
                File.WriteAllText(Path.Combine(temporary, $"{hash}.{index.ToString(CultureInfo.InvariantCulture)}"), certificate.ExportCertificatePem() + "\n");
            }

            try
            {
                Directory.Move(temporary, target);
            }
            catch (IOException) when (Directory.Exists(target))
            {
                // Another process built the same one first.
                Directory.Delete(temporary, recursive: true);
            }
        }

        // Folders of earlier uploads are no longer used.
        foreach (var old in Directory.EnumerateDirectories(TrustRoot).Where(path => !string.Equals(path, target, StringComparison.Ordinal)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort; tried again after the next upload.
            }
        }

        return target;
    }
}
