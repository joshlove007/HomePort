using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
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
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly string[] Suffixes = ["", "-wal", "-shm"];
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

    /// <summary>The archive may have another address for it, so nobody from before is named to that provider (<see cref="OidcConnection"/>).</summary>
    [Fact]
    public async Task A_providers_connection_counts_from_the_restore()
    {
        using var data = new TempDirectory();
        using var foreign = new TempDirectory();
        var start = DateTime.UtcNow;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "sso-admin");
            await before.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("oidc.ship", new OidcProviderSettings { ClientId = "homeport", ConnectionChanged = start.AddDays(-9) }, Ct));
            var (keys, _) = await ForeignRingAsync(foreign.Path, "synthetic-foreign-value", now => (now.AddDays(-3), now.AddYears(1)));
            await StageAsync(before, admin, await ArchiveAsync(data, foreign.Path, keys, DateTime.UtcNow));
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        var provider = await after.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>("oidc.ship", Ct));

        Assert.Equal("homeport", provider.ClientId);
        Assert.InRange(provider.ConnectionChanged!.Value, start, DateTime.UtcNow);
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

        // A start that stops right after re-protecting: the names it couldn't read are in the marker, not only in memory.
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(data.Path, "keys")));
        await using (var provider = services.BuildServiceProvider())
        {
            Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance,
                provider.GetRequiredService<IDataProtectionProvider>(), stopAfter: RestoreStep.SecretsReprotected));
        }

        var marker = PendingRestore.Read(data.Path)!;
        Assert.Equal(RestoreStep.SecretsReprotected, marker.Step);
        Assert.Contains(marker.Warnings!, warning => warning.Contains("lost.token", StringComparison.Ordinal));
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
    public async Task A_trigger_in_the_archive_cannot_keep_old_sign_ins_alive()
    {
        using var data = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "trigger-admin");

            // A planted database whose triggers silently skip the deletes that end sessions and reset links.
            ExecuteSql(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), """"
                CREATE TRIGGER keep_sessions BEFORE DELETE ON Sessions BEGIN SELECT RAISE(IGNORE); END;
                CREATE TRIGGER "keep ""tokens""" BEFORE DELETE ON AccountTokens BEGIN SELECT RAISE(IGNORE); END;
                """");
            Assert.NotEqual(0, await before.QueryAsync(db => db.Sessions.CountAsync(Ct)));

            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            var report = await StageAsync(before, admin, archive);
            Assert.True(report.Passed);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        Assert.Equal(0, await after.QueryAsync(db => db.Sessions.CountAsync(Ct)));
        Assert.Equal(0, await after.QueryAsync(db => db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'trigger'").SingleAsync(Ct)));
    }

    [Fact]
    public async Task Recovery_codes_used_since_the_export_do_not_come_back_and_two_factor_stays_on()
    {
        using var data = new TempDirectory();
        int userId;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "codes-admin");
            var user = await before.AddUserAsync("codes-user", GroupLevels.User);
            userId = user.Id;
            await before.UpdateAsync(async db =>
            {
                (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).TotpRecoveryCodes = "synthetichash1 synthetichash2";
                await db.SaveChangesAsync(Ct);
            });
            await using (var scope = before.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "JBSWY3DPEHPK3PXP", Ct);
            }

            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            var report = await StageAsync(before, admin, archive);
            Assert.Contains(report.Notes, note => note.Contains("recovery codes", StringComparison.Ordinal));
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        Assert.Null(await after.QueryAsync(db => db.Users.Where(u => u.Id == userId).Select(u => u.TotpRecoveryCodes).SingleAsync(Ct)));
        await using (var scope = after.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<SecretStore>().ExistsAsync(PasswordSignIn.TotpSecretName(userId), Ct));
        }

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last!;
        Assert.Contains(outcome.Warnings, warning => warning.Contains("make new recovery codes", StringComparison.Ordinal));
        Assert.Contains("recovery codes", Assert.Single(await after.AuditAsync("database.restore")).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tokens_come_back_only_as_far_as_this_server_still_had_them()
    {
        using var data = new TempDirectory();
        var soon = new DateTime(2027, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var later = soon.AddDays(60);
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "tokens-admin");
            var gone = await before.AddUserAsync("tokens-gone", GroupLevels.Admin);
            ApiToken Token(string name, int userId, string scopes = "read config:plan", string? networks = null, DateTime? expires = null) => new()
            {
                Name = name, TokenHash = ApiToken.HashOf(name), UserId = userId, Scopes = scopes, AllowedNetworks = networks,
                Created = DateTime.UtcNow, Expires = expires ?? later,
            };
            var owner = admin.Id!.Value;
            var endless = Token("endless", owner, networks: "192.168.1.0/24", expires: ApiToken.Never);
            (endless.Kind, endless.OwnerScope) = (ApiToken.KindService, "rigging");
            await before.UpdateAsync(async db =>
            {
                db.ApiTokens.AddRange(Token("same", owner), Token("revoked", owner), Token("cleared", owner), Token("owner deleted", gone.Id),
                    Token("lost a scope", owner), Token("got scopes", owner, "read"), Token("other scopes", owner, "read"),
                    Token("narrowed", owner), Token("widened", owner, networks: "192.168.1.0/24"), Token("moved", owner, networks: "192.168.1.0/24"),
                    Token("shortened", owner), Token("extended", owner, expires: soon), endless);
                await db.SaveChangesAsync(Ct);
            });
            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            var clearedId = await before.QueryAsync(db => db.ApiTokens.Where(t => t.Name == "cleared").Select(t => t.Id).SingleAsync(Ct));
            await before.UpdateAsync(async db =>
            {
                Task Change(string name, Action<ApiToken> change) => db.ApiTokens.SingleAsync(t => t.Name == name, Ct).ContinueWith(t => change(t.Result), Ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                await Change("revoked", t => t.Revoked = DateTime.UtcNow);
                await Change("cleared", t => db.ApiTokens.Remove(t));
                await Change("lost a scope", t => t.Scopes = "read");
                await Change("got scopes", t => t.Scopes = "read config:plan");
                await Change("other scopes", t => t.Scopes = "config:plan");
                await Change("narrowed", t => t.AllowedNetworks = "192.168.1.0/24");
                await Change("widened", t => t.AllowedNetworks = null);
                await Change("moved", t => t.AllowedNetworks = "192.168.2.0/24");
                await Change("shortened", t => t.Expires = soon);
                await Change("extended", t => t.Expires = later);
                await db.SaveChangesAsync(Ct);
                await db.Users.Where(u => u.Id == gone.Id).ExecuteDeleteAsync(Ct);
                // The cleared one's number is used again, by another token.
                var reused = Token("made later", owner);
                reused.Id = clearedId;
                db.ApiTokens.Add(reused);
                await db.SaveChangesAsync(Ct);
            });
            await StageAsync(before, admin, archive);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        var tokens = (await after.QueryAsync(db => db.ApiTokens.AsNoTracking().ToListAsync(Ct))).ToDictionary(t => t.Name);
        Assert.Equal(["cleared", "owner deleted", "revoked"], tokens.Values.Where(t => t.Revoked is not null).Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("made later", tokens.Keys);
        Assert.Equal(("read config:plan", null, later), (tokens["same"].Scopes, tokens["same"].AllowedNetworks, tokens["same"].Expires));
        Assert.Equal("read", tokens["lost a scope"].Scopes);
        Assert.Equal("read", tokens["got scopes"].Scopes);
        Assert.Equal("config:plan", tokens["other scopes"].Scopes);
        Assert.Equal("192.168.1.0/24", tokens["narrowed"].AllowedNetworks);
        Assert.Equal("192.168.1.0/24", tokens["widened"].AllowedNetworks);
        Assert.Equal("192.168.2.0/24", tokens["moved"].AllowedNetworks);
        Assert.Equal(soon, tokens["shortened"].Expires);
        Assert.Equal(soon, tokens["extended"].Expires);
        Assert.InRange(tokens["endless"].Expires, DateTime.UtcNow.AddDays(89), DateTime.UtcNow.AddDays(91));
        Assert.Contains(after.Services.GetRequiredService<RestoreOutcomes>().Last!.Warnings, warning => warning.StartsWith("3 API tokens were revoked", StringComparison.Ordinal));
        Assert.Contains("3 API tokens were revoked", Assert.Single(await after.AuditAsync("database.restore")).Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ApiTokens", true)]
    [InlineData("Users", true)]
    [InlineData("Users", false)]
    public async Task A_damaged_database_is_replaced_all_the_same_and_no_token_works_after_it(string table, bool tokensLeft)
    {
        using var data = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "damaged-admin");
            await AddTokensAsync(before, admin.Id!.Value, "nightly", "backup script");
            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            if (!tokensLeft)
            {
                await before.UpdateAsync(db => db.ApiTokens.ExecuteDeleteAsync(Ct));
            }

            await StageAsync(before, admin, archive);
        }

        SqliteConnection.ClearAllPools();
        Damage(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), table);
        using var after = Factory(data);
        _ = after.Services;

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last;
        Assert.True(outcome is { Applied: true, Problem: null });
        Assert.All(await after.QueryAsync(db => db.ApiTokens.AsNoTracking().ToListAsync(Ct)), token => Assert.NotNull(token.Revoked));
        const string Told = "This server's database was damaged, so HomePort couldn't tell which API tokens still worked. " +
            "2 API tokens from the archive were revoked: \"nightly\", \"backup script\". Anything that uses them needs a new one.";
        Assert.Contains(Told, outcome.Warnings);
        Assert.Contains(Told, Assert.Single(await after.AuditAsync("database.restore")).Detail, StringComparison.Ordinal);
        Assert.Contains(after.Logs.Entries, entry => entry.Message == "Restore: " + Told);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("locked")]
    [InlineData("co-admin")]
    [InlineData("user")]
    [InlineData("deleted")]
    public async Task A_token_its_person_could_not_use_any_more_stays_dead_when_the_restore_brings_the_person_back(string change)
    {
        using var data = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "person-admin");
            var person = await before.AddUserAsync("person-lost", GroupLevels.Admin);
            await AddTokensAsync(before, person.Id, "theirs");
            await AddTokensAsync(before, admin.Id!.Value, "mine");
            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            await before.UpdateAsync(async db =>
            {
                var row = await db.Users.SingleAsync(u => u.Id == person.Id, Ct);
                _ = change switch
                {
                    "disabled" => row.Disabled = true,
                    "locked" => row.Locked = true,
                    "co-admin" => (row.GroupId = GroupLevels.CoAdmin) > 0,
                    "user" => (row.GroupId = GroupLevels.User) > 0,
                    _ => db.Users.Remove(row) is not null,
                };
                await db.SaveChangesAsync(Ct);
            });
            await StageAsync(before, admin, archive);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        var tokens = await after.QueryAsync(db => db.ApiTokens.AsNoTracking().Include(t => t.User).ToDictionaryAsync(t => t.Name, Ct));
        Assert.True(tokens["theirs"].User is { GroupId: GroupLevels.Admin, Disabled: false, Locked: false });
        Assert.NotNull(tokens["theirs"].Revoked);
        Assert.Null(tokens["mine"].Revoked);
        Assert.Contains("1 API token was revoked because it wasn't active on this server before the restore: \"theirs\". Anything that uses it needs a new one.",
            after.Services.GetRequiredService<RestoreOutcomes>().Last!.Warnings);
    }

    [Fact]
    public async Task A_database_moved_away_does_not_make_this_a_new_server()
    {
        using var data = new TempDirectory();
        byte[] archive;
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "moved-admin");
            await AddTokensAsync(before, admin.Id!.Value, "nightly");
            await before.UpdateAsync(async db => await new SecretStore(db, before.Services.GetRequiredService<IDataProtectionProvider>(), TimeProvider.System, before.Services.GetRequiredService<SecretFileRule>(), NullLogger<SecretStore>.Instance)
                .SetAsync("own.token", "synthetic", Ct));
            archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
        }

        SqliteConnection.ClearAllPools();
        foreach (var suffix in Suffixes)
        {
            File.Delete(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName + suffix));
        }

        using (var fresh = Factory(data))
        {
            await StageAsync(fresh, await AdminAsync(fresh, "someone-else"), archive);
        }

        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        Assert.True(after.Services.GetRequiredService<RestoreOutcomes>().Last is { Applied: true });
        Assert.NotNull((await after.QueryAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(Ct))).Revoked);
    }

    [Theory]
    [InlineData("tokens changed, not recorded")]
    [InlineData("copied")]
    [InlineData("database moved aside")]
    [InlineData("swapped, not recorded")]
    [InlineData("swapped")]
    public async Task A_crash_anywhere_around_the_swap_brings_no_token_back_and_still_says_so_once(string crash)
    {
        using var data = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "crash-tokens");
            await AddTokensAsync(before, admin.Id!.Value, "revoked", "kept");
            // An address only the archive has: its note and the one about the token both have to survive the crash.
            await before.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
                AddressSettings.Section, new AddressSettings { Saved = new AddressValues { PublicUrl = "https://archive.example.net" } }, Ct));
            var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
            await before.UpdateAsync(db => db.Settings.Where(s => s.Name == AddressSettings.Section).ExecuteDeleteAsync(Ct));
            await before.UpdateAsync(db => db.ApiTokens.Where(t => t.Name == "revoked").ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Ct));
            await StageAsync(before, admin, archive);
        }

        SqliteConnection.ClearAllPools();
        var stop = crash switch { "tokens changed, not recorded" => RestoreStep.Staged, "swapped" => RestoreStep.Swapped, _ => RestoreStep.Copied };
        Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null, stopAfter: stop));
        var marker = PendingRestore.Read(data.Path)!;
        Assert.Equal(stop, marker.Step);
        SqliteConnection.ClearAllPools();
        var live = Path.Combine(data.Path, DatabaseSetup.DatabaseFileName);
        if (crash is "database moved aside" or "swapped, not recorded")
        {
            foreach (var suffix in Suffixes.Where(suffix => File.Exists(live + suffix)))
            {
                File.Move(live + suffix, Path.Combine(data.Path, BackupFolders.PreviousFolderName, marker.Previous!, DatabaseSetup.DatabaseFileName + suffix));
            }
        }

        if (crash == "swapped, not recorded")
        {
            File.Move(Path.Combine(PendingRestore.Folder(data.Path), "files", BackupArchive.DatabasePath), live);
        }

        using var after = Factory(data);
        _ = after.Services;

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last;
        Assert.True(outcome is { Applied: true, Problem: null });
        var tokens = await after.QueryAsync(db => db.ApiTokens.AsNoTracking().ToDictionaryAsync(t => t.Name, Ct));
        Assert.NotNull(tokens["revoked"].Revoked);
        Assert.Null(tokens["kept"].Revoked);
        Assert.Contains("\"revoked\"", Assert.Single(outcome.Warnings, warning => warning.StartsWith("1 API token was revoked", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("https://archive.example.net", Assert.Single(outcome.Warnings, warning => warning.StartsWith("Address settings aren't restored", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.False(Directory.Exists(PendingRestore.Folder(data.Path)));
    }

    private static Task AddTokensAsync(HomePortFactory on, int userId, params string[] names) =>
        on.UpdateAsync(async db =>
        {
            db.ApiTokens.AddRange(names.Select(name => new ApiToken
            {
                Name = name, TokenHash = ApiToken.HashOf(name), UserId = userId, Scopes = "read", Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(30),
            }));
            await db.SaveChangesAsync(Ct);
        });

    /// <summary>Overwrites the first page of <paramref name="table"/>, as a failing disk could.</summary>
    internal static void Damage(string databasePath, string table)
    {
        long page, size;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Everything into the file itself first.
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA page_size";
            size = (long)command.ExecuteScalar()!;
            command.CommandText = $"SELECT rootpage FROM sqlite_master WHERE type = 'table' AND name = '{table}'";
            page = (long)command.ExecuteScalar()!;
        }

        using var file = File.OpenWrite(databasePath);
        file.Position = (page - 1) * size;
        file.Write([.. Enumerable.Repeat((byte)0xAB, (int)size)]);
    }

    [Fact]
    public async Task An_archive_missing_a_table_HomePort_reads_fails_the_rehearsal()
    {
        using var data = new TempDirectory();
        using var before = Factory(data);
        var admin = await AdminAsync(before, "tables-admin");
        ExecuteSql(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), "DROP TABLE GateHandshakeCodes;");
        var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
        await using var scope = before.Services.CreateAsyncScope();
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(new MemoryStream(archive), Ct);
        Assert.Null((await BackupsAdmin.OpenAsync(scope.ServiceProvider, admin, upload, Passphrase, Ct)).Error);

        var (report, _) = await BackupsAdmin.RehearseAsync(scope.ServiceProvider, admin, upload, Ct);

        Assert.False(report!.Passed);
        Assert.Contains(report.Problems, problem => problem.Contains("no GateHandshakeCodes table", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sessions_view_in_the_archive_fails_the_rehearsal()
    {
        using var data = new TempDirectory();
        using var before = Factory(data);
        var admin = await AdminAsync(before, "view-admin");

        // The sessions HomePort reads would come from a view over a table the clearing doesn't know.
        ExecuteSql(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName),
            "ALTER TABLE Sessions RENAME TO Kept; CREATE VIEW sessions AS SELECT * FROM Kept;");
        var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
        await using var scope = before.Services.CreateAsyncScope();
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(new MemoryStream(archive), Ct);
        Assert.Null((await BackupsAdmin.OpenAsync(scope.ServiceProvider, admin, upload, Passphrase, Ct)).Error);

        var (report, _) = await BackupsAdmin.RehearseAsync(scope.ServiceProvider, admin, upload, Ct);

        Assert.False(report!.Passed);
        Assert.Contains(report.Problems, problem => problem.Contains("views", StringComparison.Ordinal));
        Assert.NotNull((await BackupsAdmin.StageAsync(scope.ServiceProvider, admin, upload, Confirmed.Again(scope.ServiceProvider, admin), Ct)).Error);
    }

    [Fact]
    public async Task Settings_that_do_not_fit_their_class_are_refused_and_do_not_stop_a_running_install()
    {
        using var data = new TempDirectory();
        using var before = Factory(data);
        var admin = await AdminAsync(before, "settings-admin");
        await before.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "gate", Json = "{\"proxyEnabled\":\"bad\"}", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });

        // Valid JSON that doesn't fit GateSettings: the gate and the alerts watcher log it and carry on.
        await before.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(Ct);
        await before.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);
        Assert.Contains(before.Logs.Entries, entry => entry.Message.Contains("settings section gate can't be read", StringComparison.Ordinal));

        var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow);
        await using var scope = before.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(new MemoryStream(archive), Ct);
        Assert.Null((await BackupsAdmin.OpenAsync(services, admin, upload, Passphrase, Ct)).Error);

        var (report, _) = await BackupsAdmin.RehearseAsync(services, admin, upload, Ct);
        Assert.False(report!.Passed);
        Assert.Contains(report.Problems, problem => problem.Contains("'gate'", StringComparison.Ordinal) && problem.Contains("GateSettings", StringComparison.Ordinal));

        // Checked again on the staged files themselves, even after a rehearsal that passed.
        upload.Rehearsal = new RehearsalReport([], [], 0, 0, 0);
        var (marker, error) = await BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct);
        Assert.Null(marker);
        Assert.Contains("'gate'", error!.Message, StringComparison.Ordinal);
        Assert.Null(PendingRestore.Read(data.Path));
    }

    private static void ExecuteSql(string databasePath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
        var marker = PendingRestore.Read(data.Path)!;
        Assert.Equal(RestoreStep.Swapped, marker.Step);

        // Its safety copy is an ordinary backup until a start after the swap notes it as the one to keep.
        Assert.Equal(BackupNote.BeforeFailedRestore, BackupNote.Read(Path.Combine(data.Path, DatabaseSetup.BackupFolderName, marker.SafetyBackup!)).Kind);
        Assert.True(File.Exists(Path.Combine(tabs, "upload-later.png")));
        Assert.True(File.Exists(Path.Combine(data.Path, SecurityAlertState.FileName)));
        SqliteConnection.ClearAllPools();

        // ...and the next one crashed between moving the current tab images aside and moving the restored ones in.
        var aside = Path.Combine(data.Path, BackupFolders.PreviousFolderName, marker.Previous!, "images", "tabs");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        Directory.Move(tabs, aside);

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

        Assert.True(File.Exists(Path.Combine(aside, "upload-later.png")));

        // Carrying on didn't take a second "safety" copy, which would have been of the restored database.
        var safety = Assert.Single(await after.QueryAsync(db => Task.FromResult(BackupCatalog.List(db))), b => b.Note.Kind == BackupNote.BeforeRestore);
        Assert.Equal(outcome!.SafetyBackup, safety.Name);

        // The entry names the restore, so writing it again (a crash before the clean-up) adds nothing.
        Assert.StartsWith($"Restore {marker.RestoreId}: ", Assert.Single(await after.AuditAsync("database.restore")).Detail, StringComparison.Ordinal);
        await using (var scope = after.Services.CreateAsyncScope())
        {
            await BackupsAdmin.AuditOutcomeAsync(scope.ServiceProvider, Ct);
        }

        Assert.Single(await after.AuditAsync("database.restore"));
    }

    [Fact]
    public async Task Restored_files_that_cannot_be_moved_into_place_stop_startup_and_the_next_start_finishes()
    {
        using var data = new TempDirectory();
        var tabs = Directory.CreateDirectory(Path.Combine(data.Path, "images", "tabs")).FullName;
        await StageExportAsync(data, "blocked-files-admin", async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(tabs, "upload-kept.png"), "synthetic image", Ct);
        });

        Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null, stopAfter: RestoreStep.Swapped));
        var marker = PendingRestore.Read(data.Path)!;
        SqliteConnection.ClearAllPools();

        // Something already sits where the current images would be set aside.
        var blocker = Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.PreviousFolderName, marker.Previous!, "images", "tabs")).FullName;
        await File.WriteAllTextAsync(Path.Combine(blocker, "in-the-way.png"), "x", Ct);
        AssertStartupStops(data, "moving the restored images");
        Assert.Equal(RestoreStep.Swapped, PendingRestore.Read(data.Path)!.Step);
        Assert.True(File.Exists(Path.Combine(PendingRestore.Folder(data.Path), "files", "images", "tabs", "upload-kept.png")));

        Directory.Delete(blocker, recursive: true);
        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        Assert.True(after.Services.GetRequiredService<RestoreOutcomes>().Last is { Applied: true });
        Assert.True(File.Exists(Path.Combine(tabs, "upload-kept.png")));
        Assert.False(Directory.Exists(PendingRestore.Folder(data.Path)));
    }

    [Fact]
    public async Task Secrets_that_cannot_be_written_back_stop_startup_and_keep_the_archive_keys_for_the_next_start()
    {
        using var data = new TempDirectory();
        using var foreign = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "blocked-secrets-admin");
            var (keys, protectedValue) = await ForeignRingAsync(foreign.Path, "synthetic-foreign-value", now => (now.AddDays(-3), now.AddYears(1)));
            await AddSecretAsync(before, "foreign.token", protectedValue);

            // The other server's Entra certificate, protected with its key.
            var services = new ServiceCollection();
            services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(foreign.Path));
            await using (var provider = services.BuildServiceProvider())
            {
                var certificate = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(EntraCertificate.Purpose).Protect(RsaPfx());
                await File.WriteAllBytesAsync(Path.Combine(foreign.Path, EntraCertificate.FileName), certificate, Ct);
            }

            var archive = await ArchiveAsync(data, foreign.Path, keys, DateTime.UtcNow, ["keys/" + EntraCertificate.FileName]);
            await StageAsync(before, admin, archive);
        }

        SqliteConnection.ClearAllPools();

        // A folder where the certificate has to go: writing it fails.
        var blocker = Directory.CreateDirectory(Path.Combine(data.Path, "keys", EntraCertificate.FileName)).FullName;
        AssertStartupStops(data, "protecting the restored secrets");
        Assert.Equal(RestoreStep.FilesMoved, PendingRestore.Read(data.Path)!.Step);
        Assert.True(Directory.Exists(Path.Combine(PendingRestore.Folder(data.Path), "files", "keys")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(data.Path, BackupFolders.WorkFolderName), "keyring-*"));

        Directory.Delete(blocker);
        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        var outcome = after.Services.GetRequiredService<RestoreOutcomes>().Last!;
        Assert.True(outcome.Applied);
        Assert.Empty(outcome.Warnings);
        Assert.True(File.Exists(Path.Combine(data.Path, "keys", EntraCertificate.FileName)));
        await using var scope = after.Services.CreateAsyncScope();
        Assert.Equal("synthetic-foreign-value", await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync("foreign.token", Ct));
    }

    [Fact]
    public void Only_a_pkcs12_certificate_with_an_rsa_key_replaces_the_live_one()
    {
        using var folder = new TempDirectory();
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("HomePort").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(folder.Path, "ring")));
        using var provider = services.BuildServiceProvider();
        var live = provider.GetRequiredService<IDataProtectionProvider>();
        var protector = live.CreateProtector(EntraCertificate.Purpose);
        var liveFile = Path.Combine(folder.Path, EntraCertificate.FileName);
        File.WriteAllBytes(liveFile, protector.Protect(RsaPfx()));
        var working = File.ReadAllBytes(liveFile);
        var previous = Directory.CreateDirectory(Path.Combine(folder.Path, "previous")).FullName;
        var archived = Path.Combine(folder.Path, "archived.protected");

        // Bytes that decrypt but aren't a certificate, and a certificate whose key isn't RSA: the working one stays.
        using var ecdsa = ECDsa.Create();
        using var ecCertificate = new CertificateRequest("CN=synthetic", ecdsa, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        foreach (var payload in new[] { "synthetic pfx"u8.ToArray(), ecCertificate.Export(X509ContentType.Pkcs12) })
        {
            File.WriteAllBytes(archived, protector.Protect(payload));
            Assert.False(ArchiveSecrets.Certificate(archived, liveFile, previous, null, live, install: false));
            Assert.False(ArchiveSecrets.Certificate(archived, liveFile, previous, null, live, install: true));
            Assert.Equal(working, File.ReadAllBytes(liveFile));
        }

        // Far too big to be one: not even read.
        File.WriteAllBytes(archived, new byte[ArchiveSecrets.MaxCertificateBytes + 1]);
        Assert.False(ArchiveSecrets.Certificate(archived, liveFile, previous, null, live, install: true));

        File.WriteAllBytes(archived, protector.Protect(RsaPfx()));
        Assert.True(ArchiveSecrets.Certificate(archived, liveFile, previous, null, live, install: true));
        Assert.NotEqual(working, File.ReadAllBytes(liveFile));
        Assert.Equal(working, File.ReadAllBytes(Path.Combine(previous, "keys", EntraCertificate.FileName)));
    }

    [Theory]
    [InlineData("Sessions", "ALTER TABLE Sessions DROP COLUMN Method;")]
    [InlineData("UserIdentifiers", "DROP TABLE UserIdentifiers; CREATE TABLE UserIdentifiers (UserId INTEGER NOT NULL);")]
    [InlineData("UserIdentifiers", "DROP TABLE UserIdentifiers; CREATE TABLE UserIdentifiers (UserId INTEGER NOT NULL, Kind TEXT NOT NULL, Key TEXT NOT NULL, Note TEXT NOT NULL);")]
    public async Task An_archive_whose_table_HomePort_cannot_use_fails_the_rehearsal(string table, string change)
    {
        using var data = new TempDirectory();
        using var before = Factory(data);
        var admin = await AdminAsync(before, "columns-admin");

        // Only in the archive's copy: the live install still needs its tables.
        var archive = await ArchiveAsync(data, data.Path, [], DateTime.UtcNow, changeCopy: change);
        await using var scope = before.Services.CreateAsyncScope();
        using var upload = new RestoreUpload(data.Path);
        await upload.SaveAsync(new MemoryStream(archive), Ct);
        Assert.Null((await BackupsAdmin.OpenAsync(scope.ServiceProvider, admin, upload, Passphrase, Ct)).Error);

        var (report, _) = await BackupsAdmin.RehearseAsync(scope.ServiceProvider, admin, upload, Ct);

        Assert.False(report!.Passed);
        Assert.Contains(report.Problems, problem => problem.Contains($"({table})", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_alerts_checkpoint_that_cannot_be_moved_aside_stops_startup_and_the_next_start_finishes()
    {
        using var data = new TempDirectory();
        using (var before = Factory(data))
        {
            var admin = await AdminAsync(before, "alerts-blocked-admin");
            await StageAsync(before, admin, await ArchiveAsync(data, data.Path, [], DateTime.UtcNow));
            await before.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);
        }

        SqliteConnection.ClearAllPools();
        var checkpoint = Path.Combine(data.Path, SecurityAlertState.FileName);
        Assert.True(File.Exists(checkpoint));
        Assert.Null(await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null, stopAfter: RestoreStep.FilesMoved));
        var previous = Path.Combine(data.Path, BackupFolders.PreviousFolderName, PendingRestore.Read(data.Path)!.Previous!);
        SqliteConnection.ClearAllPools();

        // A folder where the checkpoint has to go: moving it there fails, and the old checkpoint must not stay in use.
        var blocker = Directory.CreateDirectory(Path.Combine(previous, SecurityAlertState.FileName)).FullName;
        AssertStartupStops(data, "moving the security alerts checkpoint");
        Assert.True(PendingRestore.Read(data.Path)!.Step < RestoreStep.AlertsReset);
        Assert.True(File.Exists(checkpoint));

        Directory.Delete(blocker);
        SqliteConnection.ClearAllPools();
        using var after = Factory(data);
        _ = after.Services;

        Assert.True(after.Services.GetRequiredService<RestoreOutcomes>().Last is { Applied: true });
        Assert.True(File.Exists(Path.Combine(previous, SecurityAlertState.FileName)));
        Assert.False(Directory.Exists(PendingRestore.Folder(data.Path)));
    }

    [Fact]
    public void Rolling_a_swap_back_names_every_database_file_it_could_not_put_back()
    {
        using var folder = new TempDirectory();
        var live = Path.Combine(folder.Path, DatabaseSetup.DatabaseFileName);
        var previous = Directory.CreateDirectory(Path.Combine(folder.Path, "previous")).FullName;
        File.WriteAllText(Path.Combine(previous, "homeport.db"), "main");
        File.WriteAllText(Path.Combine(previous, "homeport.db-wal"), "last commits");

        // Something took the WAL's place in the meantime.
        Directory.CreateDirectory(live + "-wal");
        var stuck = PendingRestore.RollBack([(live, Path.Combine(previous, "homeport.db")), (live + "-wal", Path.Combine(previous, "homeport.db-wal"))], previous);

        Assert.Equal(["homeport.db-wal"], stuck);
        Assert.Equal("main", File.ReadAllText(live));
        Assert.Equal("last commits", File.ReadAllText(Path.Combine(previous, "homeport.db-wal")));
    }

    [Fact]
    public async Task A_second_failed_swap_does_not_start_without_the_wal_an_earlier_one_left_aside()
    {
        using var data = new TempDirectory();
        await StageExportAsync(data, "second-swap-admin", () => Task.CompletedTask);
        SqliteConnection.ClearAllPools();

        // What an earlier start left: it copied the database, its swap failed, the database went back but its WAL didn't.
        var marker = PendingRestore.Read(data.Path)! with { Step = RestoreStep.Copied, Previous = "earlier" };
        await File.WriteAllTextAsync(Path.Combine(PendingRestore.Folder(data.Path), PendingRestore.MarkerName),
            JsonSerializer.Serialize(marker, WebJson), Ct);
        var previous = Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.PreviousFolderName, "earlier")).FullName;
        await File.WriteAllTextAsync(Path.Combine(previous, "homeport.db-wal"), "last commits", Ct);

        // This start's swap fails too: something sits where the database would be set aside.
        Directory.CreateDirectory(Path.Combine(previous, "homeport.db"));
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null));

        Assert.Contains("homeport.db-wal", stopped.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName)));
        Assert.Equal(RestoreStep.Copied, PendingRestore.Read(data.Path)!.Step);
        Assert.False(File.Exists(Path.Combine(PendingRestore.Folder(data.Path), PendingRestore.FailedMarkerName)));
    }

    [Fact]
    public async Task A_safety_copy_that_cannot_be_noted_after_the_swap_stops_startup_and_the_next_start_notes_it()
    {
        using var data = new TempDirectory();
        await StageExportAsync(data, "unmarked-copy-admin", () => Task.CompletedTask);
        SqliteConnection.ClearAllPools();

        // The safety copy's note has nowhere to go, so the retention wouldn't know to spare the copy.
        var clock = new FixedTime(new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero));
        var copy = Path.Combine(data.Path, DatabaseSetup.BackupFolderName, "homeport-20310203040506.db");
        var blocked = Directory.CreateDirectory(BackupNote.PathFor(copy)).FullName;
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() => PendingRestore.ApplyAsync(data.Path, clock, NullLogger.Instance, protection: null));

        Assert.Contains("noting homeport-20310203040506.db as the safety copy to keep", stopped.Message, StringComparison.Ordinal);
        Assert.Equal(RestoreStep.Swapped, PendingRestore.Read(data.Path)!.Step);
        Assert.True(File.Exists(copy));

        Directory.Delete(blocked);
        SqliteConnection.ClearAllPools();
        var outcome = await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null);

        Assert.True(outcome is { Applied: true });
        Assert.Equal(BackupNote.BeforeRestore, BackupNote.Read(copy).Kind);
    }

    [Fact]
    public async Task A_restore_that_is_not_applied_leaves_the_last_applied_restores_copy_as_the_one_kept()
    {
        using var data = new TempDirectory();
        await StageExportAsync(data, "failed-swap-admin", () => Task.CompletedTask);
        SqliteConnection.ClearAllPools();

        // The way back from the last restore that was applied, and the copy this one took before its swap failed.
        var backups = Directory.CreateDirectory(Path.Combine(data.Path, DatabaseSetup.BackupFolderName)).FullName;
        var applied = Path.Combine(backups, "homeport-20200101000000.db");
        var thisOne = Path.Combine(backups, "homeport-20200102000000.db");
        await File.WriteAllTextAsync(applied, "synthetic backup", Ct);
        new BackupNote(BackupNote.BeforeRestore, "test", null).Write(applied);
        await File.WriteAllTextAsync(thisOne, "synthetic backup", Ct);
        new BackupNote(BackupNote.BeforeFailedRestore, "test", null).Write(thisOne);

        var marker = PendingRestore.Read(data.Path)! with { Step = RestoreStep.Copied, Previous = "failed", SafetyBackup = Path.GetFileName(thisOne) };
        await File.WriteAllTextAsync(Path.Combine(PendingRestore.Folder(data.Path), PendingRestore.MarkerName), JsonSerializer.Serialize(marker, WebJson), Ct);

        // Something sits where the database would be set aside, so the swap fails and nothing changes.
        Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.PreviousFolderName, "failed", DatabaseSetup.DatabaseFileName));
        var outcome = await PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null);

        Assert.True(outcome is { Applied: false });
        Assert.Equal(BackupNote.BeforeFailedRestore, BackupNote.Read(thisOne).Kind);
        Assert.Equal(BackupNote.BeforeRestore, BackupNote.Read(applied).Kind);
        Assert.True(File.Exists(thisOne));
    }

    [Fact]
    public async Task A_failed_restore_that_cannot_be_marked_failed_stops_startup_instead_of_being_retried_later()
    {
        using var data = new TempDirectory();
        await StageExportAsync(data, "unrenamed-marker-admin", () => Task.CompletedTask);
        SqliteConnection.ClearAllPools();
        var marker = PendingRestore.Read(data.Path)! with { Step = RestoreStep.Copied, Previous = "failed" };
        var markerPath = Path.Combine(PendingRestore.Folder(data.Path), PendingRestore.MarkerName);
        await File.WriteAllTextAsync(markerPath, JsonSerializer.Serialize(marker, WebJson), Ct);

        // The swap fails, and the failed marker can't take the marker's place: run on, the next start would try the
        // restore again after the retention may have pruned this one's safety copy.
        Directory.CreateDirectory(Path.Combine(data.Path, BackupFolders.PreviousFolderName, "failed", DatabaseSetup.DatabaseFileName));
        Directory.CreateDirectory(Path.Combine(PendingRestore.Folder(data.Path), PendingRestore.FailedMarkerName, "in-the-way"));
        var stopped = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PendingRestore.ApplyAsync(data.Path, TimeProvider.System, NullLogger.Instance, protection: null));

        Assert.Contains("couldn't mark it as failed", stopped.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(markerPath));
        Assert.True(File.Exists(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName)));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // A self-signed certificate with an RSA key, as EntraCertificate makes.
    private static byte[] RsaPfx()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=synthetic", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    // Starting HomePort fails with the restore's own message, which names the step.
    private static void AssertStartupStops(TempDirectory data, string step)
    {
        var failing = Factory(data);
        try
        {
            var thrown = Record.Exception(() => failing.Services);
            Assert.NotNull(thrown);
            Assert.Contains($"A restore stopped part way, while {step}", thrown.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                failing.Dispose();
            }
            catch (Exception exception) when (exception is InvalidOperationException or AggregateException)
            {
            }
        }
    }

    // A restore of an export of this data folder, staged by a fresh admin; change runs before the export.
    private static async Task StageExportAsync(TempDirectory data, string adminName, Func<Task> change)
    {
        using var before = Factory(data);
        var admin = await AdminAsync(before, adminName);
        await change();
        var live = Path.Combine(data.Path, DatabaseSetup.DatabaseFileName);
        var (path, _) = await BackupExport.CreateAsync(live, data.Path, Passphrase, includeKeyRing: false, TimeProvider.System, Ct, BackupCrypto.MinIterations);
        var archive = await File.ReadAllBytesAsync(path, Ct);
        File.Delete(path);
        await StageAsync(before, admin, archive);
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

    // An archive of the live database with the given keys from the foreign ring's folder; changeCopy is SQL run on the
    // archive's copy of the database only.
    private static async Task<byte[]> ArchiveAsync(TempDirectory data, string keyFolder, Guid[] keys, DateTime created, string[]? extraKeyFiles = null, string? changeCopy = null)
    {
        var copy = Path.Combine(data.Path, $"archive-{Guid.NewGuid():N}.db");
        // With retries, like the app's own backups: the running test server can hold the database for a moment.
        await HomePort.Web.Compat.DatabaseBackups.BackUpAsync(Path.Combine(data.Path, DatabaseSetup.DatabaseFileName), copy, TimeProvider.System, Ct);
        if (changeCopy is not null)
        {
            ExecuteSql(copy, changeCopy);
        }
        using var archive = new MemoryStream();
        await BackupArchive.WriteAsync(archive, Passphrase, copy,
            [.. keys.Select(id => (KeyEntry(id), Path.Combine(keyFolder, KeyFile(id)))), .. (extraKeyFiles ?? []).Select(entry => (entry, Path.Combine(keyFolder, Path.GetFileName(entry))))],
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
        Assert.Null((await BackupsAdmin.StageAsync(services, admin, upload, Confirmed.Again(services, admin), Ct)).Error);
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
