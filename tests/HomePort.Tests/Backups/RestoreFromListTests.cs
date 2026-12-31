using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.Compat;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Backups;

/// <summary>"Restore…" on a backup in the list: the same checks, question and staging as for an uploaded archive.</summary>
public sealed class RestoreFromListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_backup_in_the_list_is_restored_at_the_next_start_and_images_stay()
    {
        using var data = new TempDirectory();
        var image = Path.Combine(Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName, "upload-later.png");
        string name;
        using (var before = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] })
        {
            var admin = await AdminAsync(before);
            await AddTabAsync(before, "Before backup");
            var (backup, _) = await InScopeAsync(before, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
            name = backup!.Name;
            await AddTabAsync(before, "After backup");
            await File.WriteAllTextAsync(image, "synthetic image", Ct);
            await before.UpdateAsync(async db =>
            {
                db.Users.Add(new User { Username = "emergency", PasswordHash = "x", GroupId = GroupLevels.Admin, IsLocalAccount = true });
                await new SettingsStore(db, TimeProvider.System).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true }, Ct);
                await db.SaveChangesAsync(Ct);
            });

            using var upload = new RestoreUpload(data.Path);
            var (report, error) = await InScopeAsync(before, services => BackupsAdmin.PrepareBackupAsync(services, admin, upload, name, Ct));
            Assert.Null(error);
            Assert.True(report!.Passed, string.Join(" ", report.Problems));

            // What gets lost is said before anything is staged.
            var effects = await InScopeAsync(before, services => BackupsAdmin.EffectsAsync(services, upload, Ct));
            Assert.Contains("It was made just now.", effects[0].Text, StringComparison.Ordinal);
            Assert.Contains("2 people now, 1 in it", effects[1].Text, StringComparison.Ordinal);
            Assert.Contains(effects, e => e.Warn && e.Text.Contains("\"emergency\" isn't in it", StringComparison.Ordinal));
            Assert.Contains(effects, e => e.Warn && e.Text.Contains("doesn't follow SHIP in it", StringComparison.Ordinal));

            // While HomePort follows SHIP, only SHIP can confirm who it is; that isn't what this test is about.
            await before.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings(), Ct));
            // The question works on a copy: the retention may delete the backup meanwhile.
            Assert.Null(await InScopeAsync(before, services => BackupsAdmin.DeleteBackupAsync(services, admin, name, Ct)));
            Assert.Equal("stepup.needs-2fa", (await InScopeAsync(before, services => BackupsAdmin.StageAsync(services, admin, upload, null, Ct))).Error?.Code);
            Assert.Null(PendingRestore.Read(data.Path));
            var (marker, refused) = await InScopeAsync(before, services => BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct));
            Assert.Null(refused);
            Assert.Equal(name, marker!.Backup);
            Assert.StartsWith($"Backup {name}, made ", Assert.Single(await before.AuditAsync("database.restore.staged")).Detail, StringComparison.Ordinal);
        }

        SqliteConnection.ClearAllPools();
        using var after = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] };
        _ = after.Services;

        Assert.Equal(["Before backup"], await after.QueryAsync(db => db.Tabs.Where(t => t.Name.EndsWith(" backup")).Select(t => t.Name).ToListAsync(Ct)));
        Assert.Equal(0, await after.QueryAsync(db => db.Sessions.CountAsync(Ct)));
        Assert.True(File.Exists(image), "The images aren't in a backup, so this server keeps its own.");
        var safety = Assert.Single(await after.QueryAsync(db => Task.FromResult(BackupCatalog.List(db))), b => b.Note.Kind == BackupNote.BeforeRestore);
        Assert.Equal(2, DatabaseFacts.Read(Path.Combine(data.Path, "backups", safety.Name)).Count("Users"));
        Assert.StartsWith($"Restore: backup {name} made ", AuditRedaction.Redact(Assert.Single(await after.AuditAsync("database.restore")).Detail), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backups_that_cant_be_restored_and_people_who_may_not_are_refused_with_nothing_left_behind()
    {
        using var app = new HomePortFactory();
        var admin = await AdminAsync(app);
        var (backup, _) = await InScopeAsync(app, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        var path = Path.Combine(app.DataPath, DatabaseSetup.BackupFolderName, backup!.Name);
        var damaged = Path.Combine(Path.GetDirectoryName(path)!, "homeport-20260101000000.db");
        await File.WriteAllTextAsync(damaged, "not a database, only text that is long enough to be read", Ct);
        var newer = Path.Combine(Path.GetDirectoryName(path)!, "homeport-20260102000000.db");
        File.Copy(path, newer);
        using (var connection = new SqliteConnection($"Data Source={newer};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO \"__EFMigrationsHistory\" (MigrationId, ProductVersion) VALUES ('29991231235959_FromTheFuture', '99.0.0')";
            command.ExecuteNonQuery();
        }

        var coAdmin = await app.AddUserAsync("list-coadmin", GroupLevels.CoAdmin);
        using var client = await app.SignedInClientAsync(coAdmin);
        var notAdmin = new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, await app.QueryAsync(db => db.Sessions.Where(s => s.UserId == coAdmin.Id).Select(s => s.Id).SingleAsync(Ct)));

        foreach (var (caller, name, status, words) in new[]
        {
            (admin, "homeport-20260101000000.db", 422, "can't be read"),
            (admin, "homeport-20260102000000.db", 422, "newer HomePort"),
            (admin, "homeport-20260103000000.db", 404, "isn't there"),
            (admin, "../homeport.db", 404, "isn't there"),
            (notAdmin, backup.Name, 403, "Only Admins"),
        })
        {
            using var upload = new RestoreUpload(app.DataPath);
            var (report, error) = await InScopeAsync(app, services => BackupsAdmin.PrepareBackupAsync(services, caller, upload, name, Ct));
            Assert.Null(report);
            Assert.Equal(status, error!.Status);
            Assert.Contains(words, error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(upload.ExtractedPath));
            Assert.Empty(await InScopeAsync(app, services => BackupsAdmin.EffectsAsync(services, upload, Ct)));
        }

        Assert.Equal(2, (await app.AuditAsync("database.restore.rejected")).Count);
    }

    private static async Task<CurrentUser> AdminAsync(HomePortFactory app)
    {
        var user = await app.AddUserAsync("list-admin", GroupLevels.Admin);
        using var client = await app.SignedInClientAsync(user);
        return new CurrentUser(user.Id, user.Username, GroupLevels.Admin, await app.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct)));
    }

    private static Task AddTabAsync(HomePortFactory app, string name) => app.UpdateAsync(async db =>
    {
        db.Tabs.Add(new Tab { Name = name, Url = "https://tab.test", Enabled = true });
        await db.SaveChangesAsync(Ct);
    });

    private static async Task<T> InScopeAsync<T>(HomePortFactory app, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}
