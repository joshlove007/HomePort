using System.Reflection;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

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

    [Fact]
    public async Task Closing_the_page_while_the_question_is_open_deletes_the_copy()
    {
        using var app = new HomePortFactory();
        var admin = await AdminAsync(app);
        var (backup, _) = await InScopeAsync(app, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        var row = Assert.Single(await app.QueryAsync(db => Task.FromResult(BackupCatalog.List(db))), b => b.Name == backup!.Name);
        var user = await app.QueryAsync(db => db.Users.SingleAsync(u => u.Id == admin.Id, Ct));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var open = await AdminPageRefreshTests.OpenPage<BackupsPage>.RenderAsync(app.Services, user, admin.SessionId!))
        {
            open.Services.GetRequiredService<IDialogService>().DialogInstanceAddedAsync += _ =>
            {
                asked.TrySetResult();
                return Task.CompletedTask;
            };
            var restore = typeof(BackupsPage).GetMethod("RestoreRowAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            _ = open.RunAsync(page =>
            {
                _ = (Task)restore.Invoke(page, [row])!;
                return Task.FromResult<HomePort.Web.Admin.AdminError?>(null);
            });
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Single(Copies(app.DataPath));
        }

        Assert.Empty(Copies(app.DataPath));
    }

    [Fact]
    public async Task A_copy_goes_when_its_step_ends_after_the_page_when_its_left_alone_and_at_every_start()
    {
        using var data = new TempDirectory();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        DateTime Now() => clock.GetUtcNow().UtcDateTime;

        // The page goes while a step still writes: what it writes afterwards goes too.
        var closed = new RestoreUpload(data.Path, clock);
        var step = closed.Use()!;
        closed.Dispose();
        await File.WriteAllTextAsync(closed.ArchivePath, "synthetic", Ct);
        Assert.Null(closed.Use());
        step.Dispose();
        Assert.Empty(Copies(data.Path));

        using var alone = new RestoreUpload(data.Path, clock);
        clock.Advance(TimeSpan.FromMinutes(50));
        alone.Use()!.Dispose();
        clock.Advance(TimeSpan.FromMinutes(50));
        RestoreUpload.DeleteAbandoned(data.Path, Now());
        Assert.False(alone.Ended);
        var running = alone.Use()!;
        clock.Advance(TimeSpan.FromHours(2));
        RestoreUpload.DeleteAbandoned(data.Path, Now());
        Assert.False(alone.Ended);
        running.Dispose();
        clock.Advance(RestoreUpload.MaxIdle);
        RestoreUpload.DeleteAbandoned(data.Path, Now());
        Assert.True(alone.Ended);
        Assert.Empty(Copies(data.Path));

        // Left by a crash a moment ago.
        var left = Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.WorkFolderName, "upload-left", "extracted")).FullName;
        await File.WriteAllTextAsync(Path.Combine(left, "homeport.db"), "synthetic", Ct);
        using var app = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] };
        _ = app.Services;
        Assert.Empty(Copies(data.Path));
    }

    [Fact]
    public async Task A_yes_counts_only_for_the_staged_restore_that_was_named()
    {
        using var app = new HomePortFactory();
        var admin = await AdminAsync(app);
        var (backup, _) = await InScopeAsync(app, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        var restart = app.Services.GetRequiredService<AppRestart>();
        Task<HomePort.Web.Admin.AdminError?> RestartAsync(string? named) => InScopeAsync(app, services => restart.AskAsync(services, admin, named, Ct));
        async Task<(PendingRestoreMarker? Marker, HomePort.Web.Admin.AdminError? Error)> StageAsync(string? replaces)
        {
            using var upload = new RestoreUpload(app.DataPath);
            Assert.Null((await InScopeAsync(app, services => BackupsAdmin.PrepareBackupAsync(services, admin, upload, backup!.Name, Ct))).Error);
            return await InScopeAsync(app, services => BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct, replaces));
        }

        var first = PendingRestore.KeyOf((await StageAsync(null)).Marker);
        Assert.NotNull(first);
        // Asked by a page that didn't know of it.
        Assert.Equal(BackupsAdmin.StagedChangedCode, (await StageAsync(null)).Error?.Code);
        Assert.Equal(BackupsAdmin.StagedChangedCode, (await RestartAsync(null))?.Code);
        var second = PendingRestore.KeyOf((await StageAsync(first)).Marker);
        Assert.NotEqual(first, second);
        Assert.Equal(BackupsAdmin.StagedChangedCode, (await RestartAsync(first))?.Code);
        Assert.False(restart.Asked);
        Assert.Empty(await app.AuditAsync(AppRestart.AuditAction));

        var waiting = PendingRestore.Waiting(app.DataPath);
        Assert.Null(RestartHomePort.RestoreWords(null, changed: false));
        Assert.Contains($"backup {backup!.Name}, staged by {admin.Username} (", RestartHomePort.RestoreWords(waiting, changed: false), StringComparison.Ordinal);
        Assert.StartsWith("This changed while you were asked", RestartHomePort.RestoreWords(waiting, changed: true), StringComparison.Ordinal);

        Assert.Null(await RestartAsync(second));
        Assert.Contains("is restarting", (await StageAsync(second)).Error?.Message, StringComparison.Ordinal);
        Assert.Equal(second, PendingRestore.KeyOf(PendingRestore.Waiting(app.DataPath)));
    }

    private static string[] Copies(string dataPath) => Directory.GetDirectories(Path.Combine(dataPath, BackupFolders.WorkFolderName), "upload-*");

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
