using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Web.Backups;

/// <summary>What an archive holds, shown before anything is restored.</summary>
internal sealed record RestorePreview(
    DateTime Created,
    string HomePortVersion,
    string? Migration,
    SchemaAge Age,
    int PendingMigrations,
    bool IncludesKeyRing,
    IReadOnlyDictionary<string, long> Counts,
    int Images,
    int Certificates)
{
    public bool CanRestore => Age is SchemaAge.Same or SchemaAge.Older;
}

/// <summary>How the restore rehearsal went. <see cref="Problems"/> stop the restore; <see cref="Notes"/> are worth knowing.</summary>
internal sealed record RehearsalReport(
    IReadOnlyList<string> Problems, IReadOnlyList<string> Notes, int MigrationsApplied, int SecretsReadable, int SecretsTotal)
{
    public bool Passed => Problems.Count == 0;
}

/// <summary>The first two steps of a restore: open and preview an archive, then rehearse restoring it (docs/backup.md).</summary>
internal static class RestoreChecks
{
    /// <summary>
    /// Decrypts and checks the uploaded archive into <see cref="RestoreUpload.ExtractedPath"/> and reads what it holds.
    /// An archive from a newer HomePort is previewed but its files are deleted at once, since it can't be restored.
    /// </summary>
    public static async Task<RestorePreview> OpenAsync(RestoreUpload upload, string passphrase, IReadOnlyCollection<string> knownMigrations, CancellationToken cancellationToken)
    {
        upload.Reset();
        try
        {
            PrivateDirectory.Ensure(upload.ExtractedPath);
            BackupManifest manifest;
            await using (var input = File.OpenRead(upload.ArchivePath))
            {
                manifest = await BackupArchive.ExtractAsync(input, passphrase, upload.ExtractedPath, cancellationToken);
            }

            DatabaseFacts facts;
            try
            {
                facts = DatabaseFacts.Read(DatabaseIn(upload));
            }
            catch (SqliteException)
            {
                throw new BackupArchiveException("The database in the archive can't be read.");
            }

            var (age, pending) = facts.Compare(knownMigrations);
            var preview = new RestorePreview(
                manifest.Created,
                manifest.HomePortVersion,
                facts.Latest,
                age,
                pending,
                manifest.IncludesKeyRing,
                facts.Counts,
                manifest.Files.Count(f => f.Path.StartsWith("images/", StringComparison.Ordinal)),
                manifest.Files.Count(f => f.Path.StartsWith("certs/", StringComparison.Ordinal)));
            if (!preview.CanRestore)
            {
                BackupFolders.TryDelete(upload.ExtractedPath);
            }

            upload.Preview = preview;
            return preview;
        }
        catch
        {
            upload.Reset();
            throw;
        }
    }

    /// <summary>
    /// Restores the archive's database into a throwaway folder, brings it up to date with this install's migrations,
    /// checks it and reads it the way HomePort does, then deletes the folder. Nothing of the live install changes.
    /// </summary>
    public static async Task<RehearsalReport> RehearseAsync(
        RestoreUpload upload, string dataPath, IDataProtectionProvider currentKeys, TimeProvider time, CancellationToken cancellationToken)
    {
        if (upload.Preview is not { CanRestore: true } preview)
        {
            throw new InvalidOperationException("Open an archive that can be restored first.");
        }

        var problems = new List<string>();
        var notes = new List<string>();
        var folder = PrivateDirectory.Ensure(Path.Combine(BackupFolders.Work(dataPath), $"rehearsal-{Guid.NewGuid():N}")).FullName;
        var (readable, total) = (0, 0);
        try
        {
            var path = Path.Combine(folder, DatabaseSetup.DatabaseFileName);
            File.Copy(DatabaseIn(upload), path);
            await using (var db = Open(path))
            {
                if (await MigrateAsync(db, problems, cancellationToken))
                {
                    await CheckIntegrityAsync(db, problems, cancellationToken);
                    await CheckReadableAsync(db, problems, cancellationToken);
                    if (problems.Count == 0)
                    {
                        var keyRing = KeyRing(upload, dataPath, folder, currentKeys, time.GetUtcNow().UtcDateTime, notes);
                        (readable, total) = await CountReadableSecretsAsync(db, keyRing, time, cancellationToken);
                        if (!await db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin && !u.Disabled, cancellationToken))
                        {
                            notes.Add("The archive has no enabled Admin account. Use the admin command to make one after the restore.");
                        }
                    }
                }
            }

            if (total > readable)
            {
                notes.Add(preview.IncludesKeyRing
                    ? $"{total - readable} of {total} stored secrets can't be read even with the key ring in the archive; enter them again after the restore."
                    : $"{total - readable} of {total} stored secrets can't be read with this install's key ring; enter them again after the restore, or use an export that includes the key ring.");
            }

            notes.Add("Everyone signs in again after the restore: sessions, password reset links and sign-in codes aren't restored.");
        }
        finally
        {
            BackupFolders.TryDelete(folder);
        }

