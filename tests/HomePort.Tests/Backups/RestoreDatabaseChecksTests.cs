using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Backups;
using HomePort.Web.Gate.Proxy;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Backups;

/// <summary>What a restore checks in an archive's database before it's swapped in: the sign-in tables and the settings.</summary>
public sealed class RestoreDatabaseChecksTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Sign_in_tables_are_found_whatever_their_case_and_emptied()
    {
        using var temp = new TempDirectory();
        var path = Database(temp, """
            CREATE TABLE sessions (Id TEXT); INSERT INTO sessions VALUES ('old session');
            CREATE TABLE ACCOUNTTOKENS (Id TEXT); INSERT INTO ACCOUNTTOKENS VALUES ('old link');
            CREATE TABLE GateHandshakeCodes (Id TEXT); INSERT INTO GateHandshakeCodes VALUES ('old code');
            CREATE TABLE AgentPlans (Id TEXT); INSERT INTO AgentPlans VALUES ('pl_approved');
            CREATE TABLE IdempotencyKeys (Id TEXT); INSERT INTO IdempotencyKeys VALUES ('old answer');
            """);

        PendingRestore.ClearSignIns(path);

        foreach (var table in new[] { "Sessions", "AccountTokens", "GateHandshakeCodes", "AgentPlans", "IdempotencyKeys" })
        {
            Assert.Equal(0L, Scalar(path, $"SELECT COUNT(*) FROM \"{table}\""));
        }
    }

    [Fact]
    public void Admin_high_tokens_do_not_come_back_from_an_archive()
    {
        using var temp = new TempDirectory();
        var path = Database(temp, """
            CREATE TABLE ApiTokens (Id INTEGER, Scopes TEXT);
            INSERT INTO ApiTokens VALUES (1, 'read admin:high'), (2, 'admin:high'), (3, 'read config:plan'), (4, 'admin');
            """);

        PendingRestore.ClearSignIns(path);

        Assert.Equal(2L, Scalar(path, "SELECT COUNT(*) FROM ApiTokens"));
        Assert.Equal(0L, Scalar(path, "SELECT COUNT(*) FROM ApiTokens WHERE Id IN (1, 2)"));
    }

    [Fact]
    public void Apply_without_approval_is_off_after_a_restore()
    {
        using var temp = new TempDirectory();
        var path = Database(temp, """
            CREATE TABLE ApiTokens (Id INTEGER, Scopes TEXT, TrustedSince TEXT);
            INSERT INTO ApiTokens VALUES (1, 'read config:plan', '2026-12-29 00:00:00'), (2, 'read', NULL);
            """);

        PendingRestore.ClearSignIns(path);

        Assert.Equal(2L, Scalar(path, "SELECT COUNT(*) FROM ApiTokens WHERE TrustedSince IS NULL"));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("INSERT INTO Users VALUES (1, '2027-01-01 00:00:00');", 0)]
    [InlineData("INSERT INTO Users VALUES (1, '2026-12-01 00:00:00');", 1)]
    [InlineData("INSERT INTO AuditLog VALUES ('apitoken.clear');", 1)]
    [InlineData("INSERT INTO ApiTokens VALUES (1, 'another', 'read', NULL, '2027-06-01 00:00:00', NULL);", 1)]
    [InlineData("", 0, "somebody else's key")]
    [InlineData("", 1, "the archive's key")]
    [InlineData("", 1, "a key of its secrets")]
    [InlineData("", 0, "a backup of nothing")]
    [InlineData("", 1, "a backup with the account")]
    [InlineData("", 1, "a damaged backup")]
    [InlineData("", 1, "a replaced database")]
    [InlineData(null, 0)]
    [InlineData(null, 1, "the archive's key")]
    [InlineData(null, 1, "a backup with the account")]
    public void Only_a_new_server_takes_the_archives_tokens_as_they_were(string? current, int revoked, string? found = null)
    {
        const string Schema = """
            CREATE TABLE ApiTokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, AllowedNetworks TEXT, Expires TEXT, Revoked TEXT);
            CREATE TABLE Users (Id INTEGER, Created TEXT);
            CREATE TABLE AuditLog (Action TEXT);
            """;
        const string Account = "INSERT INTO Users VALUES (1, '2026-12-01 00:00:00');";
        using var archive = new TempDirectory();
        using var server = new TempDirectory();
        var (archived, secrets) = (Guid.NewGuid(), Guid.NewGuid());
        var secret = System.Buffers.Text.Base64Url.EncodeToString([9, 240, 201, 240, .. secrets.ToByteArray(), .. new byte[40]]);
        var restored = Database(archive, Schema + Account + $"""
            INSERT INTO ApiTokens VALUES (1, 'hash', 'read', NULL, '2027-06-01 00:00:00', NULL);
            CREATE TABLE Secrets (Name TEXT, ProtectedValue TEXT); INSERT INTO Secrets VALUES ('a', '{secret}'), ('b', 'not one');
            """);
        var archiveKeys = Directory.CreateDirectory(Path.Combine(archive.Path, "files", "keys")).FullName;
        File.WriteAllText(Path.Combine(archiveKeys, $"key-{archived:D}.xml"), "<key/>");
        var keys = Directory.CreateDirectory(Path.Combine(server.Path, "keys")).FullName;
        var backup = Path.Combine(Directory.CreateDirectory(Path.Combine(server.Path, DatabaseSetup.BackupFolderName)).FullName, "homeport-20261201000000.db");
        var previous = Path.Combine(Directory.CreateDirectory(Path.Combine(server.Path, BackupFolders.PreviousFolderName, "20261201000000")).FullName, DatabaseSetup.DatabaseFileName);
        switch (found)
        {
            case "somebody else's key":
                File.WriteAllText(Path.Combine(keys, $"key-{Guid.NewGuid():D}.xml"), "<key/>");
                break;
            case "the archive's key":
                File.WriteAllText(Path.Combine(keys, $"key-{archived:D}.xml"), "<key/>");
                break;
            case "a key of its secrets":
                File.WriteAllText(Path.Combine(keys, $"key-{secrets:D}.xml"), "<key/>");
                break;
            case "a damaged backup":
                File.WriteAllText(backup, "not a database, though it's long enough to be taken for one");
                break;
            case not null:
                using (var other = new TempDirectory())
                {
                    File.Copy(Database(other, Schema + (found == "a backup of nothing" ? "" : Account)), found == "a replaced database" ? previous : backup);
                }

                break;
        }

        var plan = RestoredTokens.Plan.Make(restored, current is null ? null : Database(server, Schema + current), server.Path, archiveKeys);
        plan.Apply(restored, DateTime.UtcNow);

        Assert.Equal(revoked, plan.Revoked.Count);
        Assert.Equal((long)revoked, Scalar(restored, "SELECT COUNT(*) FROM ApiTokens WHERE Revoked IS NOT NULL"));
    }

    [Fact]
    public void A_database_whose_damage_hides_what_it_had_is_no_new_server()
    {
        const string Schema = """
            CREATE TABLE ApiTokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, Expires TEXT, Revoked TEXT);
            CREATE TABLE AuditLog (Action TEXT, Detail TEXT); CREATE INDEX Actions ON AuditLog (Action);
            """;
        using var archive = new TempDirectory();
        using var server = new TempDirectory();
        var restored = Database(archive, Schema + "INSERT INTO ApiTokens VALUES (1, 'hash', 'read', '2027-06-01 00:00:00', NULL);");
        var current = Database(server, Schema);
        Assert.Empty(RestoredTokens.Plan.Make(restored, current, server.Path, archive.Path).Revoked);

        // Everything it's asked still answers: the search for audit entries only needs the index.
        RestoreApplyTests.Damage(current, "AuditLog");
        var plan = RestoredTokens.Plan.Make(restored, current, server.Path, archive.Path);

        Assert.Single(plan.Revoked);
        Assert.StartsWith("This server's database was damaged", plan.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void An_archive_from_before_tokens_had_networks_cant_lift_a_limit()
    {
        using var archive = new TempDirectory();
        using var server = new TempDirectory();
        var restored = Database(archive, """
            CREATE TABLE apitokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, Expires TEXT, Revoked TEXT);
            INSERT INTO apitokens VALUES (1, 'limited', 'read', '2027-06-01 00:00:00', NULL), (2, 'free', 'read', '2027-06-01 00:00:00', NULL);
            """);
        var current = Database(server, """
            CREATE TABLE ApiTokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, AllowedNetworks TEXT, Expires TEXT, Revoked TEXT, UserId INTEGER);
            INSERT INTO ApiTokens VALUES (1, 'limited', 'read', '192.168.1.0/24', '2027-06-01 00:00:00', NULL, 1), (2, 'free', 'read', NULL, '2027-06-01 00:00:00', NULL, 1);
            CREATE TABLE Users (Id INTEGER, GroupId INTEGER); INSERT INTO Users VALUES (1, 0);
            """);

        var plan = RestoredTokens.Plan.Make(restored, current, server.Path, archive.Path);
        plan.Apply(restored, DateTime.UtcNow);

        Assert.Single(plan.Revoked);
        Assert.Equal(1L, Scalar(restored, "SELECT COUNT(*) FROM ApiTokens WHERE TokenHash = 'limited' AND Revoked IS NOT NULL"));
    }

    [Fact]
    public void Tokens_that_never_expire_get_an_end_date_after_a_restore()
    {
        using var temp = new TempDirectory();
        var path = Database(temp, """
            CREATE TABLE ApiTokens (Id INTEGER, Scopes TEXT, Expires TEXT);
            INSERT INTO ApiTokens VALUES (1, 'read', '9999-12-31 00:00:00'), (2, 'read', '2027-06-01 00:00:00');
            """);

        PendingRestore.ClearSignIns(path);

        Assert.Equal(1L, Scalar(path, "SELECT COUNT(*) FROM ApiTokens WHERE Id = 1 AND Expires > datetime('now', '+89 days') AND Expires < datetime('now', '+91 days')"));
        Assert.Equal(1L, Scalar(path, "SELECT COUNT(*) FROM ApiTokens WHERE Id = 2 AND Expires = '2027-06-01 00:00:00'"));
    }

    [Fact]
    public void Two_factor_recovery_codes_are_cleared_and_counted()
    {
        using var temp = new TempDirectory();
        var path = Database(temp, """
            CREATE TABLE users (Id INTEGER, Username TEXT, totprecoverycodes TEXT);
            INSERT INTO users VALUES (1, 'a', 'hash1 hash2'), (2, 'b', NULL), (3, 'c', 'hash3');
            """);

        Assert.Equal(2, PendingRestore.ClearSignIns(path));

        Assert.Equal(0L, Scalar(path, "SELECT COUNT(*) FROM users WHERE totprecoverycodes IS NOT NULL"));
        Assert.Equal(3L, Scalar(path, "SELECT COUNT(*) FROM users WHERE Username IS NOT NULL"));
    }

    [Theory]
    [InlineData("Sessions")]
    [InlineData("sessions")]
    [InlineData("AccountTokens")]
    public void A_sign_in_name_that_is_a_view_refuses_the_archive(string name)
    {
        using var temp = new TempDirectory();
        var path = Database(temp, $"""
            CREATE TABLE Kept (Id TEXT); INSERT INTO Kept VALUES ('old session');
            CREATE VIEW "{name}" AS SELECT * FROM Kept;
            """);

        Assert.Throws<InvalidDataException>(() => PendingRestore.ClearSignIns(path));
        Assert.Equal(1L, Scalar(path, "SELECT COUNT(*) FROM Kept"));
    }

    [Theory]
    [InlineData("gate", """{"lanNetworks":null}""", "LanNetworks")]
    [InlineData("gate", """{"lanNetworks":[null]}""", "LanNetworks[0]")]
    [InlineData("gate", """{"hosts":["portal.example.test",null]}""", "Hosts[1]")]
    [InlineData("securityAlerts", """{"email":null}""", "Email")]
    [InlineData("homepage.plex", """{"url":null}""", "Url")]
    public void Settings_with_nulls_where_a_value_is_needed_are_refused_naming_where(string section, string json, string where)
    {
        using var temp = new TempDirectory();
        var path = SettingsDatabase(temp, [(section, json)]);

        var problem = Assert.Single(SettingsCheck.Problems(path));

        Assert.Contains($"'{section}'", problem, StringComparison.Ordinal);
        Assert.Contains($".{where})", problem, StringComparison.Ordinal);
    }

    /// <summary>Half a character anywhere, or no object at all, also in a section no class reads.</summary>
    [Theory]
    [InlineData("unmapped", """{"\ud800":1}""")]
    [InlineData("unmapped", """{"plugins":[{"name":"\udc00"}]}""")]
    [InlineData("nobodys", """{"nested":{"\ud800":1}}""")]
    [InlineData("unmapped", "null")]
    [InlineData("unmapped", "[]")]
    [InlineData("nobodys", "[{}]")]
    [InlineData("nobodys", "7")]
    [InlineData("gate", "null")]
    [InlineData("homepage.plex", """{"other":"\ud800"}""")]
    [InlineData("signin", """{"title":"Home","\ud800":1}""")]
    public void Settings_with_half_a_character_or_without_fields_are_refused(string section, string json)
    {
        using var temp = new TempDirectory();
        var problem = Assert.Single(SettingsCheck.Problems(SettingsDatabase(temp, [(section, json)])));
        Assert.Contains($"'{section}'", problem, StringComparison.Ordinal);
        Assert.False(SettingsCheck.CanBeRead(section, json));
    }

    /// <summary>What these classes read, the restore takes too: an older HomePort saved a text that was cleared as null.</summary>
    [Theory]
    [InlineData("ldap", """{"enabled":true,"mode":"both","hosts":["ldap://dc.example.com"],"userPrefix":null,"userSuffix":null,"bindUsername":null,"verifyCertificate":true}""")]
    [InlineData("mail", """{"host":null,"port":587}""")]
    [InlineData("oidc.entra", """{"enabled":true,"name":null,"clientId":"homeport"}""")]
    [InlineData("gate", "{}")]
    [InlineData("unmapped", "{}")]
    [InlineData("nobodys", "{}")]
    public void Settings_an_older_version_saved_can_be_restored(string section, string json)
    {
        using var temp = new TempDirectory();
        Assert.Empty(SettingsCheck.Problems(SettingsDatabase(temp, [(section, json)])));
    }

    /// <summary>An empty section never stopped a restore. Where it can't be read, the rehearsal says what happens with it.</summary>
    [Fact]
    public void Every_section_may_be_empty_and_the_rehearsal_says_which_are_strict_then()
    {
        using var temp = new TempDirectory();
        var sections = SettingsCheck.KnownSections.Select(section => section.Key).Append("oidc.entra").ToList();
        var notes = new List<string>();
        Assert.Empty(SettingsCheck.Problems(SettingsDatabase(temp, [.. sections.Select(section => (section, "{}"))]), notes));

        var strict = sections.Where(section => !SettingsCheck.CanBeRead(section, "{}")).Order(StringComparer.Ordinal).ToList();
        Assert.Contains("ldap", strict);
        Assert.Equal(strict.Select(section => $"'{section}'"), notes.Select(note => note.Split(' ')[3]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_known_section_saved_with_its_defaults_or_real_values_passes()
    {
        using var temp = new TempDirectory();
        var rows = SettingsCheck.KnownSections
            .Select(section => (section.Key, JsonSerializer.Serialize(Activator.CreateInstance(section.First()), section.First(), Json)))
            .Where(row => row.Key != "gate")
            .Append(("gate", """{"proxyEnabled":true,"hosts":["portal.example.test"],"lanNetworks":["10.0.0.0/8"]}"""))
            .ToArray();
        Assert.True(rows.Length > 40);

        Assert.Empty(SettingsCheck.Problems(SettingsDatabase(temp, rows)));
    }

    [Theory]
    [InlineData("""{"proxyEnabled":true,"lanNetworks":null}""")]
    [InlineData("""{"proxyEnabled":true,"lanNetworks":["10.0.0.0/8",null]}""")]
    public async Task The_gate_reads_null_networks_as_off_instead_of_stopping(string json)
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "gate", Json = json, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        var gate = factory.Services.GetRequiredService<GateConfig>();

        await gate.ReloadAsync(TestContext.Current.CancellationToken);

        Assert.Empty(gate.Routes);
        Assert.Contains(factory.Logs.Entries, entry => entry.Message.Contains("settings section gate can't be read", StringComparison.Ordinal));
    }

    private static string SettingsDatabase(TempDirectory temp, (string Name, string Json)[] rows)
    {
        var path = Database(temp, "CREATE TABLE Settings (Name TEXT PRIMARY KEY, Json TEXT NOT NULL, Updated TEXT NOT NULL);");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        foreach (var (name, json) in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Settings VALUES ($name, $json, '2026-01-01')";
            insert.Parameters.AddWithValue("$name", name);
            insert.Parameters.AddWithValue("$json", json);
            insert.ExecuteNonQuery();
        }

        return path;
    }

    private static string Database(TempDirectory temp, string sql)
    {
        var path = Path.Combine(temp.Path, $"{Guid.NewGuid():N}.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        return path;
    }

    private static object? Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
