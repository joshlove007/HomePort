using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HomePort.Tests;

/// <summary>What HomePort gives the shared accounts code (OwnWaters.Identity), and that its data stays as it was.</summary>
public sealed class SharedIdentityTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public SharedIdentityTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Another value makes what's stored unreadable, or signs people out in the middle of a sign-in.
    [Fact]
    public void The_names_of_stored_and_protected_things_never_change()
    {
        var names = _factory.Services.GetRequiredService<IOptions<OwnWatersIdentityOptions>>().Value.ProtectionNames!;

        Assert.Equal("users.7.totpSecret", names.TotpSecret(7));
        Assert.Equal("users.7.", names.UserSecrets(7));
        Assert.Equal("ldap.bindPassword", names.LdapBindPasswordSecret);
        Assert.Equal("oidc.entra.clientSecret", names.ClientSecret("oidc.entra"));
        Assert.Equal("oidc-entra-client.pfx.protected", names.EntraCertificateFileName);
        Assert.Equal("HomePort.Oidc.EntraCertificate", names.EntraCertificatePurpose);
        Assert.Equal("HomePort.Oidc.State", names.OidcStatePurpose);
        Assert.Equal("HomePort.Oidc.IdTokenHint", names.IdTokenHintPurpose);
        Assert.Equal("HomePort.SignIn.TwoFactorPending", names.TwoFactorPendingPurpose);
        Assert.Equal("HomePort.Totp.Enroll.v2", names.TotpEnrollPurpose);
        Assert.Equal("sso-settings-code", names.SsoSettingsCodePurpose);
        Assert.Equal("link-code", names.LinkCodePurpose);
        Assert.Equal(names.LdapBindPasswordSecret, LdapSettings.BindPasswordSecret);
        Assert.Equal("HomePort.Secrets", SecretStore.Purpose);
        Assert.Equal("***Secure***", SecretStore.Masked);
        Assert.Equal("file:", SecretStore.FileReferencePrefix);
    }

    [Fact]
    public async Task The_shared_accounts_need_no_change_to_the_database()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.False(scope.ServiceProvider.GetRequiredService<HomePortDb>().Database.HasPendingModelChanges());
    }

    [Fact]
    public void Secret_files_come_from_the_folder_HomePort_reads()
    {
        var files = _factory.Services.GetRequiredService<IOptions<OwnWatersIdentityOptions>>().Value.SecretFiles;
        Assert.Equal([_factory.Services.GetRequiredService<SecretFileRule>().Folder], files.Roots);
        Assert.Equal(_factory.Services.GetRequiredService<HomePortOptions>().ResolvedDataPath, files.DataFolder);
        Assert.Empty(_factory.Services.GetRequiredService<IdentityStartupReport>().SecretRootProblems);
    }

    [Fact]
    public async Task A_section_is_written_only_at_the_version_that_was_read()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdentitySettingsStore>();
        Assert.Null(await store.ReadAsync("versioned", Cancel));
        Assert.False(await store.WriteAsync("versioned", "{}", "1", Cancel));

        Assert.True(await store.WriteAsync("versioned", """{"port":1}""", null, Cancel));
        Assert.False(await store.WriteAsync("versioned", """{"port":2}""", null, Cancel));
        var first = (await store.ReadAsync("versioned", Cancel))!;
        Assert.Equal("""{"port":1}""", first.Json);

        Assert.True(await store.WriteAsync("versioned", """{"port":3}""", first.Version, Cancel));
        Assert.False(await store.WriteAsync("versioned", """{"port":4}""", first.Version, Cancel));
        Assert.False(await store.WriteAsync("versioned", """{"port":4}""", "not a version", Cancel));
        Assert.Equal("""{"port":3}""", (await store.ReadAsync("versioned", Cancel))!.Json);
    }

    [Fact]
    public async Task Every_write_gives_a_new_version_even_when_the_clock_went_back()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        IIdentitySettingsStore ahead = new SettingsStore(db, new At(new(2031, 5, 1, 12, 0, 0, TimeSpan.Zero)));
        IIdentitySettingsStore back = new SettingsStore(db, new At(new(2031, 5, 1, 11, 0, 0, TimeSpan.Zero)));

        Assert.True(await ahead.WriteAsync("clock", "{}", null, Cancel));
        var first = (await ahead.ReadAsync("clock", Cancel))!.Version;
        Assert.True(await back.WriteAsync("clock", "{}", first, Cancel));

        Assert.NotEqual(first, (await back.ReadAsync("clock", Cancel))!.Version);
        Assert.False(await back.WriteAsync("clock", "{}", first, Cancel));
    }

    // What HomePort's own pages save has a version the shared code can compare too.
    [Fact]
    public async Task A_save_by_a_page_is_noticed_by_the_shared_code()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await settings.SaveAsync("both", new Example { Port = 1 }, Cancel);
        var read = await IdentitySettings.GetAsync<Example>(settings, "both", Cancel);
        await settings.SaveAsync("both", new Example { Port = 2 }, Cancel);

        Assert.False(await IdentitySettings.SaveAsync(settings, "both", new Example { Port = 3 }, read.Version, cancellationToken: Cancel));
        Assert.Equal(2, (await settings.GetAsync<Example>("both", Cancel)).Port);
    }

    [Fact]
    public async Task An_audit_entry_keeps_every_field_and_is_saved_with_the_change()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IIdentityDb>();
        var time = new DateTime(2031, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        scope.ServiceProvider.GetRequiredService<IIdentityAudit>().Add(db, new IdentityAuditEntry
        {
            Time = time, Action = "shared.test", UserId = 41, Username = "someone", Detail = "what", Via = "cli", SessionId = "session-1",
        });
        var home = Assert.IsType<HomePortDb>(db);
        Assert.False(await home.AuditLog.AnyAsync(a => a.Action == "shared.test", Cancel));

        await db.SaveChangesAsync(Cancel);

        var entry = await home.AuditLog.AsNoTracking().SingleAsync(a => a.Action == "shared.test", Cancel);
        Assert.Equal((time, (int?)41, "someone", "what", "cli", "session-1"), (entry.Time, entry.UserId, entry.Username, entry.Detail, entry.Via, entry.SessionId));
    }

    [Theory]
    [InlineData("http", false, new[] { "homeport_session" })]
    [InlineData("https", false, new[] { "__Host-homeport_session", "homeport_session" })]
    [InlineData("https", true, new[] { "__Host-homeport_session" })]
    public async Task The_session_cookie_counts_under_the_names_HomePort_reads(string scheme, bool retired, string[] names)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(SigninSettings.Section, new SigninSettings { RetireLegacySessionCookie = retired }, Cancel);
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString("portal.example.com");
        var cookies = scope.ServiceProvider.GetRequiredService<ISessionCookieNames>();

        Assert.Equal(names, cookies.AcceptedNames(http));
        Assert.Equal(names[0], cookies.NameFor(http));
        foreach (var name in new[] { "homeport_session", "__Host-homeport_session" })
        {
            http.Request.Headers.Cookie = $"{name}=ticket";
            var read = new SessionCookieManager().GetRequestCookie(http, AuthSetup.CookieName);
            Assert.Equal(names.Contains(name) ? "ticket" : null, read);
        }
    }

    private sealed class Example
    {
        public int Port { get; set; }
    }

    private sealed class At(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
