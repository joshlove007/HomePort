using System.Buffers.Text;
using System.Xml.Linq;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.SecurityAlerts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Backups;

/// <summary>Applying a restore: keys from an archive only decrypt, and a start after a crash finishes the job.</summary>
public sealed class RestoreApplyTests
{
    private const string Passphrase = "synthetic passphrase for tests";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Archive_keys_never_join_the_live_ring_and_their_secrets_are_protected_again_with_the_install_keys()
    {
        using var data = new TempDirectory();
        using var foreign = new TempDirectory();
        Guid planted;
        HashSet<string> ownKeys;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "keys-admin");

            // Another server's key ring, made by Data Protection itself: a key its author planted to expire in ten years,
            // activated after this install's own key and dated freely, which would win any default-key choice.
            var (keys, protectedValue) = await ForeignRingAsync(foreign.Path, "synthetic-foreign-value", now => (now.AddDays(-3), now.AddYears(10)));
            planted = keys[0];
            await AddSecretAsync(before, "foreign.token", protectedValue);
            ownKeys = KeyFilesIn(Path.Combine(data.Path, "keys"));

            var archive = await ArchiveAsync(data, foreign.Path, keys, DateTime.UtcNow);
            var report = await StageAsync(before, admin, archive);
            Assert.Equal(report.SecretsTotal, report.SecretsReadable);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        // The live key folder holds only the install's own keys, and the archive's temporary ring is gone.
        Assert.Equal(ownKeys, KeyFilesIn(Path.Combine(data.Path, "keys")));
        Assert.DoesNotContain(after.Services.GetRequiredService<IKeyManager>().GetAllKeys(), k => k.KeyId == planted);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(data.Path, BackupFolders.WorkFolderName), "keyring-*"));

        // The archive's secret reads through the live ring, protected again with an install key; so is anything new.
        await using (var scope = after.Services.CreateAsyncScope())
        {
            Assert.Equal("synthetic-foreign-value", await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("foreign.token", Ct));
        }

        var stored = await after.QueryAsync(db => db.Secrets.Where(x => x.Name == "foreign.token").Select(x => x.ProtectedValue).SingleAsync(Ct));
        Assert.Contains(KeyFile(KeyIdOf(stored)), ownKeys);
        var fresh = after.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(SecretStore.Purpose).Protect("new value");
        Assert.Contains(KeyFile(KeyIdOf(fresh)), ownKeys);
    }

    [Fact]
    public async Task Secrets_the_archive_keys_cannot_read_are_named_and_left_for_re_entry()
    {
        using var data = new TempDirectory();
        using var foreign = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "missing-keys-admin");

            // The secret is protected with the first key, but the archive only carries the second.
            var (keys, protectedValue) = await ForeignRingAsync(foreign.Path, "synthetic-lost-value", now => (now.AddDays(-3), now.AddYears(1)), extraKey: true);
            await AddSecretAsync(before, "lost.token", protectedValue);

            var archive = await ArchiveAsync(data, foreign.Path, [keys[1]], DateTime.UtcNow);
            var report = await StageAsync(before, admin, archive);
            Assert.Contains(report.Notes, note => note.Contains("lost.token", StringComparison.Ordinal));
            Assert.Equal(report.SecretsTotal - 1, report.SecretsReadable);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last!;
        Assert.True(outcome.Applied);
        Assert.Contains(outcome.Warnings, warning => warning.Contains("lost.token", StringComparison.Ordinal));
        Assert.DoesNotContain(outcome.Warnings, warning => warning.Contains("synthetic-lost-value", StringComparison.Ordinal));
        Assert.Contains("lost.token", Assert.Single(await after.AuditAsync("database.restore")).Detail, StringComparison.Ordinal);
        await using var scope = after.Services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("lost.token", Ct));
        Assert.True(await scope.ServiceProvider.GetRequiredService<SecretStore>().ExistsAsync("lost.token", Ct));
    }

    [Fact]
    public async Task An_archive_dated_in_the_future_is_refused()
    {
        using var data = new TempDirectory();
        using var before = Factory(data);
        var admin = await AdminAsync(before, "future-admin");
        var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow.AddHours(1));
        await using var scope = before.Services.CreateAsyncScope();
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(new MemoryStream(archive), Ct);

        var (preview, error) = await BackupsAdmin.OpenAsync(scope.ServiceProvider, admin, upload, Passphrase, Ct);

        Assert.Null(preview);
        Assert.Contains("future", error!.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(upload.ExtractedPath));
    }

    [Fact]
    public async Task Scratch_left_by_a_crash_is_swept_at_startup_and_by_the_scheduler_but_not_while_in_use()
    {
        using var data = new TempDirectory();
        var work = Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.WorkFolderName)).FullName;
        var leftovers = Leftovers(work, "first");
        var export = Path.Combine(work, "export-keep" + BackupExport.Extension);
        await File.WriteAllTextAsync(export, "encrypted", Ct);

        using var factory = Factory(data);
        _ = factory.Services;

        Assert.All(leftovers, path => Assert.False(Path.Exists(path), path));
        Assert.True(File.Exists(export));

        // One in use right now (a rehearsal or restore running) stays; a new leftover goes at the next round.
        var claimed = BackupFolders.Claim(data.Path, "keyring-");
        Directory.CreateDirectory(claimed);
        await File.WriteAllTextAsync(Path.Combine(claimed, "key-in-use.xml"), "<key />", Ct);
        leftovers = Leftovers(work, "second");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await BackupScheduler.RunDueAsync(scope.ServiceProvider, Ct);
        }

        Assert.All(leftovers, path => Assert.False(Path.Exists(path), path));
        Assert.True(File.Exists(Path.Combine(claimed, "key-in-use.xml")));
        BackupFolders.Release(claimed);
        Assert.False(Directory.Exists(claimed));
    }

    // What a crash part way through a restore check or an export leaves: a throwaway key ring with a plaintext key, a
    // rehearsal copy of a database and an export snapshot with its WAL.
    private static string[] Leftovers(string work, string tag)
    {
        var keyring = Directory.CreateDirectory(Path.Combine(work, $"keyring-{tag}")).FullName;
        File.WriteAllText(Path.Combine(keyring, $"key-{Guid.NewGuid():D}.xml"), "<key />");
        var rehearsal = Directory.CreateDirectory(Path.Combine(work, $"rehearsal-{tag}")).FullName;
        File.WriteAllText(Path.Combine(rehearsal, "homeport.db"), "synthetic");
        var snapshot = Path.Combine(work, $"snapshot-{tag}.db");
        File.WriteAllText(snapshot, "synthetic");
        File.WriteAllText(snapshot + "-wal", "synthetic");
        return [keyring, rehearsal, snapshot, snapshot + "-wal"];
    }

    [Theory]
    [InlineData("id")]
    [InlineData("element")]
    [InlineData("deserializer")]
    [InlineData("encrypted")]
    [InlineData("algorithm")]
    public void Key_files_that_are_not_plain_standard_keys_are_refused(string breakage)
    {
        using var folder = new TempDirectory();
        var now = DateTimeOffset.UtcNow;
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(folder.Path));
        Guid id;
        using (var provider = services.BuildServiceProvider())
        {
            id = provider.GetRequiredService<IKeyManager>().CreateNewKey(now.AddDays(-1), now.AddYears(10)).KeyId;
        }

        var path = Path.Combine(folder.Path, KeyFile(id));
        var sound = ArchiveKeyRing.Sanitize(path);
        Assert.NotNull(sound);
        Assert.Equal(id, sound.Value.Id);

        var key = XElement.Load(path);
        var masterKey = key.Descendants("masterKey").Single();
        switch (breakage)
        {
            case "id":
                key.SetAttributeValue("id", Guid.NewGuid().ToString("D"));
                break;
            case "element":
                key.Add(new XElement("revocationDate", now));
                break;
            case "deserializer":
                key.Element("descriptor")!.SetAttributeValue("deserializerType", "Evil.Deserializer, Evil");
                break;
            case "encrypted":
                masterKey.ReplaceNodes(new XElement("encryptedSecret", new XAttribute("decryptorType", "Evil.Decryptor, Evil")));
                break;
            default:
                key.Descendants("encryption").Single().SetAttributeValue("algorithm", "DES");
                break;
        }

        key.Save(path);
        Assert.Null(ArchiveKeyRing.Sanitize(path));
    }

    [Fact]
    public async Task A_start_after_a_crash_past_the_swap_finishes_the_restore()
    {
        using var data = new TempDirectory();
        var tabs = Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "crash-admin");
            await File.WriteAllTextAsync(Path.Combine(tabs, "upload-kept.png"), "synthetic image", Ct);
            var live = Path.Combine(data.Path, DatabaseSetup.DatabaseFileName);
            var (path, _) = await BackupExport.CreateAsync(live, data.Path, Passphrase, includeKeyRing: false, TimeProvider.System, Ct, BackupCrypto.MinIterations);
            var archive = await File.ReadAllBytesAsync(path, Ct);
            File.Delete(path);

            File.Delete(Path.Combine(tabs, "upload-kept.png"));
            await File.WriteAllTextAsync(Path.Combine(tabs, "upload-later.png"), "later", Ct);
            await StageAsync(before, admin, archive);
            await before.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);
        }

        SqliteConnection.ClearAllPools();

        // The first start swaps the database and stops there, as a crash would.
        Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null, stopAfter: RestoreStep.Swapped));
        Assert.Equal(RestoreStep.Swapped, PendingRestore.Read(data.Path)!.Step);
        Assert.True(File.Exists(Path.Combine(tabs, "upload-later.png")));
        Assert.True(File.Exists(Path.Combine(data.Path, SecurityAlertState.FileName)));
        SqliteConnection.ClearAllPools();

        using var after = Factory(data);
        _ = after.Services;

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last;
        Assert.True(outcome is { Applied: true, Problem: null });
        Assert.Single(await after.AuditAsync("database.restore"));
        Assert.Empty(await after.AuditAsync("database.restore.failed"));
        Assert.True(File.Exists(Path.Combine(tabs, "upload-kept.png")));
        Assert.False(File.Exists(Path.Combine(tabs, "upload-later.png")));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(data.Path, BackupFolders.PreviousFolderName), SecurityAlertState.FileName, SearchOption.AllDirectories));
        Assert.False(Directory.Exists(PendingRestore.Folder(data.Path)));

        // Carrying on didn't take a second "safety" copy, which would have been of the restored database.
        var safety = Assert.Single(await after.QueryAsync(db => Task.FromResult(BackupCatalog.List(db))), b => b.Note.Kind == BackupNote.BeforeRestore);
        Assert.Equal(outcome!.SafetyBackup, safety.Name);
    }

    private static async Task<(Guid[] Keys, string ProtectedValue)> ForeignRingAsync(
        string folder, string value, Func<DateTimeOffset, (DateTimeOffset Activation, DateTimeOffset Expiration)> dates, bool extraKey = false)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(folder));
        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<IKeyManager>();
        var (activation, expiration) = dates(DateTimeOffset.UtcNow);
        var first = manager.CreateNewKey(activation, expiration).KeyId;
        var protectedValue = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(SecretStore.Purpose).Protect(value);
        Assert.Equal(first, KeyIdOf(protectedValue));
        Guid[] keys = extraKey ? [first, manager.CreateNewKey(activation, expiration).KeyId] : [first];
        return (keys, protectedValue);
    }

    private static Task AddSecretAsync(HomePortFactory on, string name, string protectedValue) =>
        on.UpdateAsync(async db =>
        {
            db.Secrets.Add(new HomePort.Data.Secret { Name = name, ProtectedValue = protectedValue, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

    // An archive of the live database with the given keys from the foreign ring's folder.
    private static async Task<byte[]> ArchiveAsync(TempDirectory data, string keyFolder, Guid[] keys, DateTime created)
    {
        var copy = Path.Combine(data.Path, $"archive-{Guid.NewGuid():N}.db");
        DatabaseSetup.BackUp(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), copy);
        using var archive = new MemoryStream();
        await BackupArchive.WriteAsync(archive, Passphrase, copy, [.. keys.Select(id => (KeyEntry(id), Path.Combine(keyFolder, KeyFile(id))))],
            new BackupManifest { Created = created, HomePortVersion = "test" }, Ct, BackupCrypto.MinIterations);
        File.Delete(copy);
        return archive.ToArray();
    }

    private static HashSet<string> KeyFilesIn(string folder) =>
        [.. Directory.EnumerateFiles(folder, "key-*.xml").Select(Path.GetFileName).OfType<string>()];

    private static HomePortFactory Factory(TempDirectory data) => new()
    {
        Settings = [("HomePort:DataPath", data.Path)],

        // Timers only fire when a test says so: the alerts watcher and the scheduler stay out of the way.
        TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers()),
    };

    private static async Task<RehearsalReport> StageAsync(HomePortFactory on, CurrentUser admin, byte[] archive)
    {
        await using var scope = on.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var upload = new RestoreUpload(services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath);
        await upload.SaveAsync(new MemoryStream(archive), Ct);
        Assert.Null((await BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct)).Error);
        var (report, error) = await BackupsAdmin.RehearseAsync(services, admin, upload, Ct);
        Assert.Null(error);
        Assert.True(report!.Passed, string.Join(" ", report.Problems));
        Assert.Null((await BackupsAdmin.StageAsync(services, admin, upload, Ct)).Error);
        return report;
    }

    private static async Task<CurrentUser> AdminAsync(HomePortFactory on, string name)
    {
        var user = await on.AddUserAsync(name, GroupLevels.Admin);
        using var client = await on.SignedInClientAsync(user);
        var session = await on.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
    }

    private static string KeyFile(Guid id) => $"key-{id:D}.xml";

    private static string KeyEntry(Guid id) => "keys/" + KeyFile(id);

    // A Data Protection payload starts with a 4-byte magic header, then the id of the key that protected it.
    private static Guid KeyIdOf(string payload) => new(Base64Url.DecodeFromChars(payload).AsSpan(4, 16));
}
