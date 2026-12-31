using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Compat;
using HomePort.Web.SecurityAlerts;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Backups;

/// <summary>Backup &amp; restore through the admin actions, the download routes and a real restart.</summary>
public sealed class BackupRestoreTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private const string Passphrase = "synthetic passphrase for tests";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Export_preview_rehearsal_and_staged_restore_are_applied_at_the_next_start()
    {
        using var data = new TempDirectory();
        var tabsFolder = Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName;
        byte[] archive;
        using (var before = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] })
        {
            var (admin, client) = await AdminAsync(before, "restore-admin");
            using var disposeClient = client;
            await before.UpdateAsync(async db =>
            {
                db.Tabs.Add(new Tab { Name = "Before export", Url = "https://before.test", Enabled = true });
                await db.SaveChangesAsync(Ct);
            });
            await InScopeAsync(before, services => services.GetRequiredService<SecretStore>().SetAsync("test.token", "synthetic-value-1", Ct));
            await File.WriteAllTextAsync(Path.Combine(tabsFolder, "upload-kept.png"), "synthetic image", Ct);

            var (export, error) = await InScopeAsync(before, services => BackupsAdmin.ExportAsync(services, admin, Passphrase, Passphrase, includeKeyRing: false, Confirmed.Again(services, admin), Ct));
            Assert.Null(error);
            using (var download = await client.GetAsync(new Uri($"/api/backups/exports/{export!.Ticket}", UriKind.Relative), Ct))
            {
                Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                Assert.Equal("no-store", download.Headers.CacheControl?.ToString());
                archive = await download.Content.ReadAsByteArrayAsync(Ct);
            }

            // One download per export; the plaintext never reached the file.
            using (var again = await client.GetAsync(new Uri($"/api/backups/exports/{export.Ticket}", UriKind.Relative), Ct))
            {
                Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
            }

            Assert.Equal(-1, archive.AsSpan().IndexOf("synthetic image"u8));
            Assert.Equal(-1, archive.AsSpan().IndexOf("SQLite format"u8));
            Assert.Single(await before.AuditAsync("database.export"));
            Assert.Single(await before.AuditAsync("database.export.download"));

            // Changes after the export are undone by the restore.
            await before.UpdateAsync(async db =>
            {
                db.Tabs.Add(new Tab { Name = "After export", Url = "https://after.test", Enabled = true });
                await db.SaveChangesAsync(Ct);
            });
            await InScopeAsync(before, services => services.GetRequiredService<SecretStore>().SetAsync("test.token", "synthetic-value-2", Ct));
            File.Delete(Path.Combine(tabsFolder, "upload-kept.png"));
            await File.WriteAllTextAsync(Path.Combine(tabsFolder, "upload-later.png"), "later", Ct);

            using var upload = new RestoreUpload(data.Path);
            await upload.SaveAsync(new MemoryStream(archive), Ct);
            var (preview, openError) = await InScopeAsync(before, services => BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct));
            Assert.Null(openError);
            Assert.Equal(SchemaAge.Same, preview!.Age);
            Assert.True(preview.CanRestore);
            Assert.False(preview.IncludesKeyRing);
            Assert.Equal(1, preview.Images);
            Assert.True(preview.Counts["Secrets"] >= 1);
            Assert.True(preview.Counts["Users"] >= 1);

            var (report, rehearsalError) = await InScopeAsync(before, services => BackupsAdmin.RehearseAsync(services, admin, upload, Ct));
            Assert.Null(rehearsalError);
            Assert.True(report!.Passed, string.Join(" ", report.Problems));
            Assert.True(report.SecretsTotal >= 1);
            Assert.Equal(report.SecretsTotal, report.SecretsReadable);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(data.Path, BackupFolders.WorkFolderName), "rehearsal-*"));

            var (marker, stageError) = await InScopeAsync(before, services => BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct));
            Assert.Null(stageError);
            Assert.Equal(admin.Username, marker!.StagedBy);
            Assert.NotNull(PendingRestore.Read(data.Path));

            // Staging changes nothing yet.
            Assert.Equal(2, await before.QueryAsync(db => db.Tabs.CountAsync(t => t.Name.EndsWith(" export"), Ct)));

            // The alerts watcher has read everything up to now, well past the end of the archive's audit log.
            await before.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);
        }

        var oldCursor = SecurityAlertState.Load(Path.Combine(data.Path, SecurityAlertState.FileName))!.AuditCursor;
        SqliteConnection.ClearAllPools();

        // Timers only fire when the test says so: the watcher looks only when it's asked to.
        using var after = new HomePortFactory
        {
            Settings = [("HomePort:DataPath", data.Path)],
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers()),
        };
        _ = after.Services;

        Assert.Equal(["Before export"], await after.QueryAsync(db => db.Tabs.Where(t => t.Name.EndsWith(" export")).Select(t => t.Name).ToListAsync(Ct)));
        Assert.Equal("synthetic-value-1", await InScopeAsync(after, services => services.GetRequiredService<SecretStore>().GetAsync("test.token", Ct)));
        Assert.Equal(0, await after.QueryAsync(db => db.Sessions.CountAsync(Ct)));
        Assert.True(File.Exists(Path.Combine(tabsFolder, "upload-kept.png")));
        Assert.False(File.Exists(Path.Combine(tabsFolder, "upload-later.png")));
        Assert.False(Directory.Exists(PendingRestore.Folder(data.Path)));

        // The database from before the restore is kept as a backup, and the restored audit log says what happened.
        var safety = Assert.Single(await after.QueryAsync(db => Task.FromResult(BackupCatalog.List(db))), b => b.Note.Kind == BackupNote.BeforeRestore);
        var facts = DatabaseFacts.Read(Path.Combine(data.Path, "backups", safety.Name));
        Assert.Equal(2, facts.Count("Tabs"));
        var applied = Assert.Single(await after.AuditAsync("database.restore"));
        Assert.Contains("restore-admin", applied.Detail, StringComparison.Ordinal);
        Assert.Contains(safety.Name, applied.Detail, StringComparison.Ordinal);

        // The watcher's old checkpoint went aside with the replaced database; the new one starts at the restored log's
        // end, before the restore's own entry, instead of after ids the restored log hasn't reached.
        Assert.True(oldCursor >= applied.Id, "The old cursor was ahead of the restored log");
        var setAside = Assert.Single(Directory.EnumerateFiles(Path.Combine(data.Path, BackupFolders.PreviousFolderName), SecurityAlertState.FileName, SearchOption.AllDirectories));
        Assert.Equal(oldCursor, SecurityAlertState.Load(setAside)!.AuditCursor);
        Assert.True(SecurityAlertState.Load(Path.Combine(data.Path, SecurityAlertState.FileName))!.AuditCursor < applied.Id);

        // So the restore's own entry, and a promotion after it, still raise alerts.
        var promoted = await after.AddUserAsync("restore-promoted", GroupLevels.User);
        await after.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == promoted.Id, Ct);
            row.GroupId = GroupLevels.Admin;
            db.AuditLog.Add(new AuditEntry
            {
                Time = DateTime.UtcNow,
                Username = "restore-actor",
                Action = "user.update",
                Detail = $"User {promoted.Id} 'restore-promoted': group {GroupLevels.User} to {GroupLevels.Admin}",
            });
            await db.SaveChangesAsync(Ct);
        });
        var raised = await after.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);
        Assert.Contains(raised, alert => alert.Event == SecurityEvent.BackupRestore && alert.ThrottleKey == $"restore:applied:{applied.Id}");
        Assert.Contains(raised, alert => alert.Event == SecurityEvent.NewAdmin && alert.ThrottleKey == $"new-admin:{promoted.Id}");
    }

    [Fact]
    public async Task A_wrong_passphrase_is_refused_audited_and_leaves_nothing_unpacked()
    {
        var admin = await AdminCallerAsync("restore-wrong");
        using var upload = new RestoreUpload(factory.DataPath);
        await upload.SaveAsync(new MemoryStream(await ExportBytesAsync()), Ct);

        var (preview, error) = await InScopeAsync(factory, services => BackupsAdmin.OpenAsync(services, admin, upload, "not the passphrase", Ct));

        Assert.Null(preview);
        Assert.Equal("Wrong passphrase, or the archive was changed.", error!.Message);
        Assert.False(Directory.Exists(upload.ExtractedPath));
        var rejected = Assert.Single(await factory.AuditAsync("database.restore.rejected"), a => a.UserId == admin.Id);
        Assert.DoesNotContain("not the passphrase", rejected.Detail, StringComparison.Ordinal);
        Assert.NotNull((await InScopeAsync(factory, services => BackupsAdmin.RehearseAsync(services, admin, upload, Ct))).Error);
    }

    [Fact]
    public async Task A_tampered_archive_is_refused()
    {
        var admin = await AdminCallerAsync("restore-tamper");
        var archive = await ExportBytesAsync();
        archive[archive.Length / 2] ^= 0x20;
        using var upload = new RestoreUpload(factory.DataPath);
        await upload.SaveAsync(new MemoryStream(archive), Ct);

        var (preview, error) = await InScopeAsync(factory, services => BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct));

        Assert.Null(preview);
        Assert.Contains("damaged", error!.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(upload.ExtractedPath));
    }

    [Fact]
    public async Task An_archive_from_a_newer_schema_is_previewed_but_refused()
    {
        var admin = await AdminCallerAsync("restore-newer");
        using var temp = new TempDirectory();
        var copy = Path.Combine(temp.Path, "newer.db");
        await DatabaseBackups.BackUpAsync(factory.DatabasePath, copy, TimeProvider.System, Ct);
        using (var connection = new SqliteConnection($"Data Source={copy};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO \"__EFMigrationsHistory\" (MigrationId, ProductVersion) VALUES ('29991231235959_FromTheFuture', '99.0.0')";
            command.ExecuteNonQuery();
        }

        using var archive = new MemoryStream();
        await BackupArchive.WriteAsync(archive, Passphrase, copy, [], new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "99.0.0" }, Ct, BackupCrypto.MinIterations);
        using var upload = new RestoreUpload(factory.DataPath);
        await upload.SaveAsync(new MemoryStream(archive.ToArray()), Ct);

        var (preview, error) = await InScopeAsync(factory, services => BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct));

        Assert.Null(error);
        Assert.Equal(SchemaAge.Newer, preview!.Age);
        Assert.False(preview.CanRestore);
        Assert.False(Directory.Exists(upload.ExtractedPath));
        Assert.Single(await factory.AuditAsync("database.restore.rejected"), a => a.UserId == admin.Id);
        Assert.Equal(StatusCodes.Status409Conflict, (await InScopeAsync(factory, services => BackupsAdmin.RehearseAsync(services, admin, upload, Ct))).Error!.Status);
        Assert.Equal(StatusCodes.Status409Conflict, (await InScopeAsync(factory, services => BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct))).Error!.Status);
        Assert.Null(PendingRestore.Read(factory.DataPath));
    }

    [Fact]
    public async Task Co_admins_can_not_open_the_page_download_or_use_any_action()
    {
        var coAdminUser = await factory.AddUserAsync("backup-coadmin", GroupLevels.CoAdmin);
        using var coAdminClient = await factory.SignedInClientAsync(coAdminUser);
        var coAdmin = new CurrentUser(coAdminUser.Id, coAdminUser.Username, GroupLevels.CoAdmin, await SessionOfAsync(coAdminUser));
        var (admin, adminClient) = await AdminAsync(factory, "backup-page-admin");
        using var disposeClient = adminClient;
        var (backup, _) = await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));

        foreach (var path in new[] { "/admin/backups", "/api/backups/exports/anything" })
        {
            using var denied = await coAdminClient.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        Assert.Equal(403, (await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, coAdmin, Ct))).Error!.Status);
        Assert.Equal(403, (await InScopeAsync(factory, services => BackupsAdmin.ExportAsync(services, coAdmin, Passphrase, Passphrase, true, Confirmed.Again(services, coAdmin), Ct))).Error!.Status);
        Assert.Equal(403, (await InScopeAsync(factory, services => BackupsAdmin.DeleteBackupAsync(services, coAdmin, backup!.Name, Ct)))!.Status);
        Assert.Equal(403, (await InScopeAsync(factory, services => BackupsAdmin.CancelStagedAsync(services, coAdmin, Ct)))!.Status);
        using (var upload = new RestoreUpload(factory.DataPath))
        {
            Assert.Equal(403, (await InScopeAsync(factory, services => BackupsAdmin.OpenAsync(services, coAdmin, upload, Passphrase, Ct))).Error!.Status);
        }

        using var page = await adminClient.GetAsync(new Uri("/admin/backups", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Backup &amp; restore", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        // Without confirming it's them, nobody gets a ticket; with it, the ticket works once and the backup stays.
        var (none, refused) = await InScopeAsync(factory, services => BackupsAdmin.DownloadBackupAsync(services, admin, backup!.Name, null, Ct));
        Assert.Null(none);
        Assert.Equal("stepup.needs-2fa", refused!.Code);
        var (ticket, _) = await InScopeAsync(factory, services => BackupsAdmin.DownloadBackupAsync(services, admin, backup!.Name, Confirmed.Again(services, admin), Ct));
        using (var other = await coAdminClient.GetAsync(new Uri($"/api/backups/exports/{ticket}", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        }

        using var file = await adminClient.GetAsync(new Uri($"/api/backups/exports/{ticket}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains(await factory.AuditAsync("database.backup.download"), a => a.UserId == admin.Id && a.Detail == $"Backup {backup!.Name}");
        await file.Content.ReadAsByteArrayAsync(Ct);
        using var again = await adminClient.GetAsync(new Uri($"/api/backups/exports/{ticket}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.True(File.Exists(Path.Combine(factory.DataPath, DatabaseSetup.BackupFolderName, backup!.Name)));
    }

    [Fact]
    public async Task The_backup_list_names_an_older_database_by_its_date_and_its_times_are_not_tab_stops()
    {
        var (admin, adminClient) = await AdminAsync(factory, "backup-list-words");
        using var disposeClient = adminClient;
        Assert.Null((await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct))).Error);
        var (folder, current) = await factory.QueryAsync(db => Task.FromResult((DatabaseBackups.Folder(db), db.Database.GetMigrations().Last())));
        // The copy taken before an update, a while ago: its database is older than this install's.
        var older = Path.Combine(folder, "homeport-20200101000000.db");
        await File.WriteAllTextAsync(older, "an older copy", Ct);
        new BackupNote(BackupNote.Automatic, "0.9.0", "20261219172220_AddApiTokens").Write(older);

        string html;
        try
        {
            html = await adminClient.GetStringAsync(new Uri("/admin/backups", UriKind.Relative), Ct);
        }
        finally
        {
            File.Delete(older);
            File.Delete(BackupNote.PathFor(older));
        }

        Assert.Contains("database version 2026-12-19 17:22", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"database version {DatabaseFacts.VersionName(current)}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("AddApiTokens", html, StringComparison.Ordinal);
        Assert.DoesNotContain(current[(current.IndexOf('_', StringComparison.Ordinal) + 1)..], html, StringComparison.Ordinal);
        Assert.Contains("class=\"hp-access-time\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("tabindex=\"0\" class=\"hp-access-time\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scheduled_backups_run_when_due_and_only_the_newest_are_kept()
    {
        var admin = await AdminCallerAsync("backup-schedule");
        Assert.Equal(422, (await InScopeAsync(factory, services =>
            BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings { Schedule = "hourly" }, Ct)))!.Status);
        Assert.Null(await InScopeAsync(factory, services =>
            BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings { Schedule = BackupSettings.Daily, KeepLast = 2 }, Ct)));

        // The tests share a database: no run of another one counts here.
        await InScopeAsync(factory, services => SaveLastRunAsync(services, null));
        var first = await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct));
        var second = await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct));
        await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));

        Assert.NotNull(first);
        Assert.Null(second);
        var rows = await factory.QueryAsync(db => Task.FromResult(BackupCatalog.List(db)));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(BackupNote.Manual, row.Note.Kind));

        // The retention deleted the scheduled backup, but the run is remembered, so the next one isn't due yet.
        Assert.Null(await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct)));
        var state = await InScopeAsync(factory, services => BackupScheduleState.ReadAsync(services.GetRequiredService<SettingsStore>(), Ct));
        Assert.NotNull(state.LastRun);
        Assert.NotEmpty(await factory.AuditAsync("database.backup.prune"));
        Assert.Contains(await factory.AuditAsync("database.backup.settings"), a => a.Detail == "Backups: schedule daily, keep 2");

        await InScopeAsync(factory, services => BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings(), Ct));
    }

    [Fact]
    public async Task A_last_run_or_a_backup_from_a_clock_that_ran_ahead_doesnt_stop_scheduled_backups()
    {
        var admin = await AdminCallerAsync("backup-clock");
        Assert.Null(await InScopeAsync(factory, services =>
            BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings { Schedule = BackupSettings.Daily, KeepLast = 1 }, Ct)));
        var folder = await factory.QueryAsync(db => Task.FromResult(Directory.CreateDirectory(DatabaseBackups.Folder(db)).FullName));
        var ahead = Path.Combine(folder, $"homeport-{DateTime.UtcNow.AddDays(40).ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}.db");
        await File.WriteAllTextAsync(ahead, "", Ct);
        new BackupNote(BackupNote.Scheduled, null, null).Save(ahead);
        try
        {
            foreach (var lastRun in new DateTime?[] { DateTime.UtcNow.AddDays(40), null })
            {
                await InScopeAsync(factory, services => SaveLastRunAsync(services, lastRun));

                var made = await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct));

                Assert.NotNull(made);
                // The retention of one keeps it: the backup from the future isn't the newest.
                Assert.True(File.Exists(Path.Combine(folder, made)));
                Assert.True(File.Exists(ahead));
                var state = await InScopeAsync(factory, services => BackupScheduleState.ReadAsync(services.GetRequiredService<SettingsStore>(), Ct));
                Assert.InRange(state.LastRun!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
                Assert.Null(await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct)));
                File.Delete(Path.Combine(folder, made));
            }

            // A few minutes are only the clock being set: that run counts.
            await InScopeAsync(factory, services => SaveLastRunAsync(services, DateTime.UtcNow.AddMinutes(3)));
            Assert.Null(await InScopeAsync(factory, services => BackupScheduler.RunDueAsync(services, Ct)));
        }
        finally
        {
            File.Delete(ahead);
            File.Delete(BackupNote.PathFor(ahead));
            await InScopeAsync(factory, services => SaveLastRunAsync(services, null));
            await InScopeAsync(factory, services => BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings(), Ct));
        }
    }

    private static async Task<bool> SaveLastRunAsync(IServiceProvider services, DateTime? lastRun)
    {
        await services.GetRequiredService<SettingsStore>().SaveAsync(BackupScheduleState.Section, new BackupScheduleState { LastRun = lastRun }, Ct);
        return true;
    }

    [Fact]
    public async Task An_export_this_install_could_not_restore_is_refused_with_what_to_do()
    {
        _ = factory.Services;
        var limits = new (string Expected, Func<Task> Export)[]
        {
            ("accepts at most", () => ExportWithAsync(maxEntries: 1)),
            ("unpacks at most", () => ExportWithAsync(maxBytes: 1024)),
            ("uploads of at most", () => ExportWithAsync(maxArchiveBytes: 100)),
        };

        foreach (var (expected, export) in limits)
        {
            var refused = await Assert.ThrowsAsync<BackupArchiveException>(export);
            Assert.Contains(expected, refused.Message, StringComparison.Ordinal);
            Assert.Contains("try again", refused.Message, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(factory.DataPath, BackupFolders.WorkFolderName), "export-*"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(factory.DataPath, BackupFolders.WorkFolderName), "snapshot-*"));
    }

    [Fact]
    public async Task Each_export_and_restore_asks_the_admin_to_confirm_its_them()
    {
        using var data = new TempDirectory();
        using var app = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] };
        var (admin, client) = await AdminAsync(app, "confirming-admin");
        using var disposeClient = client;
        Task<(ExportReady? Export, AdminError? Error)> ExportAsync(bool confirm) => InScopeAsync(app, services =>
            BackupsAdmin.ExportAsync(services, admin, Passphrase, Passphrase, false, confirm ? Confirmed.Again(services, admin) : null, Ct));

        Assert.Equal("stepup.needs-2fa", (await ExportAsync(confirm: false)).Error?.Code);
        Assert.Empty(await app.AuditAsync("database.export"));
        // A passphrase that won't do leaves the confirmation for the next try; an export uses it up.
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await InScopeAsync(app, services =>
            BackupsAdmin.ExportAsync(services, admin, Passphrase, null, false, Confirmed.Again(services, admin), Ct))).Error?.Status);
        var (export, error) = await ExportAsync(confirm: false);
        Assert.Null(error);
        Assert.Equal("stepup.needs-2fa", (await ExportAsync(confirm: false)).Error?.Code);

        using var download = await client.GetAsync(new Uri($"/api/backups/exports/{export!.Ticket}", UriKind.Relative), Ct);
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(await download.Content.ReadAsStreamAsync(Ct), Ct);
        Assert.Null((await InScopeAsync(app, services => BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct))).Error);
        Assert.True((await InScopeAsync(app, services => BackupsAdmin.RehearseAsync(services, admin, upload, Ct))).Report!.Passed);
        Assert.Equal("stepup.needs-2fa", (await InScopeAsync(app, services => BackupsAdmin.StageAsync(services, admin, upload, null, Ct))).Error?.Code);
        Assert.Null(PendingRestore.Read(data.Path));

        Assert.Null((await InScopeAsync(app, services => BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct))).Error);
        Assert.NotNull(PendingRestore.Read(data.Path));
    }

    [Fact]
    public async Task An_export_needs_the_passphrase_typed_twice()
    {
        var admin = await AdminCallerAsync("export-confirm");

        var (export, error) = await InScopeAsync(factory, services => BackupsAdmin.ExportAsync(services, admin, Passphrase, null, false, null, Ct));

        Assert.Null(export);
        Assert.Equal("The two passphrases aren't the same.", error!.Message);
        Assert.Equal("The two passphrases aren't the same.", BackupExport.CheckPassphrase(Passphrase, null));
        Assert.Null(BackupExport.CheckPassphrase(Passphrase, Passphrase));
    }

    [Fact]
    public void The_settings_form_keeps_edits_made_while_saving_and_takes_the_submitted_copy_as_saved()
    {
        var form = new BackupSettingsForm();
        form.Load(new BackupSettings { Schedule = BackupSettings.Off, KeepLast = 14 });
        Assert.False(form.IsDirty);

        form.Settings.KeepLast = 5;
        var submitted = form.Submit();
        form.Settings.Schedule = BackupSettings.Daily;
        form.Saved(submitted);

        Assert.True(form.IsDirty);
        Assert.Equal(BackupSettings.Daily, form.Settings.Schedule);
        form.Discard();
        Assert.Equal((BackupSettings.Off, 5), (form.Settings.Schedule, form.Settings.KeepLast));
        Assert.False(form.IsDirty);
    }

    [Fact]
    public async Task An_image_with_a_device_name_refuses_the_export_instead_of_being_left_out()
    {
        using var data = new TempDirectory();
        var tabs = Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName;

        // Windows only makes such a file through the \\?\ prefix; Linux, where an import can produce one, doesn't mind.
        var image = Path.Combine(tabs, "CON.png");
        await File.WriteAllTextAsync(OperatingSystem.IsWindows() ? @"\\?\" + image : image, "synthetic image", Ct);
        try
        {
            var refused = await Assert.ThrowsAsync<BackupArchiveException>(() =>
                BackupExport.CreateAsync(factory.DatabasePath, data.Path, Passphrase, includeKeyRing: false, TimeProvider.System, Ct, BackupCrypto.MinIterations));

            Assert.Contains("images/tabs/CON.png", refused.Message, StringComparison.Ordinal);
            Assert.Contains("try again", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(OperatingSystem.IsWindows() ? @"\\?\" + image : image);
        }
    }

    [Fact]
    public async Task An_image_removed_while_the_snapshot_is_taken_refuses_the_export()
    {
        using var data = new TempDirectory();
        var tabs = Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName;
        var image = Path.Combine(tabs, "upload-background.png");
        await File.WriteAllTextAsync(image, "synthetic image", Ct);
        var database = Path.Combine(data.Path, DatabaseSetup.DatabaseFileName);

        // The shared host only puts its database in place when it starts, and this test may be the class's first.
        _ = factory.Services;
        await DatabaseBackups.BackUpAsync(factory.DatabasePath, database, TimeProvider.System, Ct);

        // Another connection holds the database, so the snapshot waits (on the clock below) and tries again; meanwhile
        // the image goes, as if an admin removed it right after the snapshot read the setting that names it.
        using var holder = new SqliteConnection($"Data Source={database};Pooling=False");
        holder.Open();
        Execute(holder, "PRAGMA journal_mode = DELETE; BEGIN EXCLUSIVE;");
        var time = new OnFirstTimer(() =>
        {
            File.Delete(image);
            Execute(holder, "COMMIT;");
            holder.Dispose();
        });

        var refused = await Assert.ThrowsAsync<BackupArchiveException>(() =>
            BackupExport.CreateAsync(database, data.Path, Passphrase, includeKeyRing: false, time, Ct, BackupCrypto.MinIterations));

        Assert.Contains("removed while the export", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(data.Path, BackupFolders.WorkFolderName), "export-*"));
    }

    [Fact]
    public async Task A_backup_that_cannot_be_deleted_is_an_admin_error_not_a_crash()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "root deletes from read-only folders");
        var admin = await AdminCallerAsync("backup-delete-blocked");
        var (backup, _) = await InScopeAsync(factory, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        var folder = await factory.QueryAsync(db => Task.FromResult(DatabaseBackups.Folder(db)));
        var path = Path.Combine(folder, backup!.Name);

        // Windows doesn't delete a file that's open; elsewhere a read-only folder stops it (not for root, who can).
        AdminError? error;
        if (OperatingSystem.IsWindows())
        {
            using var open = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            error = await InScopeAsync(factory, services => BackupsAdmin.DeleteBackupAsync(services, admin, backup.Name, Ct));
        }
        else
        {
            var mode = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                error = await InScopeAsync(factory, services => BackupsAdmin.DeleteBackupAsync(services, admin, backup.Name, Ct));
            }
            finally
            {
                File.SetUnixFileMode(folder, mode);
            }
        }

        Assert.Equal(StatusCodes.Status500InternalServerError, error!.Status);
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(await factory.AuditAsync("database.backup.delete"), a => a.Detail == $"Backup {backup.Name}");
        Assert.Null(await InScopeAsync(factory, services => BackupsAdmin.DeleteBackupAsync(services, admin, backup.Name, Ct)));
    }

    [Fact]
    public async Task Backups_through_the_compat_route_are_audited_and_pruned_like_the_pages()
    {
        using var data = new TempDirectory();
        using var own = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] };
        var (admin, client) = await AdminAsync(own, "compat-retention");
        using var disposeClient = client;
        Assert.Null(await InScopeAsync(own, services => BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings { KeepLast = 1 }, Ct)));

        var first = await CompatCalls.PostAsync(client, "/api/v2/backup", new { });
        var second = await CompatCalls.PostAsync(client, "/api/v2/backup", new { });

        first.AssertSuccess("Backup created");
        second.AssertSuccess("Backup created");
        var kept = Assert.Single(await own.QueryAsync(db => Task.FromResult(DatabaseBackups.List(db))));
        Assert.Equal(second.Data.GetProperty("name").GetString(), kept.Name);
        Assert.Equal(2, (await own.AuditAsync("database.backup")).Count(a => a.UserId == admin.Id));
        Assert.Contains(await own.AuditAsync("database.backup.prune"), a => a.UserId == admin.Id && a.Detail!.Contains(first.Data.GetProperty("name").GetString()!, StringComparison.Ordinal));
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Runs an action when the first timer is made (a retry's wait), then lets the timers run as usual.
    private sealed class OnFirstTimer(Action action) : TimeProvider
    {
        private Action? _action = action;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref _action, null)?.Invoke();
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task The_newest_safety_copy_from_before_a_restore_is_kept_out_of_the_retention_until_a_newer_one()
    {
        using var data = new TempDirectory();
        using var own = new HomePortFactory { Settings = [("HomePort:DataPath", data.Path)] };
        var (admin, client) = await AdminAsync(own, "safety-copy-admin");
        using var disposeClient = client;
        Assert.Null(await InScopeAsync(own, services => BackupsAdmin.SaveSettingsAsync(services, admin, new BackupSettings { KeepLast = 1 }, Ct)));
        var folder = Directory.CreateDirectory(await own.QueryAsync(db => Task.FromResult(DatabaseBackups.Folder(db)))).FullName;
        var olderCopy = await PlantAsync(folder, new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc), BackupNote.BeforeRestore);
        var safetyCopy = await PlantAsync(folder, new DateTime(2020, 1, 2, 12, 0, 0, DateTimeKind.Utc), BackupNote.BeforeRestore);
        var manual = await PlantAsync(folder, new DateTime(2020, 1, 3, 12, 0, 0, DateTimeKind.Utc), BackupNote.Manual);

        // A note that can't be read could be a safety copy's: the retention leaves that backup alone.
        var unreadable = await PlantAsync(folder, new DateTime(2019, 6, 1, 12, 0, 0, DateTimeKind.Utc), BackupNote.Manual);
        await File.WriteAllTextAsync(BackupNote.PathFor(Path.Combine(folder, unreadable)), "{ not json", Ct);

        var (made, _) = await InScopeAsync(own, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));

        // Keep the newest one, plus the newest safety copy on top; the older safety copy follows the retention.
        Assert.Equal([made!.Name, safetyCopy, unreadable], (await own.QueryAsync(db => Task.FromResult(BackupCatalog.List(db)))).Select(b => b.Name));
        Assert.False(File.Exists(Path.Combine(folder, olderCopy)));
        Assert.False(File.Exists(Path.Combine(folder, manual)));
        var html = await client.GetStringAsync(new Uri("/admin/backups", UriKind.Relative), Ct);
        Assert.Contains(">Thu 2 Jan 2020</time>, kept until the next restore", html, StringComparison.Ordinal);
        Assert.Contains("Safety copy from before the restore on <time", html, StringComparison.Ordinal);

        // A newer restore's copy takes its place, and the one it replaced is pruned like any other.
        var newerCopy = await PlantAsync(folder, new DateTime(2020, 1, 4, 12, 0, 0, DateTimeKind.Utc), BackupNote.BeforeRestore);
        var (next, _) = await InScopeAsync(own, services => BackupsAdmin.CreateBackupAsync(services, admin, Ct));
        Assert.Equal([next!.Name, newerCopy, unreadable], (await own.QueryAsync(db => Task.FromResult(BackupCatalog.List(db)))).Select(b => b.Name));

        // An admin can still delete it by hand.
        Assert.Null(await InScopeAsync(own, services => BackupsAdmin.DeleteBackupAsync(services, admin, newerCopy, Ct)));
        Assert.False(File.Exists(Path.Combine(folder, newerCopy)));
    }

    // A backup file with its note, made at a given time. Its file time is a later copy's, as after moving the data folder:
    // the order and the dates shown come from the name.
    private static async Task<string> PlantAsync(string folder, DateTime time, string kind)
    {
        var name = $"homeport-{time.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}.db";
        var path = Path.Combine(folder, name);
        await File.WriteAllTextAsync(path, "synthetic backup", Ct);
        File.SetLastWriteTimeUtc(path, new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc));
        new BackupNote(kind, "test", null).Write(path);
        return name;
    }

    private Task<(string Path, BackupManifest Manifest)> ExportWithAsync(int maxEntries = BackupArchive.MaxEntries, long maxBytes = BackupArchive.MaxExtractedBytes, long maxArchiveBytes = RestoreUpload.MaxArchiveBytes) =>
        BackupExport.CreateAsync(factory.DatabasePath, factory.DataPath, Passphrase, includeKeyRing: false, TimeProvider.System, Ct, BackupCrypto.MinIterations,
            maxEntries, maxBytes, maxArchiveBytes);

    private async Task<byte[]> ExportBytesAsync()
    {
        var (path, _) = await BackupExport.CreateAsync(factory.DatabasePath, factory.DataPath, Passphrase, includeKeyRing: false, TimeProvider.System, Ct, BackupCrypto.MinIterations);
        try
        {
            return await File.ReadAllBytesAsync(path, Ct);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<(CurrentUser Admin, HttpClient Client)> AdminAsync(HomePortFactory on, string name)
    {
        var user = await on.AddUserAsync(name, GroupLevels.Admin);
        var client = await on.SignedInClientAsync(user);
        var session = await on.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        return (new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session), client);
    }

    private async Task<CurrentUser> AdminCallerAsync(string name)
    {
        var (admin, client) = await AdminAsync(factory, name);
        client.Dispose();
        return admin;
    }

    private Task<string> SessionOfAsync(User user) =>
        factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));

    private static async Task<T> InScopeAsync<T>(HomePortFactory on, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = on.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private static async Task InScopeAsync(HomePortFactory on, Func<IServiceProvider, Task> work)
    {
        await using var scope = on.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }
}
