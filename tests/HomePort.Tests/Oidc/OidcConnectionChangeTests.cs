using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>
/// An Admin points a provider somewhere else while HomePort is talking to it: its answer no longer counts, for whatever
/// it was asked, and the new client secret never goes to the old address.
/// </summary>
public sealed class OidcConnectionChangeTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string NewSecret = "the-new-providers-secret";

    private const string SignIn = "signing in";
    private const string FirstSignIn = "signing in for the first time";
    private const string Confirm = "confirming";
    private const string Link = "linking";
    private const string Recheck = "re-check";

    /// <summary>Each with each of the provider's addresses.</summary>
    public static MatrixTheoryData<string, string> Cases =>
        new([SignIn, FirstSignIn, Confirm, Link, Recheck], ["/.well-known/openid-configuration", "/token", "/userinfo"]);

    private readonly OidcTestApp _test = new();
    private readonly List<string> _secrets = [];
    private HttpClient? _client;
    private string? _code;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _client?.Dispose();
        _test.Dispose();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_change_while_the_provider_is_asked_ends_it(string what, string during)
    {
        var authorize = await BeginAsync(what);
        var changed = ChangeDuring(during, () => PointElsewhereAsync());

        using var answer = await CallbackAsync(authorize);

        Assert.True(changed());
        Assert.DoesNotContain(NewSecret, _secrets);
        if (during == "/.well-known/openid-configuration")
        {
            // Not even the code and the old secret.
            Assert.NotEqual(_code, _test.Idp.LastTokenForm.GetValueOrDefault("code"));
        }

        Assert.False(await CountedAsync(what));
        if (IsAskedWhoItIs(what, during))
        {
            Assert.Equal(CantConfirm, answer.Headers.Location!.OriginalString);
            return;
        }

        await RefusedAsync(what, answer);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_change_that_leaves_the_connection_alone_changes_nothing(string what, string during)
    {
        var authorize = await BeginAsync(what);
        var changed = ChangeDuring(during, () => SaveProviderAsync(p => p.Name = "Our sign-in"));

        using var answer = await CallbackAsync(authorize);
        using var linked = what == Link ? await AccountLinkTests.SaveAsync(_client!, answer.Headers.Location!) : null;

        Assert.True(changed());
        if (IsAskedWhoItIs(what, during))
        {
            Assert.Equal(CantConfirm, answer.Headers.Location!.OriginalString);
            return;
        }

        Assert.True(await CountedAsync(what));
    }

    private const string CantConfirm = "/account/security?confirm=unavailable";

    // Confirming reads the document first to see whether it's still the link's provider (StepUp), and any save since the
    // session began, of a name too, means it can't confirm anything in this session.
    private static bool IsAskedWhoItIs(string what, string during) => what == Confirm && during == "/.well-known/openid-configuration";

    /// <summary>The old provider turns HomePort away, because it has been taken out there already, say.</summary>
    [Theory]
    [InlineData(SignIn)]
    [InlineData(Confirm)]
    [InlineData(Link)]
    [InlineData(Recheck)]
    public async Task A_refusal_from_the_provider_before_is_no_refusal(string what)
    {
        var authorize = await BeginAsync(what);
        _test.Idp.TokenError = (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        var changed = ChangeDuring("/token", () => PointElsewhereAsync());

        using var answer = await CallbackAsync(authorize);

        Assert.True(changed());
        Assert.False(await CountedAsync(what));
        await RefusedAsync(what, answer);
    }

    /// <summary>
    /// As HomePort is about to save each thing it learned: what wasn't saved before the change isn't saved after it either.
    /// </summary>
    [Theory]
    [InlineData(SignIn, 1)]
    [InlineData(SignIn, 2)]
    [InlineData(SignIn, 3)]
    [InlineData(SignIn, 4)]
    [InlineData(FirstSignIn, 1)]
    [InlineData(FirstSignIn, 2)]
    [InlineData(FirstSignIn, 3)]
    [InlineData(FirstSignIn, 4)]
    [InlineData(FirstSignIn, 5)]
    [InlineData(Confirm, 1)]
    [InlineData(Confirm, 2)]
    [InlineData(Link, 1)]
    [InlineData(Recheck, 1)]
    [InlineData(Recheck, 2)]
    public async Task A_change_right_before_a_write_comes_first(string what, int write)
    {
        var authorize = await BeginAsync(what);
        // Linking saves with the second click.
        using var found = what == Link ? await CallbackAsync(authorize) : null;
        (string Before, int Writes) seen = (string.Empty, 0);
        _test.Writes.Before = async () =>
        {
            if (++seen.Writes == write)
            {
                _test.Writes.Before = null;
                await PointElsewhereAsync();
                seen.Before = await SavedAsync();
            }
        };

        using var answer = what == Link ? await AccountLinkTests.SaveAsync(_client!, found!.Headers.Location!) : await CallbackAsync(authorize);

        Assert.Equal(write, seen.Writes);
        Assert.Equal(seen.Before, await SavedAsync());
        if (!await CountedAsync(what))
        {
            await RefusedAsync(what, answer);
        }
    }

    /// <summary>The settings and the secret are read together: one saved with the other in between comes as a whole or not at all.</summary>
    [Fact]
    public async Task The_secret_belongs_to_the_address_it_was_read_with()
    {
        await _test.ConfigureAsync();
        var reads = 0;
        _test.Reads.Before = async text =>
        {
            if (text.Contains("\"Secrets\"", StringComparison.Ordinal) && reads++ == 0)
            {
                await PointElsewhereAsync();
            }
        };

        await using var scope = _test.App.Services.CreateAsyncScope();
        var before = await OidcSnapshot.ReadAsync(scope.ServiceProvider, "keycloak", Ct);
        var after = await OidcSnapshot.ReadAsync(scope.ServiceProvider, "keycloak", Ct);

        Assert.Equal((FakeIdp.DiscoveryUrl, FakeIdp.ClientSecret), (before.Config.GetProvider("keycloak").DiscoveryUrl, before.Secret));
        Assert.Equal(NewSecret, after.Secret);
        Assert.NotEqual(before.Connection, after.Connection);
        Assert.DoesNotContain(NewSecret, after.ToString(), StringComparison.Ordinal);
    }

    // Up to the provider, where the person then says yes.
    private async Task<Uri> BeginAsync(string what)
    {
        await _test.ConfigureAsync(
            global: g => (g.GroupMappings, g.UpdateGroupsOnLogin) = (new() { ["Owners"] = GroupLevels.PowerUser, ["Staff"] = GroupLevels.User }, true),
            provider: p => p.RecheckHours = 4);
        Says("sid-1", "Alice", "Owners");
        _client = _test.Client();
        if (what == FirstSignIn)
        {
            Says("sid-2", "Alice A.", "Staff");
            return await OidcTestApp.StartAsync(_client);
        }

        if (what == Link)
        {
            var bob = await _test.AddUserAsync("bob", GroupLevels.User, "bob@example.test", u => u.PasswordHash = UserRules.HashPassword(u, Password));
            _client.Dispose();
            _client = await _test.SignedInClientAsync(bob);
            return await AccountLinkTests.StartAsync(_client);
        }

        using (var first = await _test.SignInAsync(_client))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        Says("sid-2", "Alice A.", "Staff");
        if (what == SignIn)
        {
            _client.Dispose();
            _client = _test.Client();
            return await OidcTestApp.StartAsync(_client);
        }

        if (what == Recheck)
        {
            _test.Time.Offset = TimeSpan.FromHours(5);
            return await ToTheProviderAsync("/account/security");
        }

        return await ToTheProviderAsync("/oidc/keycloak/confirm?signins=1&rd=%2Faccount%2Fsecurity");
    }

    private void Says(string sid, string name, string group)
    {
        _test.Idp.Claims = new(FakeIdp.Person("sub-alice", "alice", "alice@example.test"))
        {
            ["sid"] = sid,
            ["name"] = name,
            ["groups"] = new[] { group },
            ["amr"] = new[] { "pwd", "mfa" },
            ["email_verified"] = true,
        };
    }

    private async Task<Uri> ToTheProviderAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add("Sec-Fetch-Mode", "navigate");
        request.Headers.Add("Sec-Fetch-Dest", "document");
        using var response = await _client!.SendAsync(request, Ct);
        Assert.StartsWith(FakeIdp.Issuer + "/authorize?", response.Headers.Location?.ToString(), StringComparison.Ordinal);
        return response.Headers.Location!;
    }

    private async Task<HttpResponseMessage> CallbackAsync(Uri authorize)
    {
        _code = _test.Idp.Approve(authorize);
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"];
        var answer = await _client!.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={_code}&state={state}", UriKind.Relative), Ct);
        _secrets.Add(_test.Idp.LastTokenForm.GetValueOrDefault("client_secret", string.Empty));
        return answer;
    }

    // Once, as the provider is asked for this. Whether it came to that.
    private Func<bool> ChangeDuring(string path, Func<Task> change)
    {
        var changed = false;
        _test.App.Services.GetRequiredService<IMemoryCache>().Remove(OidcHttp.DiscoveryKey(FakeIdp.DiscoveryUrl));
        _test.Idp.BeforeAnswer = async asked =>
        {
            if (!changed && asked.EndsWith(path, StringComparison.Ordinal))
            {
                changed = true;
                await change();
            }
        };
        return () => changed;
    }

    private Task PointElsewhereAsync() => SaveProviderAsync(p => p.DiscoveryUrl = "https://new.example.com/.well-known/openid-configuration", NewSecret);

    // As an Admin's save does: the settings, the time of the change and the secret in one write.
    private async Task SaveProviderAsync(Action<OidcProviderSettings> change, string? secret = null)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var (db, store) = (scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<SettingsStore>());
        var section = OidcProviderSettings.SectionFor("keycloak");
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var before = await store.GetAsync<OidcProviderSettings>(section, Ct);
        var after = FormSnapshot.Copy(before);
        change(after);
        OidcAdminRights.ForgetTrust(OidcPresets.Find("keycloak")!, before, after, _test.Time.GetUtcNow().UtcDateTime);
        await store.SaveAsync(section, after, Ct);
        if (secret is not null)
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName("keycloak"), secret, Ct);
        }

        await transaction.CommitAsync(Ct);
    }

    private Task<bool> CountedAsync(string what) => _test.WithDbAsync(db => what switch
    {
        Confirm => db.AuditLog.AnyAsync(a => a.Action == OidcConfirm.AuditAction, Ct),
        Link => db.ExternalLogins.AnyAsync(Ct),
        _ => db.Sessions.AnyAsync(s => s.ProviderSid == "sid-2", Ct),
    });

    // Everything a provider's answer changes.
    private Task<string> SavedAsync() => _test.WithDbAsync(async db => string.Join('\n',
    [
        .. await db.Users.OrderBy(u => u.Id).Select(u => $"{u.Username} {u.GroupId} {u.DisplayName} {u.Email} {u.LastLogin}").ToListAsync(Ct),
        .. await db.ExternalLogins.OrderBy(l => l.Id).Select(l => $"{l.Provider} {l.Subject} {l.UserId}").ToListAsync(Ct),
        .. await db.Sessions.OrderBy(s => s.Id).Select(s => $"{s.Id} {s.ProviderSid} {s.Revoked} {s.ProviderCheckedAt} {s.AuthTime} {s.ConfirmedAt} {s.ConfirmedProvider}").ToListAsync(Ct),
        .. await db.AuditLog.OrderBy(a => a.Id).Select(a => $"{a.Action} {a.Detail}").ToListAsync(Ct),
        .. await db.Settings.Where(s => s.Name == OidcSignInTimeSettings.Section).Select(s => s.Json).ToListAsync(Ct),
    ]));

    // Told to sign in again, or for a re-check nothing at all: that session goes on as it was and is asked about later.
    private async Task RefusedAsync(string what, HttpResponseMessage answer)
    {
        if (what == Recheck)
        {
            Assert.Equal("/account/security", answer.Headers.Location!.OriginalString);
            var session = await _test.WithDbAsync(db => db.Sessions.Include(s => s.User).SingleAsync(Ct));
            Assert.Equal((false, "sid-1"), (session.Revoked, session.ProviderSid));
            Assert.InRange(session.ProviderCheckedAt ?? session.Created, session.Created.AddMinutes(-1), session.Created.AddMinutes(1));
            return;
        }

        if (what == Confirm)
        {
            Assert.Equal("/account/security?confirm=changed", answer.Headers.Location!.OriginalString);
            Assert.Contains("Please sign in again", OidcConfirm.Words("changed"), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("The settings for this sign-in changed", WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
    }
}
