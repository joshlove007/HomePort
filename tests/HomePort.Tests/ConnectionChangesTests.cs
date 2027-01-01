using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage.Widgets.Ship;
using HomePort.Web.Mail;
using HomePort.Web.Settings;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>A stored or file credential stays with its address on every page that takes one, and the audit log names the address and the file.</summary>
public sealed class ConnectionChangesTests : IAsyncLifetime
{
    private const string Old = "https://old.example.test";
    private const string New = "https://new.example.test";
    private const string Token = "synthetic-metrics-token-0123456789";

    private readonly HomePortFactory _factory = new();
    private CurrentUser _admin = CurrentUser.Guest;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IServiceScopeFactory Scopes => _factory.Services.GetRequiredService<IServiceScopeFactory>();

    public async ValueTask InitializeAsync()
    {
        var user = await _factory.AddUserAsync("connection-admin", GroupLevels.Admin);
        _admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, Guid.NewGuid().ToString("N"));
        await _factory.UpdateAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = _admin.SessionId!, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
    }

    public ValueTask DisposeAsync()
    {
        _factory.Dispose();
        return ValueTask.CompletedTask;
    }

    private string SecretFile(string name)
    {
        Directory.CreateDirectory(_factory.SecretFilesPath);
        var path = Path.Combine(_factory.SecretFilesPath, name);
        File.WriteAllText(path, Token);
        return "file:" + path;
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private Task<string?> SaveShipAsync(ShipSettings form, string? token = null) =>
        InScopeAsync(async services => (await ShipAdmin.SaveAsync(Confirmed.Call(services, _admin), form, token, Ct))?.Message);

    public static TheoryData<string> Pages => ["jellyfin", "seerr-key", "seerr-password", "oidc", "ship"];

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task A_file_stays_with_its_address_until_it_is_set_again(string page)
    {
        var (file, other) = (SecretFile("one"), SecretFile("two"));
        var (save, what, action) = page switch
        {
            "jellyfin" => ((Func<string, string, Task<string?>>)((url, f) => SsoAdmin.SaveJellyfinAsync(Scopes, _admin, new JellyfinSsoSettings { Url = url, ApiKeyFile = f }, null, Confirmed.Passed, Ct)),
                "API key", "sso.jellyfin.update"),
            "seerr-key" => ((url, f) => SsoAdmin.SaveSeerrAsync(Scopes, _admin, new SeerrSsoSettings { Url = url, ApiKeyFile = f }, null, null, Confirmed.Passed, Ct),
                "API key", "sso.seerr.update"),
            "seerr-password" => ((url, f) => SsoAdmin.SaveSeerrAsync(Scopes, _admin, new SeerrSsoSettings { Url = url, FallbackPasswordFile = f }, null, null, Confirmed.Passed, Ct),
                "fallback password", "sso.seerr.update"),
            "oidc" => ((url, f) => OidcAdminActions.SaveProviderAsync(Scopes, _admin, "keycloak",
                    new OidcProviderSettings { ClientId = "homeport", DiscoveryUrl = url + "/.well-known/openid-configuration", ClientSecretFile = f }, null, Confirmed.Passed, Ct),
                "client secret", OidcAdminActions.ProviderAction),
            _ => ((url, f) => SaveShipAsync(new ShipSettings { Url = url, TokenFile = f }), "metrics token", "homepage.update"),
        };

        Assert.Null(await save(Old, file));
        Assert.Null(await save(Old, file));
        var refusal = CredentialBindings.ReenterFile(what);
        Assert.Equal(refusal, await save(New, file));

        // Clearing the address first doesn't get round it, nor does another way of writing the same file.
        if (page != "oidc")
        {
            Assert.Null(await save(string.Empty, file));
            Assert.Equal(refusal, await save(New, " " + file + " "));
            Assert.Null(await save(string.Empty, string.Empty));
            Assert.Null(await save(Old, file));
        }

        // A different file is a new choice; so is the same one once it was cleared.
        Assert.Null(await save(New, other));
        Assert.Null(await save(Old, string.Empty));
        Assert.Null(await save(Old, file));

        var details = (await _factory.AuditAsync(action)).Select(entry => entry.Detail!).ToList();
        Assert.Contains(details, d => d.Contains("; address https://old.example.test/", StringComparison.Ordinal) && d.Contains(" to https://new.example.test/", StringComparison.Ordinal) &&
            d.Contains($"; {what} now read from {other}", StringComparison.Ordinal));
        Assert.Contains(details, d => d.EndsWith($"; {what} no longer read from a file", StringComparison.Ordinal));
        // Saving a provider unchanged writes nothing.
        Assert.Equal(page != "oidc", details.Any(d => !d.Contains("address", StringComparison.Ordinal) && !d.Contains("file", StringComparison.Ordinal)));
        Assert.DoesNotContain(details, d => d.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task App_sign_on_keeps_a_stored_key_only_for_its_address()
    {
        Task<string?> Jellyfin(string url, string? key, bool check = true) =>
            SsoAdmin.SaveJellyfinAsync(Scopes, _admin, new JellyfinSsoSettings { Url = url, DisableCertCheck = !check }, key, Confirmed.Passed, Ct);
        Task<string?> Seerr(string url, string? key, string? password) =>
            SsoAdmin.SaveSeerrAsync(Scopes, _admin, new SeerrSsoSettings { Url = url }, key, password, Confirmed.Passed, Ct);

        Assert.Null(await Jellyfin(Old, "made-up-key"));
        Assert.Contains("API key again", await Jellyfin(New, SecretStore.Masked), StringComparison.Ordinal);
        Assert.Contains("API key again", await Jellyfin(New, null), StringComparison.Ordinal);
        Assert.Contains("API key again", await Jellyfin(Old, SecretStore.Masked, check: false), StringComparison.Ordinal);
        Assert.Null(await Jellyfin(Old + "/", SecretStore.Masked));
        Assert.Null(await Jellyfin(New, "another-made-up-key"));
        Assert.Null(await Jellyfin(Old, string.Empty));

        Assert.Null(await Seerr(Old, "made-up-key", "made-up-password"));
        Assert.Contains("API key again", await Seerr(New, SecretStore.Masked, "typed"), StringComparison.Ordinal);
        Assert.Contains("fallback password again", await Seerr(New, "typed", SecretStore.Masked), StringComparison.Ordinal);
        Assert.Null(await Seerr(New, "typed", string.Empty));
    }

    [Fact]
    public async Task Saving_ship_asks_only_for_another_address_or_token_source()
    {
        Task<AdminError?> Save(ShipSettings form, string? token) =>
            InScopeAsync(services => ShipAdmin.SaveAsync(AdminCall.ForPage(services, _admin), form, token, Ct));
        var file = SecretFile("one");
        Assert.Null(await SaveShipAsync(new ShipSettings { Url = Old }));

        Assert.Equal(ConfirmGroup.Apps, (await Save(new ShipSettings { Url = New }, null))?.Ask?.Group);
        Assert.Equal(ConfirmGroup.Apps, (await Save(new ShipSettings { Url = Old, TokenFile = file }, null))?.Ask?.Group);
        Assert.Equal(ConfirmGroup.Apps, (await Save(new ShipSettings { Url = Old }, Token))?.Ask?.Group);
        // The page sends an empty token field while none is stored.
        Assert.Null(await Save(new ShipSettings { Url = Old + "/", ShowLink = true }, string.Empty));
        Assert.Equal("SHIP settings", (await _factory.AuditAsync("homepage.update")).OrderBy(e => e.Id).Last().Detail);

        Assert.Null(await SaveShipAsync(new ShipSettings { Url = Old }, Token));
        Assert.Null(await Save(new ShipSettings { Url = Old, RefreshMs = 30_000 }, SecretStore.Masked));
        Assert.Equal(ConfirmGroup.Apps, (await Save(new ShipSettings { Url = Old }, string.Empty))?.Ask?.Group);
    }

    [Fact]
    public async Task Mail_names_the_server_and_the_file()
    {
        var file = SecretFile("mail");
        var form = new MailSettings { Host = "smtp.example.test", Port = 465, Security = MailSettings.SecurityTls, FromAddress = "homeport@example.test", PasswordFile = file };
        Assert.Null(await InScopeAsync(services => MailAdmin.SaveAsync(Confirmed.Call(services, _admin), form, null, Ct)));

        var detail = Assert.Single(await _factory.AuditAsync("mail.update")).Detail!;
        Assert.Contains("; server none to smtp.example.test:465 (", detail, StringComparison.Ordinal);
        Assert.EndsWith($"; password now read from {file}", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://name:made-up@app.example.test/base?key=made-up#x", "https://app.example.test/base")]
    [InlineData("", "none")]
    [InlineData("not an address", "one that can't be used")]
    public void An_address_is_named_without_anything_secret(string address, string shown) =>
        Assert.Equal(shown, CredentialBindings.AddressForAudit(address));
}
