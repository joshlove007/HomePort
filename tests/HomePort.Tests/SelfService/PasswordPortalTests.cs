using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>The optional password portal (links for directory accounts) and the password expiry banner.</summary>
public sealed class PasswordPortalTests : IClassFixture<SigninFixture>
{
    private const string Portal = "https://ship.example.test";
    private const string DirectoryPassword = "Dir-pass-1";

    private readonly SigninFixture _fixture;

    public PasswordPortalTests(SigninFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static PasswordPortalSettings Ship(string url = Portal, string name = "SHIP")
    {
        var portal = new PasswordPortalSettings { Url = url, Name = name };
        portal.UseShipPaths();
        return portal;
    }

    [Theory]
    [InlineData("http://ship.example.test")]
    [InlineData("https://admin:secret@ship.example.test")]
    [InlineData("http://user@192.168.1.20")]
    [InlineData("ftp://ship.example.test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://ship.example.test/?next=x")]
    [InlineData("https://ship.example.test/#top")]
    [InlineData("ship.example.test")]
    public void A_portal_address_that_is_not_https_or_carries_credentials_is_refused_and_never_linked(string url)
    {
        var portal = Ship(url);

        Assert.NotNull(portal.Problem());
        Assert.Null(portal.ChangeLink);
        Assert.Null(portal.ForgotLink);
        Assert.Null(portal.RegisterLink);
    }

    [Theory]
    [InlineData("https://ship.example.test", "https://ship.example.test/password")]
    [InlineData("https://example.test/ship/", "https://example.test/ship/password")]
    [InlineData("http://192.168.1.20:8080", "http://192.168.1.20:8080/password")]
    [InlineData("http://ship", "http://ship/password")]
    [InlineData("http://ship.home.arpa", "http://ship.home.arpa/password")]
    public void Https_or_http_on_the_local_network_is_accepted_with_the_paths_after_it(string url, string change)
    {
        var portal = Ship(url);

        Assert.Null(portal.Problem());
        Assert.Equal(change, portal.ChangeLink);
    }

    [Theory]
    [InlineData("//evil.example.test/forgot")]
    [InlineData("forgot")]
    [InlineData("/for got")]
    [InlineData("/\\evil.example.test")]
    public void A_path_must_stay_on_the_portal(string path)
    {
        var portal = new PasswordPortalSettings { Url = Portal, Forgot = path };

        Assert.NotNull(portal.Problem());
        Assert.Null(portal.ForgotLink);
    }

    [Fact]
    public void Empty_paths_link_the_change_page_to_the_portal_itself_and_add_no_other_links()
    {
        var portal = new PasswordPortalSettings { Url = Portal };

        Assert.Equal(Portal + "/", portal.ChangeLink);
        Assert.Null(portal.ForgotLink);
        Assert.Null(portal.RegisterLink);
        Assert.Equal(PasswordPortalSettings.DefaultName, portal.DisplayName);
        Assert.Null(new PasswordPortalSettings().ChangeLink);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("9223372036854775807")]
    [InlineData("9223372036854775806")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void An_expiry_that_is_never_missing_or_unreadable_reads_as_none(string? value) =>
        Assert.Null(PasswordExpiry.Parse(value));

    [Fact]
    public void An_expiry_is_read_as_a_utc_filetime()
    {
        var expires = new DateTime(2027, 1, 15, 12, 30, 0, DateTimeKind.Utc);

        var parsed = PasswordExpiry.Parse(expires.ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(expires, parsed);
        Assert.Equal(DateTimeKind.Utc, parsed!.Value.Kind);
    }

    [Theory]
    [InlineData(5.5, 14, "Your password expires in 5 days.")]
    [InlineData(14, 14, "Your password expires in 14 days.")]
    [InlineData(1.2, 14, "Your password expires in 1 day.")]
    [InlineData(0.5, 14, "Your password expires within a day.")]
    [InlineData(-1, 14, "Your password has expired.")]
    [InlineData(15, 14, null)]
    [InlineData(5, 0, null)]
    public void The_banner_shows_only_inside_the_warning_days(double daysLeft, int warningDays, string? text)
    {
        var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var notice = PasswordExpiry.Notice(now.AddDays(daysLeft), now, warningDays);

        Assert.Equal(text, notice is null ? null : PasswordExpiry.Text(notice));
        Assert.Null(PasswordExpiry.Notice(null, now, 14));
    }

    [Fact]
    public async Task A_directory_account_gets_a_link_to_change_its_password_in_the_portal()
    {
        await UseAsync(Directory(), Ship());
        var directory = await _fixture.AddUserAsync("portal-dir", "Old-pass-1", change: u => u.AuthSource = DirectoryIdentity.Provider);
        var local = await _fixture.AddUserAsync("portal-local", "Old-pass-1");

        var directoryPage = await PageAsync(directory, "/account/security");
        var localPage = await PageAsync(local, "/account/security");

        Assert.Contains("<a class=\"hp-account-link\" href=\"https://ship.example.test/password\" target=\"_blank\" rel=\"noopener\">Change it in SHIP<span class=\"hp-visually-hidden\"> (opens in a new window)</span></a>", directoryPage, StringComparison.Ordinal);
        Assert.Contains("name=\"CurrentPassword\"", localPage, StringComparison.Ordinal);
        Assert.DoesNotContain("ship.example.test", localPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_portal_the_directory_account_page_is_as_before()
    {
        await UseAsync(Directory(), new PasswordPortalSettings());
        var directory = await _fixture.AddUserAsync("portal-none", "Old-pass-1", change: u => u.AuthSource = DirectoryIdentity.Provider);

        var page = await PageAsync(directory, "/account/security");

        Assert.Contains("Managed by your directory", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Change it in", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sign_in_links_fall_back_to_the_portal_and_explicit_links_win()
    {
        await UseAsync(new LdapSettings(), Ship());
        var fallback = await SignInPageAsync();

        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { ResetUrl = "https://reset.example.test/forgot", RegisterUrl = "https://join.example.test/" });
        var explicitLinks = await SignInPageAsync();

        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        await _fixture.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { PasswordPortal = Ship(), Registration = SelfServiceSettings.RegistrationOpen, RegistrationVerifyEmail = false });
        var homePortForm = await SignInPageAsync();

        await _fixture.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings());
        var none = await SignInPageAsync();

        Assert.Contains("href=\"https://ship.example.test/forgot\"", fallback, StringComparison.Ordinal);
        Assert.Contains("href=\"https://ship.example.test/register\"", fallback, StringComparison.Ordinal);
        Assert.Contains("href=\"https://reset.example.test/forgot\"", explicitLinks, StringComparison.Ordinal);
        Assert.Contains("href=\"https://join.example.test/\"", explicitLinks, StringComparison.Ordinal);
        Assert.DoesNotContain("ship.example.test", explicitLinks, StringComparison.Ordinal);
        // HomePort's own registration, once an admin opened it, comes before the portal's.
        Assert.Contains("href=\"https://ship.example.test/forgot\"", homePortForm, StringComparison.Ordinal);
        Assert.Contains($"href=\"{Registration.RegisterPath}\"", homePortForm, StringComparison.Ordinal);
        Assert.DoesNotContain("ship.example.test/register", homePortForm, StringComparison.Ordinal);
        Assert.DoesNotContain("Forgot password?", none, StringComparison.Ordinal);
        // Without any link, the page says whom to ask.
        Assert.Contains("Ask your Admin for a new one", none, StringComparison.Ordinal);
        Assert.DoesNotContain("Ask your Admin", fallback, StringComparison.Ordinal);
        Assert.DoesNotContain("Create account", none, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_forgot_username_link_shows_only_with_an_http_address()
    {
        await UseAsync(new LdapSettings(), new PasswordPortalSettings());
        var none = await SignInPageAsync();

        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { ForgotUsernameUrl = "javascript:alert(1)" });
        var unsafeLink = await SignInPageAsync();

        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { ResetUrl = "https://ship.example.test/forgot", ForgotUsernameUrl = " https://ship.example.test/forgot-username " });
        var shown = await SignInPageAsync();

        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings { ForgotUsernameUrl = "https://ship.example.test/forgot-username", ForgotUsernameText = "What's my username?" });
        var ownText = await SignInPageAsync();

        Assert.DoesNotContain("Forgot username?", none, StringComparison.Ordinal);
        Assert.DoesNotContain("Forgot username?", unsafeLink, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", unsafeLink, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://ship.example.test/forgot-username\" target=\"_blank\" rel=\"noopener\">Forgot username?<span class=\"hp-visually-hidden\"> (opens in a new window)</span></a>", shown, StringComparison.Ordinal);
        Assert.True(shown.IndexOf("Forgot password?", StringComparison.Ordinal) < shown.IndexOf("Forgot username?", StringComparison.Ordinal));
        Assert.Contains(">What's my username?<", ownText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saving_refuses_a_bad_portal_and_audits_a_good_one()
    {
        var plainHttp = await SaveAsync(new SelfServiceSettings { PasswordPortal = Ship("http://ship.example.test") });
        var withPassword = await SaveAsync(new SelfServiceSettings { PasswordPortal = Ship("https://admin:secret@ship.example.test") });
        var badDays = await SaveAsync(new SelfServiceSettings { PasswordExpiryNoticeDays = -1 });
        var good = await SaveAsync(new SelfServiceSettings { PasswordPortal = Ship(" https://ship.example.test "), PasswordExpiryNoticeDays = 10 });

        Assert.Equal(422, plainHttp?.Status);
        Assert.Equal(422, withPassword?.Status);
        Assert.Equal(422, badDays?.Status);
        Assert.Null(good);
        var saved = await _fixture.WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, Cancel));
        Assert.Equal(("https://ship.example.test", "/password", 10), (saved.PasswordPortal.Url, saved.PasswordPortal.Change, saved.PasswordExpiryNoticeDays));
        var audit = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking()
            .Where(a => a.Action == "signin.selfservice.update").OrderByDescending(a => a.Id).ToListAsync(Cancel));
        var entry = Assert.Single(audit);
        Assert.Contains("password portal ship.example.test; expiry notice 10 days", entry.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_active_directory_sign_in_keeps_the_expiry_and_the_portal_warns_with_a_link()
    {
        await UseAsync(Directory(), Ship());
        var expires = DateTime.UtcNow.AddDays(5.5);
        AddDirectoryPerson("expiring", expires);
        using var client = _fixture.Factory.AnonymousClient();

        using var signIn = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "expiring"), ("password", DirectoryPassword));
        var page = await GetAsync(client, "/account");

        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var session = await SessionOfAsync("expiring");
        Assert.Equal(expires.Ticks / TimeSpan.TicksPerMillisecond, session.PasswordExpires!.Value.Ticks / TimeSpan.TicksPerMillisecond);
        Assert.Contains("Your password expires in 5 days.", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://ship.example.test/password\" target=\"_blank\" rel=\"noopener\">Change it in SHIP</a>", page, StringComparison.Ordinal);
        Assert.Contains(_fixture.Ldap.Binds, b => b.Name == "expiring@corp.test" && b.Lookup!.Attributes!.Contains(PasswordExpiry.Attribute));

        // Closed for this session: the cookie the script sets keeps it away.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/account", UriKind.Relative));
        request.Headers.Add("Cookie", $"{PasswordExpiry.DismissCookie}={PasswordExpiry.DismissValue(session.Id)}");
        using var dismissed = await client.SendAsync(request, Cancel);
        Assert.DoesNotContain("Your password expires", await dismissed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reminder_is_one_of_the_announcements_in_its_place_by_severity()
    {
        await UseAsync(Directory(), Ship());
        AddDirectoryPerson("expiring-stacked", DateTime.UtcNow.AddDays(4.5));
        var now = DateTime.UtcNow;
        Announcement[] added =
        [
            new() { Title = "Stacked outage", Severity = AnnouncementSeverity.Critical, Created = now, Updated = now },
            new() { Title = "Stacked note", Severity = AnnouncementSeverity.Info, Created = now, Updated = now },
        ];
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Announcements.AddRange(added);
            await db.SaveChangesAsync(Cancel);
        });
        try
        {
            using var client = _fixture.Factory.AnonymousClient();
            using var signIn = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "expiring-stacked"), ("password", DirectoryPassword));
            var page = await GetAsync(client, "/account");

            // One stack, the outage first, the reminder before the note, and the chip counts all of them.
            var (outage, reminder, note) = (page.IndexOf("Stacked outage", StringComparison.Ordinal),
                page.IndexOf("Your password expires in 4 days.", StringComparison.Ordinal), page.IndexOf("Stacked note", StringComparison.Ordinal));
            Assert.True(outage >= 0 && outage < reminder && reminder < note, $"{outage}, {reminder}, {note}");
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "aria-label=\"Announcements\""));
            Assert.Contains(">2 more<", page, StringComparison.Ordinal);
        }
        finally
        {
            await _fixture.Factory.UpdateAsync(async db =>
            {
                db.Announcements.RemoveRange(added);
                await db.SaveChangesAsync(Cancel);
            });
        }
    }

    [Fact]
    public async Task Without_a_portal_the_banner_says_where_to_change_it_and_its_off_at_zero_days()
    {
        await UseAsync(Directory(), new PasswordPortalSettings());
        AddDirectoryPerson("expiring-plain", DateTime.UtcNow.AddDays(3.5));
        using var client = _fixture.Factory.AnonymousClient();
        using var signIn = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", "expiring-plain"), ("password", DirectoryPassword));

        var plain = await GetAsync(client, "/account");
        await _fixture.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { PasswordPortal = Ship(), PasswordExpiryNoticeDays = 0 });
        var off = await GetAsync(client, "/account");

        Assert.Contains("Your password expires in 3 days.", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("Change it in", plain, StringComparison.Ordinal);
        Assert.Contains("Change it on a work computer: press Ctrl+Alt+Del, then Change a password.", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("Your password expires", off, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_directories_and_local_accounts_never_get_the_banner()
    {
        await UseAsync(Directory(ldap => ldap.DirectoryType = "openLdap"), Ship());
        AddDirectoryPerson("openldap-person", DateTime.UtcNow.AddDays(2));
        using var openLdap = _fixture.Factory.AnonymousClient();
        using var openLdapSignIn = await SigninFixture.CompatLoginAsync(openLdap, SigninFixture.NewIp(), ("username", "openldap-person"), ("password", DirectoryPassword));

        await UseAsync(new LdapSettings(), Ship());
        await _fixture.AddUserAsync("expiry-local", "Local-pass-1");
        using var local = _fixture.Factory.AnonymousClient();
        using var localSignIn = await SigninFixture.CompatLoginAsync(local, SigninFixture.NewIp(), ("username", "expiry-local"), ("password", "Local-pass-1"));

        Assert.Equal(HttpStatusCode.OK, openLdapSignIn.StatusCode);
        Assert.Equal(HttpStatusCode.OK, localSignIn.StatusCode);
        Assert.Null((await SessionOfAsync("openldap-person")).PasswordExpires);
        Assert.Null((await SessionOfAsync("expiry-local")).PasswordExpires);
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Name == "openldap-person@corp.test" && b.Lookup!.Attributes!.Contains(PasswordExpiry.Attribute));
        Assert.DoesNotContain("hp-password-expiry", await GetAsync(openLdap, "/account"), StringComparison.Ordinal);
        Assert.DoesNotContain("hp-password-expiry", await GetAsync(local, "/account"), StringComparison.Ordinal);
    }

    private void AddDirectoryPerson(string login, DateTime expires)
    {
        _fixture.Ldap.Accounts[$"{login}@corp.test"] = DirectoryPassword;
        var values = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [PasswordExpiry.Attribute] = [expires.ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture)],
        };
        _fixture.Ldap.People[login] = new LdapPerson($"{login}@corp.test", login, null, Values: values);
    }

    private static LdapSettings Directory(Action<LdapSettings>? change = null)
    {
        var ldap = new LdapSettings { Enabled = true, Mode = LdapSettings.Both, Hosts = ["ldaps://dc.corp.test"], BaseDn = "DC=corp,DC=test", UserSuffix = "@corp.test" };
        change?.Invoke(ldap);
        return ldap;
    }

    private async Task UseAsync(LdapSettings ldap, PasswordPortalSettings portal)
    {
        _fixture.Ldap.Outage = null;
        await _fixture.SaveAsync(LdapSettings.Section, ldap);
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        await _fixture.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { PasswordPortal = portal });
    }

    private Task<HomePort.Web.Admin.AdminError?> SaveAsync(SelfServiceSettings settings) =>
        _fixture.WithScopeAsync(services => SelfServiceAdmin.SaveAsync(services, new CurrentUser(null, "api", GroupLevels.Admin, null), settings, null, Confirmed.Done));

    private Task<Session> SessionOfAsync(string username) =>
        _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .OrderByDescending(x => x.Created).FirstAsync(x => x.User!.Username == username, Cancel));

    private async Task<string> PageAsync(User user, string path)
    {
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        return await GetAsync(client, path);
    }

    private async Task<string> SignInPageAsync() => await GetAsync(_fixture.Factory.AnonymousClient(), AuthSetup.SignInPath);

    private static async Task<string> GetAsync(HttpClient client, string path) =>
        WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(path, UriKind.Relative), Cancel));

}
