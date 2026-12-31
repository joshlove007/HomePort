using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Web.Backups;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Certificates;

/// <summary>
/// The private keys of HomePort's certificates and their public chains, in <c>&lt;DataPath&gt;/tls/</c> (mode 700, files
/// 600): <c>&lt;file&gt;.key</c>, encrypted with the Data Protection keys, and <c>&lt;file&gt;.pem</c>, the certificate and
/// its intermediates. The names are random and made here, never from what anyone typed; one read from the database is
/// checked before it's part of a path (<see cref="IsFileName"/>), since a restored database may hold anything.
/// <para>
/// The folder isn't in HomePort's backups or exports (docs/backup.md), and nothing outside this folder of code gets a key
/// from it. Never log or show an exception's text from here with more than its type.
/// </para>
/// </summary>
internal sealed class CertificateFiles(HomePortOptions options, IDataProtectionProvider protection)
{
    public const string FolderName = "tls";
    public const string Purpose = "HomePort.Tls.PrivateKey";
    private const string KeySuffix = ".key";
    private const string ChainSuffix = ".pem";
    private const string TemporaryPrefix = ".new-";
    private const string AsidePrefix = "aside-";
    private const string ProbePrefix = "probe-";
    private const string AsideDate = "yyyy-MM-dd";

    /// <summary>In such a folder: the days HomePort ran since, one per line.</summary>
    private const string DaysFile = "days";

    public string Folder => Path.Combine(options.ResolvedDataPath, FolderName);

    public static string NewName() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Whether <paramref name="name"/> is one <see cref="NewName"/> could have made.</summary>
    public static bool IsFileName(string? name) => name is { Length: 32 } && name.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    public void SaveKey(string name, byte[] pkcs8) => Write(PathOf(name, KeySuffix), ProtectorOf(name).Protect(pkcs8));

    public void SaveChain(string name, IEnumerable<X509Certificate2> chain) =>
        Write(PathOf(name, ChainSuffix), Encoding.ASCII.GetBytes(string.Join('\n', chain.Select(c => c.ExportCertificatePem())) + "\n"));

