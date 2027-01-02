using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Connect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Connect;

/// <summary>SHIP refusing the secret it gave (C29 §11): told once, and only on SHIP's own word.</summary>
public sealed partial class ShipConnectTests
{
    private static HttpResponseMessage Refusal() => FakeShipFeed.Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);

    private static bool IsToken(HttpRequestMessage request) => request.RequestUri!.AbsolutePath == "/oidc/token";

    private Task<List<AuditEntry>> RefusalsAsync() =>
        _app.WithDbAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == ConnectedSecrets.RefusedAction).ToListAsync(Ct));

    private async Task<Admin> ConnectedAsync()
    {
        var admin = await SignInAsync();
        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
        return admin;
    }

    private async Task ReadPeopleAsync(Admin admin) => await ShipDirectoryAdmin.ReadShipAsync(_app.Scopes, admin.User, Ct);

    /// <summary>Somebody without an account starts a sign-in and comes back with a code they made up.</summary>
    private async Task MadeUpCodeAsync()
    {
        using var stranger = await BrowserAsync(null);
        var state = QueryHelpers.ParseQuery((await OidcTestApp.StartAsync(stranger, OidcPresets.Ship)).Query)["state"].ToString();
        using var response = await stranger.GetAsync(new Uri($"/api/v2/oidc/ship/callback?code=made-up&state={state}", UriKind.Relative), Ct);
    }

    [Fact]
    public async Task A_refused_secret_is_told_once_until_it_worked_again()
    {
        var admin = await ConnectedAsync();
        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        await ReadPeopleAsync(admin);
        // A sign-in finds the same. What was told is in the database, so a restart changes nothing.
        _app.Idp.TokenError = (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        await MadeUpCodeAsync();

        var told = Assert.Single(await RefusalsAsync());
        Assert.Equal((null, null, FakeShip.Origin + ": invalid_client"), (told.UserId, told.Username, told.Detail));
        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            var restarted = ActivatorUtilities.CreateInstance<ConnectedSecrets>(scope.ServiceProvider);
            await restarted.RefusedAsync(OidcPresets.Ship, (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);
        }

        Assert.Single(await RefusalsAsync());

        _app.Ship.Instead = null;
        await ReadPeopleAsync(admin);
        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        Assert.Equal(2, (await RefusalsAsync()).Count);
    }

    [Fact]
    public async Task A_refusal_at_sign_in_is_told_and_an_invented_code_is_not()
    {
        await ConnectedAsync();

        // SHIP looks at the code first, so without a real one it says nothing about the secret.
        await MadeUpCodeAsync();
        Assert.Empty(await RefusalsAsync());

        _app.Idp.TokenError = (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        await MadeUpCodeAsync();
        await MadeUpCodeAsync();
        Assert.Single(await RefusalsAsync());
    }

    [Theory]
    [InlineData(401, "<html>Sign in to the proxy</html>")]
    [InlineData(401, "{}")]
    [InlineData(403, """{"error":"invalid_client"}""")]
    [InlineData(404, """{"error":"invalid_client"}""")]
    [InlineData(503, """{"error":"invalid_client"}""")]
    [InlineData(429, """{"error":"invalid_client"}""")]
    [InlineData(400, """{"error":"invalid_scope"}""")]
    [InlineData(200, "<html>Welcome</html>")]
    [InlineData(0, "")]
    public async Task Trouble_or_another_answer_is_no_refusal(int status, string body)
    {
        var admin = await ConnectedAsync();
        _app.Ship.Instead = request => !IsToken(request) ? null
            : status == 0 ? throw new HttpRequestException("No connection.")
            : new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, body.StartsWith('<') ? "text/html" : "application/json") };
        await ReadPeopleAsync(admin);
        if (status != 0)
        {
            _app.Idp.TokenError = ((HttpStatusCode)status, body);
            await MadeUpCodeAsync();
        }

        Assert.Empty(await RefusalsAsync());
    }

    [Theory]
    [InlineData("secret")]
    [InlineData("client")]
    [InlineData("address")]
    [InlineData("elsewhere")]
    public async Task A_change_by_hand_makes_the_secret_ones_own(string what)
    {
        var admin = await ConnectedAsync();
        Assert.NotNull((await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);
        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            _app.Time.Offset += TimeSpan.FromSeconds(1);
            if (what == "elsewhere")
            {
                // As the config API and the import write one.
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), "typed-by-hand", Ct);
            }
            else
            {
                var form = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
                form.ClientId = what == "client" ? "another" : form.ClientId;
                form.DiscoveryUrl = what == "address" ? "https://other-ship.example.test/.well-known/openid-configuration" : form.DiscoveryUrl;
                Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "typed-by-hand", Confirmed.Passed, Ct));
                Assert.Null((await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);
            }
        }

        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        Assert.NotNull(_app.Ship.TokenForm);
        Assert.Empty(await RefusalsAsync());
    }

    [Fact]
    public async Task Another_save_keeps_it_connects_and_a_form_cannot_claim_it()
    {
        var admin = await ConnectedAsync();
        var connected = (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected;
        var form = (await ConfigAsync()).GetProvider(OidcPresets.Ship);
        (form.Name, form.SecretConnected) = ("Our SHIP", null);
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, SecretStore.Masked, Confirmed.Passed, Ct));
        Assert.Equal(connected, (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);

        form.SecretConnected = DateTime.UnixEpoch;
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "typed-by-hand", Confirmed.Passed, Ct));
        Assert.Null((await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);
    }

    [Fact]
    public async Task The_old_secret_ending_while_a_new_one_is_saved_is_not_told()
    {
        var admin = await ConnectedAsync();
        _app.Ship.Instead = request => IsToken(request) ? FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest) : null;
        var start = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true, ReplacesSignIn: true), Confirmed.Passed, Ct);
        var back = _ship.Allow(start.Url!);
        // SHIP has made the new secret, and HomePort reads people with the old one before the answer is there.
        _ship.During = async () =>
        {
            _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
            await ReadPeopleAsync(admin);
            _app.Ship.Instead = null;
        };

        var attempt = await FinishAsync(admin, back);

        Assert.Equal(ConnectState.Done, attempt[ConnectPart.SignIn].State);
        Assert.Empty(await RefusalsAsync());
        // The new one that's refused later is.
        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        Assert.Single(await RefusalsAsync());
    }

    [Fact]
    public async Task A_late_refusal_of_the_old_secret_says_nothing_about_the_new_one()
    {
        var admin = await ConnectedAsync();
        var old = (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected;
        _app.Time.Offset += TimeSpan.FromSeconds(1);
        _app.Ship.Instead = request => IsToken(request) ? FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest) : null;
        var start = await Connect.StartAsync(admin.User, Current, new(FakeShip.Origin, true, true, true, ReplacesSignIn: true), Confirmed.Passed, Ct);
        await FinishAsync(admin, _ship.Allow(start.Url!));

        await _app.App.Services.GetRequiredService<ConnectedSecrets>().RefusedAsync(OidcPresets.Ship, old);

        Assert.NotEqual(old, (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected);
        Assert.Empty(await RefusalsAsync());
    }

    [Fact]
    public async Task A_secret_homeport_cannot_read_is_never_sent_and_never_blamed_on_ship()
    {
        var admin = await ConnectedAsync();
        // As after a restore without the key ring it was protected with.
        await _app.WithDbAsync(db => db.Secrets.Where(s => s.Name == OidcProviderSettings.SecretName(OidcPresets.Ship))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedValue, "not-readable"), Ct));
        _app.Idp.TokenError = (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        var asked = 0;
        _app.Ship.Instead = request =>
        {
            asked += IsToken(request) ? 1 : 0;
            return null;
        };
        var sent = _app.Idp.LastTokenForm;

        using var stranger = await BrowserAsync(null);
        var state = QueryHelpers.ParseQuery((await OidcTestApp.StartAsync(stranger, OidcPresets.Ship)).Query)["state"].ToString();
        using var response = await stranger.GetAsync(new Uri($"/api/v2/oidc/ship/callback?code=made-up&state={state}", UriKind.Relative), Ct);
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct));
        await ReadPeopleAsync(admin);

        Assert.Contains("HomePort can't read its stored secret", page, StringComparison.Ordinal);
        Assert.Contains("Connect SHIP again", page, StringComparison.Ordinal);
        Assert.Same(sent, _app.Idp.LastTokenForm);
        Assert.Equal(0, asked);
        Assert.Empty(await RefusalsAsync());
        await using var scope = _app.App.Services.CreateAsyncScope();
        var (target, missing) = await ShipFeedTarget.FindAsync(scope.ServiceProvider, Ct);
        Assert.Null(target);
        Assert.Contains("can't read its stored secret", missing, StringComparison.Ordinal);
    }

    /// <summary>The look at whether sign-in works, before a repair, hears it first: it's told then, and the repair doesn't take it back.</summary>
    [Fact]
    public async Task A_refusal_found_when_connecting_again_is_told_before_the_repair()
    {
        var admin = await ConnectedAsync();
        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;

        var start = await StartAsync(admin);

        Assert.Single(await RefusalsAsync());
        _app.Ship.Instead = null;
        await FinishAsync(admin, _ship.Allow(start));
        Assert.Single(await RefusalsAsync());
    }

    [Theory]
    [InlineData("{ damaged")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"secret\":{}}")]
    public async Task A_damaged_note_counts_as_none(string damaged)
    {
        var admin = await ConnectedAsync();
        async Task DamageAsync() => await _app.WithDbAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == "connect-refused.ship").ExecuteDeleteAsync(Ct);
            db.Settings.Add(new() { Name = "connect-refused.ship", Json = damaged, Updated = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        await DamageAsync();

        // SHIP gives the token, so people are read.
        await ReadPeopleAsync(admin);
        Assert.Empty(await RefusalsAsync());

        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        await ReadPeopleAsync(admin);
        Assert.Single(await RefusalsAsync());
    }

    [Fact]
    public async Task A_provider_that_cant_be_read_says_nothing_about_its_secret_and_stays_as_it_is()
    {
        await ConnectedAsync();
        var secret = (await ProviderAsync()).SecretConnected;
        Assert.NotNull(secret);
        var json = await DamageProviderAsync();

        await _app.App.Services.GetRequiredService<ConnectedSecrets>().RefusedAsync(OidcPresets.Ship, secret);

        Assert.Empty(await RefusalsAsync());
        Assert.Equal(json, await RowAsync(ShipSection));
    }

    [Fact]
    public async Task Repairing_the_provider_keeps_where_its_secret_came_from()
    {
        var admin = await ConnectedAsync();
        await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, LocalPasswords.Hash(new User { Username = "x" }, "Correct-horse-1")), Ct));
        var secret = (await ProviderAsync()).SecretConnected;
        await DamageProviderAsync();
        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_app.Scopes, OidcPresets.Ship, Ct);
        var form = FormSnapshot.Copy(loaded);
        (form.Enabled, form.Scopes) = (true, ["openid", "profile", "email", "groups"]);

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, SecretStore.Masked, Confirmed.Passed, Ct, loaded: loaded));

        Assert.Equal(secret, (await ProviderAsync()).SecretConnected);
        await _app.App.Services.GetRequiredService<ConnectedSecrets>().RefusedAsync(OidcPresets.Ship, secret);
        Assert.Single(await RefusalsAsync());
    }

    [Fact]
    public async Task A_refusal_that_was_told_waits_for_no_lock()
    {
        var admin = await ConnectedAsync();
        _app.Ship.Instead = request => IsToken(request) ? Refusal() : null;
        await ReadPeopleAsync(admin);
        var secret = (await ConfigAsync()).GetProvider(OidcPresets.Ship).SecretConnected;
        await using var scope = _app.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        await using var writing = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, Ct);

        // Somebody else holds the write lock all along, so asking for it would fail and be logged.
        await _app.App.Services.GetRequiredService<ConnectedSecrets>().RefusedAsync(OidcPresets.Ship, secret);

        Assert.DoesNotContain(_app.Logs.Entries, entry => entry.Message.Contains("couldn't note whether SHIP accepts its secret", StringComparison.Ordinal));
        Assert.Single(await RefusalsAsync());
    }
}
