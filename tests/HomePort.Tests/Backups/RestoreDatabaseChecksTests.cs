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
    public void Only_a_new_server_takes_the_archives_tokens_as_they_were(string current, int revoked)
    {
        const string Schema = """
            CREATE TABLE ApiTokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, AllowedNetworks TEXT, Expires TEXT, Revoked TEXT);
            CREATE TABLE Users (Id INTEGER, Created TEXT);
            CREATE TABLE AuditLog (Action TEXT);
            """;
        using var archive = new TempDirectory();
        using var server = new TempDirectory();
        var restored = Database(archive, Schema + """
            INSERT INTO Users VALUES (1, '2026-12-01 00:00:00');
            INSERT INTO ApiTokens VALUES (1, 'hash', 'read', NULL, '2027-06-01 00:00:00', NULL);
            """);

        Assert.Equal(revoked, RestoredTokens.Reconcile(restored, Database(server, Schema + current), DateTime.UtcNow));
        Assert.Equal((long)revoked, Scalar(restored, "SELECT COUNT(*) FROM ApiTokens WHERE Revoked IS NOT NULL"));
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
            CREATE TABLE ApiTokens (Id INTEGER, TokenHash TEXT, Scopes TEXT, AllowedNetworks TEXT, Expires TEXT, Revoked TEXT);
            INSERT INTO ApiTokens VALUES (1, 'limited', 'read', '192.168.1.0/24', '2027-06-01 00:00:00', NULL), (2, 'free', 'read', NULL, '2027-06-01 00:00:00', NULL);
            """);

        Assert.Equal(1, RestoredTokens.Reconcile(restored, current, DateTime.UtcNow));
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
    [InlineData("mail", """{"host":null}""", "Host")]
    public void Settings_with_nulls_where_a_value_is_needed_are_refused_naming_where(string section, string json, string where)
    {
        using var temp = new TempDirectory();
        var path = SettingsDatabase(temp, [(section, json)]);

        var problem = Assert.Single(SettingsCheck.Problems(path));

        Assert.Contains($"'{section}'", problem, StringComparison.Ordinal);
        Assert.Contains($".{where})", problem, StringComparison.Ordinal);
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