        var report = new RehearsalReport(problems, notes, problems.Count == 0 ? preview.PendingMigrations : 0, readable, total);
        upload.Rehearsal = report;
        return report;
    }

    internal static string DatabaseIn(RestoreUpload upload) =>
        Path.Combine(upload.ExtractedPath, BackupArchive.DatabasePath.Replace('/', Path.DirectorySeparatorChar));

    private static HomePortDb Open(string path) => new(new DbContextOptionsBuilder<HomePortDb>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Pooling = false }.ToString())

        // Only the archive's data is on trial here, not this build's model.
        .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning))
        .Options);

    private static async Task<bool> MigrateAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        try
        {
            await db.Database.MigrateAsync(cancellationToken);
            return true;
        }
        catch (SqliteException exception)
        {
            // SQLite's messages name tables and constraints, never values.
            problems.Add($"Bringing the database up to date failed: {exception.Message}");
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
        {
            problems.Add("Bringing the database up to date failed.");
        }

        return false;
    }

    private static async Task CheckIntegrityAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        var integrity = await db.Database.SqlQueryRaw<string>("SELECT integrity_check AS Value FROM pragma_integrity_check").ToListAsync(cancellationToken);
        if (integrity is not ["ok"])
        {
            problems.Add("The database is damaged (SQLite's integrity check failed).");
        }

        var orphans = await db.Database.SqlQueryRaw<string>("SELECT \"table\" AS Value FROM pragma_foreign_key_check").ToListAsync(cancellationToken);
        if (orphans.Count > 0)
        {
            problems.Add($"{orphans.Count} rows point at rows that don't exist ({string.Join(", ", orphans.Distinct(StringComparer.Ordinal))}).");
        }
    }

    // Reads the main tables through HomePort's own model, so a value it can't map shows up here rather than after a restart.
    private static async Task CheckReadableAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        try
        {
            await db.Users.AsNoTracking().ToListAsync(cancellationToken);
            await db.Groups.AsNoTracking().ToListAsync(cancellationToken);
            await db.Categories.AsNoTracking().ToListAsync(cancellationToken);
            await db.Tabs.AsNoTracking().ToListAsync(cancellationToken);
            await db.HomepageItems.AsNoTracking().ToListAsync(cancellationToken);
            await db.GatedApps.AsNoTracking().ToListAsync(cancellationToken);
            await db.ApiTokens.AsNoTracking().ToListAsync(cancellationToken);
            foreach (var section in await db.Settings.AsNoTracking().ToListAsync(cancellationToken))
            {
                try
                {
                    using var _ = JsonDocument.Parse(section.Json);
                }
                catch (JsonException)
                {
                    problems.Add($"The settings section '{section.Name}' isn't valid JSON.");
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidCastException or FormatException or SqliteException)
        {
            problems.Add("HomePort can't read the restored data with its own model.");
        }
    }

    /// <summary>
    /// The key ring the install will have after the restore: this one's keys, plus the archive's when it has them, taken
    /// in by the same rules as the restore (<see cref="KeyRingImport"/>).
    /// </summary>
    private static IDataProtectionProvider KeyRing(
        RestoreUpload upload, string dataPath, string folder, IDataProtectionProvider current, DateTime now, List<string> notes)
    {
        var archived = Path.Combine(upload.ExtractedPath, "keys");
        if (!Directory.Exists(archived))
        {
            return current;
        }

        var merged = PrivateDirectory.Ensure(Path.Combine(folder, "keys")).FullName;
        var own = Path.Combine(dataPath, "keys");
        if (Directory.Exists(own))
        {
            foreach (var key in Directory.EnumerateFiles(own, "key-*.xml"))
            {
                File.Copy(key, Path.Combine(merged, Path.GetFileName(key)));
            }
        }

        KeyRingImport.Merge(archived, merged, upload.Preview!.Created, now, notes);

        return DataProtectionProvider.Create(new DirectoryInfo(merged), builder => builder.SetApplicationName("HomePort").DisableAutomaticKeyGeneration());
    }

    private static async Task<(int Readable, int Total)> CountReadableSecretsAsync(
        HomePortDb db, IDataProtectionProvider keys, TimeProvider time, CancellationToken cancellationToken)
    {
        var names = await db.Secrets.AsNoTracking().Select(s => s.Name).ToListAsync(cancellationToken);
        var store = new SecretStore(db, keys, time, NullLogger<SecretStore>.Instance);
        var readable = 0;
        foreach (var name in names)
        {
            // Only whether it decrypts counts; the value is dropped at once.
            if (await store.GetAsync(name, cancellationToken) is not null)
            {
                readable++;
            }
        }

        return (readable, names.Count);
    }
}
