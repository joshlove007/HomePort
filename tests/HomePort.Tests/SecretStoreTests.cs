using System.Text;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class SecretStoreTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public SecretStoreTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public async Task Set_get_and_remove_round_trip()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var cancel = TestContext.Current.CancellationToken;

        await secrets.SetAsync("plex.token", "first-value", cancel);
        await secrets.SetAsync("plex.token", "second-value", cancel);
        Assert.Equal("second-value", await secrets.GetAsync("plex.token", cancel));

        await secrets.RemoveAsync("plex.token", cancel);
        Assert.Null(await secrets.GetAsync("plex.token", cancel));
    }

    [Fact]
    public async Task Submitted_values_follow_the_masked_rule()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var cancel = TestContext.Current.CancellationToken;
        await secrets.SetAsync("ldap.bindPassword", "kept", cancel);

        await secrets.ApplyAsync("ldap.bindPassword", SecretStore.Masked, cancel);
        await secrets.ApplyAsync("ldap.bindPassword", null, cancel);
        Assert.Equal("kept", await secrets.GetAsync("ldap.bindPassword", cancel));

        await secrets.ApplyAsync("ldap.bindPassword", "replaced", cancel);
        Assert.Equal("replaced", await secrets.GetAsync("ldap.bindPassword", cancel));

        await secrets.ApplyAsync("ldap.bindPassword", "", cancel);
        Assert.Null(await secrets.GetAsync("ldap.bindPassword", cancel));
    }

    // Spaces come along when a key is pasted; a password may really start or end with one.
    [Fact]
    public async Task Keys_and_tokens_are_stored_without_the_spaces_around_them_and_passwords_as_typed()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var cancel = TestContext.Current.CancellationToken;
        string[] asTyped =
        [
            "ldap.bindPassword", "sso.seerr.fallbackPassword", "homepage.plex.machineId", "homepage.unifi.password", "homepage.qbittorrent.password",
            "homepage.calendar.ical", "homepage.nzbget.password", "homepage.transmission.password", "homepage.deluge.password", "homepage.rtorrent.password",
            "homepage.utorrent.password", "homepage.jdownloader.password", "homepage.pihole.token", "homepage.adguard.password", "compat.organizrHash",
            "signin.registrationPassword", MailSettings.PasswordSecret, SettingsMap.UnmappedSecretName("someApp.token"),
        ];
        var names = SettingsMap.Secrets.Select(secret => secret.Name)
            .Concat([MailSettings.PasswordSecret, SettingsMap.UnmappedSecretName("someApp.token"), SecurityAlertSettings.WebhookSecretName, SecurityAlertSettings.NtfyTokenName,
                "homepage.homeassistant.token", "homepage.immich.apiKey", "homepage.nextcloud.token"]).ToList();

        Assert.Equal(asTyped.Order(), names.Where(name => SecretStore.Cleaned(name, " a b\n") == " a b\n").Order());
        Assert.All(names.Except(asTyped), name => Assert.Equal("a b", SecretStore.Cleaned(name, " a b\n")));

        await secrets.ApplyAsync("sso.seerr.apiKey", " synthetic\r\n", cancel);
        await secrets.ApplyAsync("ldap.bindPassword", " synthetic ", cancel);
        Assert.Equal(("synthetic", " synthetic "), (await secrets.GetAsync("sso.seerr.apiKey", cancel), await secrets.GetAsync("ldap.bindPassword", cancel)));
        await secrets.ApplyAsync("sso.seerr.apiKey", " ", cancel);
        Assert.False(await secrets.ExistsAsync("sso.seerr.apiKey", cancel));
        await secrets.RemoveAsync("ldap.bindPassword", cancel);
    }

    [Fact]
    public async Task Set_remove_set_works_in_one_scope()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var cancel = TestContext.Current.CancellationToken;

        await secrets.SetAsync("seerr.apiKey", "old", cancel);
        await secrets.RemoveAsync("seerr.apiKey", cancel);
        await secrets.SetAsync("seerr.apiKey", "new", cancel);

        Assert.Equal("new", await secrets.GetAsync("seerr.apiKey", cancel));
    }

    [Fact]
    public async Task Stored_values_are_not_in_the_database_file_in_plain_text()
    {
        const string plaintext = "very-recognisable-api-key-4b1d";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("unifi.password", plaintext, TestContext.Current.CancellationToken);
        }

        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _factory.DatabasePath, _factory.DatabasePath + "-wal" }.Where(File.Exists))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(plaintext, Encoding.UTF8.GetString(buffer.ToArray()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_file_reference_is_read_from_disk_instead_of_the_store()
    {
        using var folder = new TempDirectory();
        var file = Path.Combine(folder.Path, "plex_token");
        await File.WriteAllTextAsync(file, "token-from-docker-secret\n", TestContext.Current.CancellationToken);
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var cancel = TestContext.Current.CancellationToken;
        await secrets.SetAsync("plex.file-test", "stored-value", cancel);

        Assert.Equal("token-from-docker-secret", await secrets.ResolveAsync("plex.file-test", SecretStore.FileReferencePrefix + file, cancel));
        Assert.Equal("stored-value", await secrets.ResolveAsync("plex.file-test", null, cancel));
        Assert.Null(await secrets.ResolveAsync("plex.file-test", SecretStore.FileReferencePrefix + Path.Combine(folder.Path, "missing"), cancel));
        Assert.Null(await secrets.ResolveAsync("plex.file-test", "file:relative/path", cancel));
    }

    [Fact]
    public async Task A_file_reference_homeport_cant_read_counts_as_missing_and_logs_only_name_and_path()
    {
        using var folder = new TempDirectory();
        var file = Path.Combine(folder.Path, "entra_secret");
        await File.WriteAllTextAsync(file, "content-that-must-not-be-logged", TestContext.Current.CancellationToken);
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();

        string? value;
        // Held open exclusively, so reading it fails the way a root-only Docker secret does for a non-root process.
        await using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            value = await secrets.ResolveAsync("oidc.unreadable-test.clientSecret", SecretStore.FileReferencePrefix + file, TestContext.Current.CancellationToken);
        }

        Assert.Null(value);
        var warning = Assert.Single(_factory.Logs.Entries, e => e.Message.Contains("oidc.unreadable-test.clientSecret", StringComparison.Ordinal));
        Assert.Contains(file, warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("content-that-must-not-be-logged", warning.Message, StringComparison.Ordinal);
    }
}
