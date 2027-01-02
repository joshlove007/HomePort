using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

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
    /// <summary>The Local account's name in it, or null when it has none.</summary>
    public string? LocalAccount { get; init; }

    /// <summary>Whether HomePort takes its people from SHIP in it.</summary>
    public bool FollowsShip { get; init; }

    public bool Passed => Problems.Count == 0;
}

/// <summary>The first two steps of a restore: open and preview an archive, then rehearse restoring it (docs/backup.md).</summary>
internal static class RestoreChecks
{
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Decrypts and checks the uploaded archive into <see cref="RestoreUpload.ExtractedPath"/> and reads what it holds.
    /// An archive from a newer HomePort is previewed but its files are deleted at once, since it can't be restored.
    /// </summary>
    public static async Task<RestorePreview> OpenAsync(
        RestoreUpload upload, string passphrase, IReadOnlyCollection<string> knownMigrations, DateTime now, CancellationToken cancellationToken)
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

            // The manifest is the archive author's word; a date in the future is a lie, or a clock far off.
            if (manifest.Created > now + MaxClockSkew)
            {
                throw new BackupArchiveException("The archive says it was made in the future, so it was refused. Check this server's clock.");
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
    /// Step 1 for a backup in the list, which is a database and nothing else: copies it to
    /// <see cref="RestoreUpload.ExtractedPath"/>, so the retention deleting it meanwhile doesn't matter, and reads what it
    /// holds. One from a newer HomePort is previewed only, like an archive.
    /// </summary>
    public static RestorePreview OpenBackup(RestoreUpload upload, string path, IReadOnlyCollection<string> knownMigrations)
    {
        upload.Reset();
        try
        {
            var name = Path.GetFileName(path);
            var copy = DatabaseIn(upload);
            PrivateDirectory.Ensure(upload.ExtractedPath);
            PrivateDirectory.Ensure(Path.GetDirectoryName(copy)!);
            File.Copy(path, copy);
            DatabaseFacts facts;
            try
            {
                facts = DatabaseFacts.Read(copy);
            }
            catch (SqliteException)
            {
                throw new BackupArchiveException("This backup can't be read; it may be damaged.");
            }

            var (age, pending) = facts.Compare(knownMigrations);
            var preview = new RestorePreview(
                BackupCatalog.Stamp(name) ?? File.GetLastWriteTimeUtc(path), BackupNote.Read(path).Version ?? string.Empty, facts.Latest, age, pending,
                IncludesKeyRing: false, facts.Counts, Images: 0, Certificates: 0);
            if (!preview.CanRestore)
            {
                BackupFolders.TryDelete(upload.ExtractedPath);
            }

            (upload.Preview, upload.Backup) = (preview, name);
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
        RestoreUpload upload, string dataPath, IDataProtectionProvider currentKeys, CancellationToken cancellationToken)
    {
        if (upload.Preview is not { CanRestore: true } preview)
        {
            throw new InvalidOperationException("Open an archive that can be restored first.");
        }

        var problems = new List<string>();
        var notes = new List<string>();
        var folder = BackupFolders.Claim(dataPath, "rehearsal-");
        PrivateDirectory.Ensure(folder);
        var (readable, total) = (0, 0);
        var (localAccount, followsShip) = ((string?)null, false);
        try
        {
            var path = Path.Combine(folder, DatabaseSetup.DatabaseFileName);
            File.Copy(DatabaseIn(upload), path);

            // What the restore does first, before the swap: drop foreign triggers and empty the sign-in tables.
            try
            {
                if (PendingRestore.ClearSignIns(path) is > 0 and var codesCleared)
                {
                    notes.Add(PendingRestore.RecoveryCodesCleared(codesCleared));
                }

                var live = Path.Combine(dataPath, DatabaseSetup.DatabaseFileName);
                if (PendingRestore.KeepAddress(path, File.Exists(live) ? live : null) is { } addressNote)
                {
                    notes.Add(addressNote);
                }

                if (PendingRestore.KeepConfirming(path, File.Exists(live) ? live : null) is { } confirmNote)
                {
                    notes.Add(confirmNote);
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or SqliteException)
            {
                problems.Add(exception is InvalidDataException ? exception.Message : "The archive's sign-in tables couldn't be cleared.");
            }

            if (problems.Count == 0)
            {
                await using var db = Open(path);
                if (await MigrateAsync(db, problems, cancellationToken))
                {
                    await CheckIntegrityAsync(db, problems, cancellationToken);
                    await CheckTablesAsync(db, problems, cancellationToken);
                    await CheckReadableAsync(db, problems, cancellationToken);
                    await CheckIdentifiersFillAsync(db, problems, cancellationToken);
                    problems.AddRange(SettingsCheck.Problems(path, notes));
                    if (problems.Count == 0 && !await db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin && !u.Disabled, cancellationToken))
                    {
                        notes.Add("The archive has no enabled Admin account. Use the admin command to make one after the restore.");
                    }

                    if (problems.Count == 0)
                    {
                        localAccount = (await LocalAccount.FindAsync(db, cancellationToken))?.Username;
                        followsShip = await ShipMode.IsOnAsync(db, cancellationToken);
                    }
                }
            }

            if (problems.Count == 0)
            {
                (readable, total) = CheckSecrets(upload, dataPath, path, folder, currentKeys, notes);
            }

            notes.Add("Everyone signs in again after the restore: sessions, password reset links and sign-in codes aren't restored.");
        }
        finally
        {
            BackupFolders.Release(folder);
        }

        var report = new RehearsalReport(problems, notes, problems.Count == 0 ? preview.PendingMigrations : 0, readable, total)
        {
            LocalAccount = localAccount,
            FollowsShip = followsShip,
        };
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

        var orphans = await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM pragma_foreign_key_check").SingleAsync(cancellationToken);
        if (orphans > 0)
        {
            var tables = await db.Database.SqlQueryRaw<string>("SELECT DISTINCT \"table\" AS Value FROM pragma_foreign_key_check").ToListAsync(cancellationToken);
            problems.Add($"{orphans} rows point at rows that don't exist ({string.Join(", ", tables)}).");
        }
    }

    // Every table HomePort's model reads must be there once the migrations ran: an archive without Sessions, say, would
    // restore fine and then let nobody sign in.
    private static async Task CheckTablesAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        var present = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToListAsync(cancellationToken);
        var missing = db.Model.GetEntityTypes()
            .Select(entity => entity.GetTableName())
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(table => !present.Contains(table, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
        {
            problems.Add($"The archive's database has no {string.Join(", ", missing)} table{(missing.Count == 1 ? string.Empty : "s")}, so HomePort couldn't use it.");
        }
    }

    // Reads the main tables through HomePort's own model, so a value it can't map shows up here rather than after a
    // restart. The sign-in tables are empty by now, but reading them still checks their columns (an archive whose
    // Sessions has no Method column would let nobody sign in). Rows are streamed: a big table is never held in memory.
    /// <summary>
    /// The first start after a restore fills the (cleared) account identifier index, so a table that can be read but not
    /// written would stop HomePort starting. Filling it here, on the copy, finds that first.
    /// </summary>
    private static async Task CheckIdentifiersFillAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        if (problems.Count > 0)
        {
            return;
        }

        try
        {
            await UserIdentifier.FillAsync(db, cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or SqliteException)
        {
            problems.Add("HomePort can't index the restored accounts' names and addresses (UserIdentifiers).");
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private static async Task CheckReadableAsync(HomePortDb db, List<string> problems, CancellationToken cancellationToken)
    {
        var unreadable = new List<string>();
        await ReadAsync("Users", db.Users);
        await ReadAsync("UserIdentifiers", db.UserIdentifiers);
        await ReadAsync("Groups", db.Groups);
        await ReadAsync("Categories", db.Categories);
        await ReadAsync("Tabs", db.Tabs);
        await ReadAsync("HomepageItems", db.HomepageItems);
        await ReadAsync("GatedApps", db.GatedApps);
        await ReadAsync("ApiTokens", db.ApiTokens);
        await ReadAsync("Settings", db.Settings);
        await ReadAsync("Sessions", db.Sessions);
        await ReadAsync("AccountTokens", db.AccountTokens);
        await ReadAsync("GateHandshakeCodes", db.GateHandshakeCodes);
        await ReadAsync("AgentPlans", db.AgentPlans);
        await ReadAsync("IdempotencyKeys", db.IdempotencyKeys);
        if (unreadable.Count > 0)
        {
            problems.Add($"HomePort can't read the restored data with its own model ({string.Join(", ", unreadable)}).");
        }

        async Task ReadAsync<T>(string table, IQueryable<T> rows)
            where T : class
        {
            try
            {
                await foreach (var _ in rows.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken))
                {
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or InvalidCastException or FormatException or SqliteException)
            {
                unreadable.Add(table);
            }
        }
    }

    // What the restore will do with the secrets: read each with this install's key ring or the archive's own (opened on
    // its own, never merged), without writing anything. Unreadable ones are named so they can be entered again.
    private static (int Readable, int Total) CheckSecrets(
        RestoreUpload upload, string dataPath, string databasePath, string folder, IDataProtectionProvider live, List<string> notes)
    {
        var archiveKeys = Path.Combine(upload.ExtractedPath, "keys");
        using var ring = ArchiveKeyRing.Open(archiveKeys, dataPath, notes);
        var secrets = ArchiveSecrets.Secrets(databasePath, ring?.Provider, live, rewrite: false);
        if (secrets.Unreadable.Count > 0)
        {
            notes.Add((ring is null
                ? "These stored secrets can't be read with this install's key ring (the archive has none), so they have to be entered again after the restore: "
                : "These stored secrets can't be read with this install's key ring or the archive's, so they have to be entered again after the restore: ")
                + ArchiveSecrets.Names(secrets.Unreadable) + ".");
        }

        if (ArchiveSecrets.Certificate(Path.Combine(archiveKeys, Auth.Oidc.EntraCertificate.FileName), Path.Combine(folder, "entra.check"), folder,
            ring?.Provider, live, install: false) == false)
        {
            notes.Add("The Entra sign-in certificate in the archive can't be read; make a new one on the single sign-on page after the restore.");
        }

        return (secrets.Readable, secrets.Total);
    }
}
