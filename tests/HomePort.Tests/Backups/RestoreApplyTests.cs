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
    public async Task Keys_from_an_archive_decrypt_its_secrets_but_never_protect_new_ones()
    {
        using var data = new TempDirectory();
        using var foreign = new TempDirectory();
        Guid planted, later;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "keys-admin");

            // Another server's key ring, made by Data Protection itself after this install's own key: a key its author
            // planted to expire in ten years (it would win as the newest active key), and one activated after the archive.
            string protectedValue;
            var services = new ServiceCollection();
            services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(foreign.Path));
            await using (var provider = services.BuildServiceProvider())
            {
                var manager = provider.GetRequiredService<IKeyManager>();
                var now = DateTimeOffset.UtcNow;
                planted = manager.CreateNewKey(now, now.AddYears(10)).KeyId;
                later = manager.CreateNewKey(now.AddDays(1), now.AddYears(10)).KeyId;
                protectedValue = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Secrets").Protect("synthetic-foreign-value");
            }

            Assert.Equal(planted, KeyIdOf(protectedValue));
            await before.UpdateAsync(async db =>
            {
                db.Secrets.Add(new HomePort.Data.Secret { Name = "foreign.token", ProtectedValue = protectedValue, Updated = DateTime.UtcNow });
                await db.SaveChangesAsync(Ct);
            });

            var copy = Path.Combine(foreign.Path, "archive.db");
            DatabaseSetup.BackUp(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), copy);
            using var archive = new MemoryStream();
            await BackupArchive.WriteAsync(archive, Passphrase, copy,
                [(KeyEntry(planted), Path.Combine(foreign.Path, KeyFile(planted))), (KeyEntry(later), Path.Combine(foreign.Path, KeyFile(later)))],
                new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "test" }, Ct, BackupCrypto.MinIterations);

            var report = await StageAsync(before, admin, archive.ToArray());
            Assert.Contains(report.Notes, note => note.Contains(KeyFile(later), StringComparison.Ordinal));
            Assert.Equal(report.SecretsTotal, report.SecretsReadable);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        await using (var scope = after.Services.CreateAsyncScope())
        {
            Assert.Equal("synthetic-foreign-value", await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("foreign.token", Ct));
        }

        Assert.False(File.Exists(Path.Combine(data.Path, "keys", KeyFile(later))));
        var imported = XElement.Load(Path.Combine(data.Path, "keys", KeyFile(planted)));
        Assert.True((DateTimeOffset)imported.Element("expirationDate")! <= DateTimeOffset.UtcNow);
        var keys = after.Services.GetRequiredService<IKeyManager>().GetAllKeys();
        Assert.True(Assert.Single(keys, k => k.KeyId == planted).ExpirationDate <= DateTimeOffset.UtcNow);
        Assert.Contains(keys, k => k.KeyId != planted && k.ExpirationDate > DateTimeOffset.UtcNow);

        // New secrets are protected with the install's own key, never the planted one.
        var fresh = after.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Secrets").Protect("new value");
        Assert.NotEqual(planted, KeyIdOf(fresh));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("element")]
    [InlineData("deserializer")]
    [InlineData("encrypted")]
    [InlineData("activation")]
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
        var archived = DateTimeOffset.UtcNow;
        var sound = KeyRingImport.Sanitize(path, archived.UtcDateTime, archived.UtcDateTime);
        Assert.NotNull(sound);
        Assert.Equal(id, sound.Value.Id);
        Assert.Equal(archived, (DateTimeOffset)sound.Value.Xml.Element("expirationDate")!);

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
            case "activation":
                key.Element("activationDate")!.Value = System.Xml.XmlConvert.ToString(archived.AddHours(1));
                break;
            default:
                key.Descendants("encryption").Single().SetAttributeValue("algorithm", "DES");
                break;
        }

        key.Save(path);
        Assert.Null(KeyRingImport.Sanitize(path, archived.UtcDateTime, archived.UtcDateTime));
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
        Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, keys: null, stopAfter: RestoreStep.Swapped));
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