    /// <summary>The key as PKCS#8, which the caller wipes; null when it isn't here or can't be decrypted (another machine's, or damaged).</summary>
    public byte[]? ReadKey(string name)
    {
        if (!IsFileName(name))
        {
            return null;
        }

        try
        {
            return ProtectorOf(name).Unprotect(File.ReadAllBytes(PathOf(name, KeySuffix)));
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The certificate and its intermediates as DER, the certificate first; empty when they can't be read.</summary>
    public IReadOnlyList<byte[]> ReadChain(string name)
    {
        var chain = new X509Certificate2Collection();
        try
        {
            chain.ImportFromPem(File.ReadAllText(PathOf(name, ChainSuffix)));
            return [.. chain.Select(certificate => certificate.RawData)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException || CertificateReader.IsBadInput(exception))
        {
            return [];
        }
        finally
        {
            foreach (var certificate in chain)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// What the stored certificate really says, or null when HomePort can't serve it: a file is missing or damaged, the key
    /// isn't its own, or it isn't the certificate that was added (<see cref="CertificateVersion.Fingerprint"/>).
    /// </summary>
    public CertificateVersion? Check(CertificateVersion version)
    {
        if (ReadKey(version.File) is not { } key)
        {
            return null;
        }

        var chain = new X509Certificate2Collection();
        try
        {
            chain.ImportFromPem(File.ReadAllText(PathOf(version.File, ChainSuffix)));
            if (chain.Count == 0 || !CertificateReader.IsKeyOf(key, chain[0]))
            {
                return null;
            }

            var facts = CertificateReader.FactsOf(chain[0]);
            (facts.File, facts.Trust) = (version.File, version.Trust);
            return facts.Fingerprint == version.Fingerprint ? facts : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException || CertificateReader.IsBadInput(exception))
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var certificate in chain)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// The stored certificate with its key, ready to answer on https, or null in the cases of <see cref="Check"/>. The only way
    /// a key leaves this folder of code, and only inside the TLS context.
    /// </summary>
    public ServedCertificate? Open(CertificateVersion version)
    {
        if (Check(version) is not { } facts || ReadKey(version.File) is not { } key)
        {
            return null;
        }

        // Handed over to the context, so they aren't disposed here.
        var chain = new X509Certificate2Collection();
        try
        {
            chain.ImportFromPem(File.ReadAllText(PathOf(version.File, ChainSuffix)));
            using var own = chain[0];
            chain.RemoveAt(0);
            using var rsa = own.GetRSAPublicKey() is null ? null : RSA.Create();
            using var ecdsa = rsa is null ? ECDsa.Create() : null;
            rsa?.ImportPkcs8PrivateKey(key, out _);
            ecdsa?.ImportPkcs8PrivateKey(key, out _);
            using var complete = rsa is not null ? own.CopyWithPrivateKey(rsa) : own.CopyWithPrivateKey(ecdsa!);
            return new ServedCertificate(facts, ServedCertificate.ContextOf(complete, chain));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException || CertificateReader.IsBadInput(exception))
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Deletes a key and its chain; false when a file is still there.</summary>
    public bool Delete(string name)
    {
        if (!IsFileName(name))
        {
            return true;
        }

        // The key first: it's the one that matters if the second delete fails.
        string[] paths = [PathOf(name, KeySuffix), PathOf(name, ChainSuffix)];
        foreach (var path in paths)
        {
            BackupFolders.TryDelete(path);
        }

        return !paths.Any(File.Exists);
    }

    /// <summary>The names that have a file here.</summary>
    public IReadOnlySet<string> List() =>
        Directory.Exists(Folder)
            ? Directory.EnumerateFiles(Folder).Select(Path.GetFileNameWithoutExtension).Where(IsFileName).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>();

    /// <summary>Whether there's a certificate for the key: a signing request's file has one from the moment it's answered.</summary>
    public bool HasChain(string name) => IsFileName(name) && File.Exists(PathOf(name, ChainSuffix));

    /// <summary>
    /// Moves a key and its chain to a folder with today's date (<c>tls/aside-2026-12-31/</c>), where nothing uses them but
    /// <see cref="BringBack"/> finds them. Throws when a file can't be moved.
    /// </summary>
    public bool SetAside(string name, DateTime now)
    {
        var folder = PrivateDirectory.Ensure(Path.Combine(Folder, AsidePrefix + now.ToString(AsideDate, CultureInfo.InvariantCulture))).FullName;
        foreach (var path in new[] { PathOf(name, KeySuffix), PathOf(name, ChainSuffix) }.Where(File.Exists))
        {
            File.Move(path, Path.Combine(folder, Path.GetFileName(path)), overwrite: true);
        }

        // Its days count from the last key that came in.
        File.Delete(Path.Combine(folder, DaysFile));
        return true;
    }

    /// <summary>Moves back what <see cref="SetAside"/> moved, for a key that's needed again. True when something came back.</summary>
    public bool BringBack(string name)
    {
        var moved = false;
        if (IsFileName(name))
        {
            foreach (var path in new[] { PathOf(name, KeySuffix), PathOf(name, ChainSuffix) }.Where(path => !File.Exists(path)))
            {
                if (AsideFolders().Select(aside => Path.Combine(aside.Path, Path.GetFileName(path))).FirstOrDefault(File.Exists) is { } from)
                {
                    File.Move(from, path);
                    moved = true;
                }
            }
        }

        return moved;
    }

    /// <summary>The days something was moved aside, and how many keys are left of each.</summary>
    public IReadOnlyList<KeysAside> Aside() =>
        [.. AsideFolders().Select(aside => new KeysAside(aside.Day, Directory.EnumerateFiles(aside.Path, "*" + KeySuffix).Count(), DaysOf(aside.Path).Count)).Where(aside => aside.Count > 0)];

    /// <summary>
    /// Notes today in every folder with keys moved aside, and deletes one that has seen <paramref name="days"/> days since the
    /// day it was filled. Counted, not worked out from dates: nothing else has these keys, and a clock that's wrong once,
    /// either way, must not cost more than one day.
    /// </summary>
    public void AgeAside(DateTime now, int days)
    {
        var today = now.ToString(AsideDate, CultureInfo.InvariantCulture);
        foreach (var aside in AsideFolders())
        {
            var seen = DaysOf(aside.Path);
            if (seen.Contains(today))
            {
                continue;
            }

            // The day it was filled is the first line.
            if (seen.Count >= days)
            {
                BackupFolders.TryDelete(aside.Path);
                continue;
            }

            Write(Path.Combine(aside.Path, DaysFile), System.Text.Encoding.ASCII.GetBytes(string.Join('\n', seen.Append(today))));
        }
    }

    private static List<string> DaysOf(string folder)
    {
        var path = Path.Combine(folder, DaysFile);
        return File.Exists(path) ? [.. File.ReadLines(path).Where(line => line.Length > 0).Distinct(StringComparer.Ordinal)] : [];
    }

    // The latest first.
    private List<(DateOnly Day, string Path)> AsideFolders() =>
        !Directory.Exists(Folder)
            ? []
            : [.. Directory.EnumerateDirectories(Folder, AsidePrefix + "*")
                .Select(path => (IsDay: DateOnly.TryParseExact(Path.GetFileName(path)[AsidePrefix.Length..], AsideDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day), day, path))
                .Where(aside => aside.IsDay).Select(aside => (aside.day, aside.path)).OrderByDescending(aside => aside.day)];

    /// <summary>Whether a key could be kept here now, by writing something and deleting it again.</summary>
    /// <remarks>Several may ask at once, so each has a file of its own, which <see cref="DeleteHalfWritten"/> leaves alone.</remarks>
    public bool CanWrite()
    {
        try
        {
            PrivateDirectory.Ensure(Folder);
            var probe = Path.Combine(Folder, ProbePrefix + NewName());
            try
            {
                using var stream = BackupFolders.CreatePrivate(probe);
                stream.Write([0]);
                stream.Flush(flushToDisk: true);
            }
            finally
            {
                BackupFolders.TryDelete(probe);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes half-written files a crash left. Only while no change is running (inside a write transaction).</summary>
    public void DeleteHalfWritten()
    {
        if (Directory.Exists(Folder))
        {
            var oldProbes = Directory.EnumerateFiles(Folder, ProbePrefix + "*").Where(path => DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(1));
            foreach (var path in Directory.EnumerateFiles(Folder, TemporaryPrefix + "*").Concat(oldProbes))
            {
                BackupFolders.TryDelete(path);
            }
        }
    }

    // Each key has its own purpose, so one file's content can't stand in for another's.
    private IDataProtector ProtectorOf(string name) => protection.CreateProtector(Purpose, name);

    private string PathOf(string name, string suffix) =>
        IsFileName(name) ? Path.Combine(Folder, name + suffix) : throw new ArgumentException("Not a certificate file name.", nameof(name));

    // On disk in full (flushed) before it gets its name, so a crash leaves the old file or the new one, never half of one.
    private void Write(string path, byte[] content)
    {
        PrivateDirectory.Ensure(Folder);
        var temporary = Path.Combine(Folder, TemporaryPrefix + NewName());
        try
        {
            using (var stream = BackupFolders.CreatePrivate(temporary))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            BackupFolders.TryDelete(temporary);
        }
    }
}

/// <summary>Keys no certificate knew, moved aside on <paramref name="Day"/> (<see cref="CertificateHousekeeping"/>).</summary>
/// <param name="Seen">On how many days HomePort ran since, that day included.</param>
internal sealed record KeysAside(DateOnly Day, int Count, int Seen);
