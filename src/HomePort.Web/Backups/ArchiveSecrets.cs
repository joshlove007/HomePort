using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>
/// What HomePort keeps protected at rest with Data Protection: the <c>Secrets</c> table (<see cref="SecretStore.Purpose"/>)
/// and the Entra certificate file in <c>keys/</c> (<see cref="EntraCertificate.Purpose"/>). Everything else it protects
/// (cookies, pending sign-ins, short-lived links) lives minutes and isn't restored. A restore reads each value with the
/// live key ring or, failing that, the archive's own (<see cref="ArchiveKeyRing"/>), and writes it again protected with
/// the live ring, so the archive's keys are never needed again. Values neither can read are named, never shown.
/// </summary>
internal static class ArchiveSecrets
{
    /// <summary>How many stored secrets there are, how many can be read, and the names of those that can't.</summary>
    public sealed record Result(int Total, int Readable, IReadOnlyList<string> Unreadable);

    /// <summary>
    /// Checks every stored secret in the database at <paramref name="databasePath"/> (not open anywhere else) and, with
    /// <paramref name="rewrite"/>, re-protects with <paramref name="live"/> the ones only <paramref name="archive"/> reads.
    /// </summary>
    public static Result Secrets(string databasePath, IDataProtectionProvider? archive, IDataProtectionProvider live, bool rewrite)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Secrets' COLLATE NOCASE";
            if (Convert.ToInt64(exists.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
            {
                return new Result(0, 0, []);
            }
        }

        var rows = new List<(string Name, string Value)>();
        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Name, ProtectedValue FROM \"Secrets\" ORDER BY Name";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var liveProtector = live.CreateProtector(SecretStore.Purpose);
        var archiveProtector = archive?.CreateProtector(SecretStore.Purpose);
        var unreadable = new List<string>();
        using var transaction = connection.BeginTransaction();
        foreach (var (name, value) in rows)
        {
            if (TryUnprotect(liveProtector, value) is not null)
            {
                continue;
            }

            if (archiveProtector is null || TryUnprotect(archiveProtector, value) is not { } plaintext)
            {
                unreadable.Add(name);
                continue;
            }

            if (rewrite)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE \"Secrets\" SET ProtectedValue = $value WHERE Name = $name";
                update.Parameters.AddWithValue("$value", liveProtector.Protect(plaintext));
                update.Parameters.AddWithValue("$name", name);
                update.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        return new Result(rows.Count, rows.Count - unreadable.Count, unreadable);
    }

    /// <summary>
    /// The most an archive's protected Entra certificate may be. HomePort's own is a few KB (RSA 3072 in PKCS#12); the
    /// cap keeps a planted one from making the server allocate up to the whole unpack limit.
    /// </summary>
    public const int MaxCertificateBytes = 64 * 1024;

    /// <summary>
    /// Installs the archive's Entra certificate (<paramref name="archiveFile"/>) as <paramref name="liveFile"/>, protected
    /// with the live ring, moving the current one to <paramref name="previous"/>. Null when the archive has none, false
    /// when it can't be read or isn't a usable certificate (the current one stays), true when it was installed. With
    /// <paramref name="install"/> off it only checks.
    /// </summary>
    public static bool? Certificate(
        string archiveFile, string liveFile, string previous, IDataProtectionProvider? archive, IDataProtectionProvider live, bool install)
    {
        if (!File.Exists(archiveFile))
        {
            return null;
        }

        if (new FileInfo(archiveFile).Length > MaxCertificateBytes)
        {
            return false;
        }

        var stored = File.ReadAllBytes(archiveFile);
        var plaintext = TryUnprotect(live.CreateProtector(EntraCertificate.Purpose), stored)
            ?? (archive is null ? null : TryUnprotect(archive.CreateProtector(EntraCertificate.Purpose), stored));
        if (plaintext is null)
        {
            return false;
        }

        try
        {
            if (!IsUsableCertificate(plaintext))
            {
                return false;
            }

            if (!install)
            {
                return true;
            }

            var protectedBytes = live.CreateProtector(EntraCertificate.Purpose).Protect(plaintext);
            var aside = Path.Combine(Hosting.PrivateDirectory.Ensure(Path.Combine(previous, "keys")).FullName, Path.GetFileName(liveFile));
            if (File.Exists(liveFile) && !File.Exists(aside))
            {
                File.Move(liveFile, aside);
            }

            var temporary = Path.Combine(Path.GetDirectoryName(liveFile)!, $".{Guid.NewGuid():N}.tmp");
            using (var file = BackupFolders.CreatePrivate(temporary))
            {
                file.Write(protectedBytes);
            }

            File.Move(temporary, liveFile, overwrite: true);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    // What EntraCertificate needs to sign in: a PKCS#12 file it can load, with an RSA private key.
    private static bool IsUsableCertificate(byte[] pfx)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
            using var key = certificate.GetRSAPrivateKey();
            return key is not null;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>"a, b, c" or "a, b, c and 4 more", for messages that name values without showing them.</summary>
    public static string Names(IReadOnlyList<string> names) =>
        names.Count <= 10 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(10))} and {names.Count - 10} more";

    private static string? TryUnprotect(IDataProtector protector, string value)
    {
        try
        {
            return protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[]? TryUnprotect(IDataProtector protector, byte[] value)
    {
        try
        {
            return protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
