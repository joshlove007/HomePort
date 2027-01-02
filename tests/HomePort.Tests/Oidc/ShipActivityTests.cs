using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Oidc;

/// <summary>Using HomePort counts as using SHIP: the suite's contract C30 (docs/suite/session-activity.md), tests P1 to P9.</summary>
public sealed partial class ShipActivityTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    // What SHIP was sent, and what it answers.
    private readonly List<Dictionary<string, DateTime>> _calls = [];
    private readonly Queue<HttpResponseMessage> _answers = [];
    private int _tokens;
    private int _expires = 300;
    private HttpResponseMessage? _noToken;

    public ShipActivityTests() => _test.Ship.Instead = request =>
    {
        if (request.RequestUri!.AbsolutePath == "/oidc/token")
        {
            _tokens++;
            Assert.Equal(ShipActivity.Scope, _test.Ship.TokenForm["scope"]);
            return _noToken ?? FakeShipFeed.Json(new { access_token = $"token-{_tokens}", token_type = "Bearer", expires_in = _expires });
        }

        Assert.Equal(new Uri(FakeIdp.Issuer + "/api/session/v1/activity"), request.RequestUri);
        Assert.Equal($"token-{_tokens}", request.Headers.Authorization?.Parameter);
        Assert.Equal("application/json", request.Content!.Headers.ContentType?.ToString());
        using var body = JsonDocument.Parse(request.Content.ReadAsStream(Ct));
        Assert.Equal(1, body.RootElement.GetProperty("version").GetInt32());
        _calls.Add(body.RootElement.GetProperty("sessions").EnumerateArray().ToDictionary(s => s.GetProperty("sid").GetString()!, s => s.GetProperty("at").GetDateTime()));
        return _answers.TryDequeue(out var answer) ? answer : new HttpResponseMessage(HttpStatusCode.NoContent);
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ShipActivity Activity => _test.App.Services.GetRequiredService<ShipActivity>();

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task An_open_page_says_nothing_by_itself()
    {
        using var client = await SignedInAsync();

        // What an open page asks for on its own, and pages a script loads again.
        foreach (var path in new[] { "/api/tabs/health", "/api/v2/tabs", "/api/v2/homepage/items", "/", "/account/security", "/api/v2/auth?group=4" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/html");
            request.Headers.Add("Sec-Fetch-Mode", "navigate");
            request.Headers.Add("Sec-Fetch-Dest", "document");
            using var _ = await client.SendAsync(request, Ct);
        }

        // A gate's question about somebody else's page carries that page's headers.
        using (var gate = new HttpRequestMessage(HttpMethod.Get, "/api/v2/auth?group=4") { Headers = { { "Sec-Fetch-User", "?1" }, { "Sec-Fetch-Mode", "navigate" }, { "Accept", "text/html" } } })
        using (await client.SendAsync(gate, Ct))
        {
        }

        await Activity.RoundAsync(Ct);

        Assert.Empty(_calls);
        Assert.Equal(0, _tokens);
        Assert.Equal(ShipActivityState.NotTried, Activity.State);
    }

    [Fact]
    public async Task A_click_is_passed_on_once_with_when_it_was()
    {
        using var client = await SignedInAsync();
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        var before = _test.Time.GetUtcNow().UtcDateTime;

        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 10));
        await Activity.RoundAsync(Ct);
        await Activity.RoundAsync(Ct);

        var (sid, at) = Assert.Single(Assert.Single(_calls));
        Assert.Equal("sid-1", sid);
        Assert.InRange(at, before.AddSeconds(-11), before.AddSeconds(5));
        Assert.Equal(DateTimeKind.Utc, at.Kind);
        Assert.Equal(ShipActivityState.On, Activity.State);
    }

    [Fact]
    public async Task A_page_opened_by_a_person_counts()
    {
        using var client = await SignedInAsync();
        using var page = await OpenAsync(client);

        Assert.Contains("js/activity", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task Somebody_signed_in_another_way_is_never_named()
    {
        using var ship = await SignedInAsync();
        using var local = await _test.SignedInClientAsync(await _test.AddUserAsync("bob", GroupLevels.User));

        // The page is told it can stop.
        Assert.Equal(HttpStatusCode.OK, await ClickAsync(local));
        Activity.Note((await SessionAsync(s => s.Method == null)).Id, TimeSpan.Zero);
        // Another provider's session has a sid too, but not SHIP's.
        await ChangeAsync(s => s.Method == "oidc:ship", s => s.Method = "oidc:keycloak");
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(ship));
        await Activity.RoundAsync(Ct);

        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("locked screen")]
    [InlineData("expired")]
    [InlineData("disabled")]
    public async Task Nothing_is_sent_for_a_session_that_ended_or_is_locked(string state)
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        await ChangeAsync(_ => true, s =>
        {
            s.Revoked = state == "revoked";
            s.ScreenLocked = state == "locked screen";
            s.Expires = state == "expired" ? DateTime.UtcNow.AddMinutes(-1) : s.Expires;
            s.User!.Disabled = state == "disabled";
        });

        // Nor does anything done there count.
        Assert.Equal(HttpStatusCode.Unauthorized, await ClickAsync(client));
        await Activity.RoundAsync(Ct);
        await ChangeAsync(_ => true, s => s.ScreenLocked = false);
        await Activity.RoundAsync(Ct);

        Assert.Empty(_calls);
    }

    /// <summary>A tab from before can report its click late, with the cookie of whoever signed in since.</summary>
    [Theory]
    [InlineData("over the lock screen")]
    [InlineData("after signing out")]
    [InlineData("the next person")]
    public async Task Only_what_is_done_after_signing_in_counts(string signIn)
    {
        using var client = await SignedInAsync();
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        if (signIn == "over the lock screen")
        {
            await PostAsync(client, "/api/v2/users/lock", new { });
        }
        else
        {
            using var signedOut = await client.GetAsync(new Uri("/api/v2/logout", UriKind.Relative), Ct);
            Assert.True((await SessionAsync(s => s.ProviderSid == "sid-1")).Revoked);
        }

        _test.Time.Offset += TimeSpan.FromSeconds(30);
        if (signIn == "the next person")
        {
            await _test.AddUserAsync("robin", GroupLevels.User, "robin@example.test");
            _test.Idp.Claims = new(FakeIdp.Person("sub-robin", "robin", "robin@example.test")) { ["email_verified"] = true };
        }

        _test.Idp.Claims["sid"] = "sid-2";
        using (await _test.SignInAsync(client, OidcPresets.Ship))
        {
            Assert.False((await SessionAsync(s => s.ProviderSid == "sid-2")).Revoked);
        }

        _test.Time.Offset += TimeSpan.FromSeconds(30);
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 50));
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 10));
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-2"], Assert.Single(_calls).Keys);
    }

    /// <summary>The browser rounds to seconds, so a click from just before the sign-in can say it's from now. HomePort times an opened page itself.</summary>
    [Fact]
    public async Task What_a_browser_reports_counts_from_a_second_after_signing_in()
    {
        using var client = await SignedInAsync();
        async Task SignedInJustNowAsync() => await ChangeAsync(_ => true, s => s.Created = _test.Time.GetUtcNow().UtcDateTime.AddMilliseconds(-200));

        await SignedInJustNowAsync();
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 0));
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        _test.Time.Offset += TimeSpan.FromSeconds(3);
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 1));
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        await SignedInJustNowAsync();
        using var page = await OpenAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(2, _calls.Count);
    }

    /// <summary>C30 §4: nothing done on the lock screen counts, whenever it's reported, and neither does unlocking.</summary>
    [Theory]
    [InlineData("on the lock screen")]
    [InlineData("before it")]
    [InlineData("reported after the unlock")]
    [InlineData("reported after the unlock, unlocked just now")]
    [InlineData("reported after a restart")]
    public async Task Only_what_is_done_after_unlocking_counts(string click)
    {
        using var client = await SignedInAsync();
        await ChangeAsync(_ => true, s => s.User!.PasswordHash = LocalPasswords.Hash(s.User, "synthetic-1"));
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        if (click == "before it")
        {
            await ClickAsync(client);
        }

        await PostAsync(client, "/api/v2/users/lock", new { });
        _test.Time.Offset += TimeSpan.FromSeconds(20);
        if (click == "on the lock screen")
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await ClickAsync(client));
            using var opened = await OpenAsync(client);
        }

        if (click == "reported after a restart")
        {
            // All a new start knows is that the session isn't locked now.
            await ChangeAsync(_ => true, s => s.ScreenLocked = false);
            using var restarted = ActivatorUtilities.CreateInstance<ShipActivity>(_test.App.Services);
            restarted.Note((await SessionAsync(_ => true)).Id, TimeSpan.FromSeconds(10));
            await restarted.RoundAsync(Ct);
            Assert.Empty(_calls);
            return;
        }

        await PostAsync(client, "/api/v2/users/unlock", new { password = "synthetic-1" });
        if (click == "reported after the unlock")
        {
            _test.Time.Offset += TimeSpan.FromSeconds(30);
            Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 35));
        }
        else if (click == "reported after the unlock, unlocked just now")
        {
            // Rounded down by the browser.
            Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 0));
        }

        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        _test.Time.Offset += TimeSpan.FromSeconds(10);
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 5));
        // An older one that comes in later doesn't take its place.
        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client, ago: 50));
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-1"], Assert.Single(_calls).Keys);
    }

    [Fact]
    public async Task A_round_while_it_is_being_unlocked_sends_nothing_from_before()
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        var id = (await SessionAsync(_ => true)).Id;

        Assert.True(await Activity.UnlockAsync(id, async () =>
        {
            await Activity.RoundAsync(Ct);
            return true;
        }));

        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_logout_from_ship_ends_it()
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        using var content = new FormUrlEncodedContent([new("logout_token", _test.Idp.LogoutToken(new() { ["sid"] = "sid-1" }))]);
        using (var logout = await _test.Client().PostAsync(new Uri("/api/v2/oidc/ship/backchannel-logout", UriKind.Relative), content, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        }

        await Activity.RoundAsync(Ct);

        Assert.Empty(_calls);
    }

    [Fact]
    public async Task The_newest_sid_of_the_session_goes_out()
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        await ChangeAsync(_ => true, s => s.ProviderSid = "sid-2");
        await Activity.RoundAsync(Ct);

        Assert.Equal("sid-2", Assert.Single(Assert.Single(_calls)).Key);
    }

    [Fact]
    public async Task A_sid_homeport_only_kept_a_hash_of_is_not_sent()
    {
        using var client = await SignedInAsync();
        await ChangeAsync(_ => true, s => s.ProviderSid = OidcSessionInfo.StoredSid(new string('x', 300)));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);

        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task While_ship_asks_for_time_nothing_is_sent_and_old_activity_is_dropped(HttpStatusCode status)
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(status) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)) } });
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(ShipActivityState.Trouble, Activity.State);

        _test.Time.Offset += TimeSpan.FromSeconds(100);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        _test.Time.Offset += TimeSpan.FromSeconds(30);
        await Activity.RoundAsync(Ct);
        // The same click again, with its own time.
        Assert.Equal(2, _calls.Count);
        Assert.Equal(_calls[0]["sid-1"], _calls[1]["sid-1"], TimeSpan.FromSeconds(1));

        _answers.Enqueue(new HttpResponseMessage(status) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(301)) } });
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        _test.Time.Offset += TimeSpan.FromSeconds(302);
        await Activity.RoundAsync(Ct);
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public async Task The_wait_ship_asks_for_counts_in_full()
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2)) } });
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);

        _test.Time.Offset += TimeSpan.FromMinutes(119);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        await Activity.RoundAsync(Ct);
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task What_ship_cannot_read_is_dropped_for_good_and_new_activity_is_tried_an_hour_later()
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.BadRequest));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(ShipActivityState.NotUnderstood, Activity.State);
        Assert.Contains("SHIP can't read what HomePort sends", ShipActivityNote.Text(Activity.State), StringComparison.Ordinal);
        Assert.DoesNotContain("turn on", ShipActivityNote.Text(Activity.State), StringComparison.Ordinal);

        _test.Time.Offset += TimeSpan.FromMinutes(59);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        // The hour is over, and nobody did anything new: the refused call doesn't come back.
        _test.Time.Offset += TimeSpan.FromMinutes(6);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal((2, ShipActivityState.On), (_calls.Count, Activity.State));
        Assert.True(_calls[1]["sid-1"] > _calls[0]["sid-1"].AddHours(1));
    }

    /// <summary>A session's sid came from the SHIP that signed it in, and no other may see it.</summary>
    [Fact]
    public async Task After_the_address_changes_only_new_sign_ins_are_named()
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        // Nobody uses HomePort when it changes. Going back doesn't bring the old sessions back either.
        foreach (var address in new[] { "https://ship2.example.com/.well-known/openid-configuration", FakeIdp.DiscoveryUrl })
        {
            await ProviderAsync(p => p.DiscoveryUrl = address);
            await Activity.RoundAsync(Ct);
            await ClickAsync(client);
            await Activity.RoundAsync(Ct);
            Assert.Equal((1, 1), (_calls.Count, _tokens));
        }

        // Saving something else keeps everybody in.
        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var again = _test.Client();
        using var signedIn = await _test.SignInAsync(again, OidcPresets.Ship);
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        await ProviderAsync(p => p.Name = "Example");
        await ClickAsync(client);
        await ClickAsync(again);
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-2"], _calls[^1].Keys);
        Assert.Equal(2, _calls.Count);
    }

    /// <summary>Another SHIP for less than a minute, and back: who signed in there has its sid, not this one's.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Whoever_signed_in_at_another_ship_in_between_is_not_named_to_this_one(bool secret)
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Single(_calls);

        await ProviderAsync(p => (p.DiscoveryUrl, p.ClientAuth) = ("https://ship2.example.com/.well-known/openid-configuration", secret ? p.ClientAuth : OidcProviderSettings.AuthNone));
        _test.Time.Offset += TimeSpan.FromSeconds(5);
        if (!secret)
        {
            // Nobody to tell anything to, for several rounds.
            await Activity.RoundAsync(Ct);
            await Activity.RoundAsync(Ct);
        }

        // Signed in there.
        await ChangeAsync(_ => true, s => (s.ProviderSid, s.Created) = ("sid-of-ship2", _test.Time.GetUtcNow().UtcDateTime));
        _test.Time.Offset += TimeSpan.FromSeconds(5);
        await ProviderAsync(p => (p.DiscoveryUrl, p.ClientAuth) = (FakeIdp.DiscoveryUrl, OidcProviderSettings.AuthSecret));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);

        Assert.Single(_calls);
    }

    /// <summary>A session from before counts as from before, whatever the clock says.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clock_set_back_before_the_address_changes_names_nobody(bool unknown)
    {
        using var client = await SignedInAsync();
        _test.Time.ClockSet -= TimeSpan.FromMinutes(2);
        await ProviderAsync(p => p.DiscoveryUrl = "https://ship2.example.com/.well-known/openid-configuration");
        await ProviderAsync(p => p.DiscoveryUrl = FakeIdp.DiscoveryUrl);
        if (unknown)
        {
            await ProviderAsync(p => p.ConnectionChanged = null, asSaved: false);
            await OidcConnection.StartAsync(_test.App.Services, Ct);
        }

        Assert.Equal(HttpStatusCode.NoContent, await ClickAsync(client));
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        // Once the clock is past it, whoever signs in counts.
        _test.Time.Offset += TimeSpan.FromMinutes(3);
        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var again = _test.Client();
        using var signedIn = await _test.SignInAsync(again, OidcPresets.Ship);
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        await ClickAsync(client);
        await ClickAsync(again);
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-2"], Assert.Single(_calls).Keys);
    }

    /// <summary>The sessions from then are refused and ended, so they can't keep everybody else out until the clock gets there.</summary>
    [Fact]
    public async Task A_clock_that_was_far_ahead_doesnt_stop_it_for_good()
    {
        _test.Time.ClockSet += TimeSpan.FromDays(400);
        using var client = await SignedInAsync();
        await ProviderAsync(p => p.DiscoveryUrl = "https://ship2.example.com/.well-known/openid-configuration");
        _test.Time.ClockSet -= TimeSpan.FromDays(400);
        await OidcConnection.StartAsync(_test.App.Services, Ct);
        await ProviderAsync(p => p.DiscoveryUrl = FakeIdp.DiscoveryUrl);

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var again = _test.Client();
        using var signedIn = await _test.SignInAsync(again, OidcPresets.Ship);
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        await ClickAsync(client);
        await ClickAsync(again);
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-2"], Assert.Single(_calls).Keys);
    }

    /// <summary>How old a click is doesn't depend on the clock, which somebody may set while SHIP asked for time.</summary>
    [Theory]
    [InlineData(10, 361, false)]
    [InlineData(-10, 361, false)]
    [InlineData(10, 121, true)]
    [InlineData(-10, 121, true)]
    public async Task Setting_the_clock_makes_a_click_neither_newer_nor_older(int ahead, int wait, bool sent)
    {
        using var client = await SignedInAsync();
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        _test.Time.ClockSet += TimeSpan.FromMinutes(ahead);
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(wait - 1)) } });
        Activity.Note((await SessionAsync(s => s.ProviderSid == "sid-1")).Id, TimeSpan.FromSeconds(10));
        _test.Time.ClockSet -= TimeSpan.FromMinutes(ahead);
        await Activity.RoundAsync(Ct);
        Assert.Equal(_test.Time.GetUtcNow().UtcDateTime.AddSeconds(-10), Assert.Single(_calls)["sid-1"], TimeSpan.FromSeconds(5));

        _test.Time.Offset += TimeSpan.FromSeconds(wait);
        await Activity.RoundAsync(Ct);

        Assert.Equal(sent ? 2 : 1, _calls.Count);
        if (sent)
        {
            Assert.Equal(_test.Time.GetUtcNow().UtcDateTime.AddSeconds(-10 - wait), _calls[1]["sid-1"], TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>An older click that comes in later, from another tab say, doesn't take the place of a newer one.</summary>
    [Fact]
    public async Task The_newest_click_counts_whatever_the_clock_says()
    {
        using var client = await SignedInAsync();
        var id = (await SessionAsync(s => s.ProviderSid == "sid-1")).Id;
        _test.Time.Offset += TimeSpan.FromMinutes(5);
        Activity.Note(id, TimeSpan.FromSeconds(100));
        _test.Time.ClockSet -= TimeSpan.FromMinutes(10);
        Activity.Note(id, TimeSpan.FromSeconds(20));
        _test.Time.ClockSet += TimeSpan.FromMinutes(10);
        Activity.Note(id, TimeSpan.FromSeconds(200));

        await Activity.RoundAsync(Ct);

        Assert.Equal(_test.Time.GetUtcNow().UtcDateTime.AddSeconds(-20), Assert.Single(_calls)["sid-1"], TimeSpan.FromSeconds(5));
    }

    /// <summary>A click from before the clock was put right still waits to be sent, before anything refuses its session.</summary>
    [Theory]
    [InlineData(10, true)]
    [InlineData(600, true)]
    [InlineData(10, false)]
    public async Task A_click_from_while_the_clock_was_ahead_names_nobody(int minutes, bool changes)
    {
        _test.Time.ClockSet += TimeSpan.FromMinutes(minutes);
        using var client = await SignedInAsync();
        await ClickAsync(client);
        _test.Time.ClockSet -= TimeSpan.FromMinutes(minutes);
        if (changes)
        {
            await ProviderAsync(p => p.DiscoveryUrl = "https://ship2.example.com/.well-known/openid-configuration");
            await ProviderAsync(p => p.DiscoveryUrl = FakeIdp.DiscoveryUrl);
            // Ended with the change, so the clock catching up doesn't bring it back.
            Assert.True((await SessionAsync(s => s.ProviderSid == "sid-1")).Revoked);
            var said = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == ProviderConnection.EndedAction).Select(a => a.Detail).SingleAsync(Ct));
            Assert.Equal("1 session(s) from ship ended: they started while the server's clock was ahead", said);
        }
        else
        {
            await ProviderAsync(p => p.ConnectionChanged = _test.Time.GetUtcNow().UtcDateTime, asSaved: false);
        }

        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);
    }

    /// <summary>Getting a token takes time, so who may be named is asked once more after it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_changes_while_ship_makes_the_token_counts(bool ends)
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        WhileMakingTheToken(() => ends
            ? ChangeAsync(s => s.ProviderSid == "sid-1", s => s.Revoked = true)
            : ProviderAsync(p => p.ClientId = "another-client"));

        await Activity.RoundAsync(Ct);

        Assert.Equal(1, _tokens);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_change_and_back_between_two_rounds_ends_the_wait_after_a_no()
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(ShipActivityState.NotAllowed, Activity.State);

        await ProviderAsync(p => p.DiscoveryUrl = "https://ship2.example.com/.well-known/openid-configuration");
        await ProviderAsync(p => p.DiscoveryUrl = FakeIdp.DiscoveryUrl);
        _test.Time.Offset += TimeSpan.FromMinutes(1);
        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var again = _test.Client();
        using var signedIn = await _test.SignInAsync(again, OidcPresets.Ship);
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        await ClickAsync(again);
        await Activity.RoundAsync(Ct);

        Assert.Equal(["sid-2"], _calls[^1].Keys);
        Assert.Equal(2, _tokens);
        Assert.Equal(ShipActivityState.On, Activity.State);
    }

    [Fact]
    public void Two_changes_at_the_same_instant_have_two_times()
    {
        var preset = OidcPresets.Find(OidcPresets.Ship)!;
        var now = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var times = new List<DateTime?>();
        var stored = new OidcProviderSettings { DiscoveryUrl = "https://a.example.test/.well-known/openid-configuration", ClientId = "home", ConnectionChanged = now };
        foreach (var address in new[] { "https://b.example.test/.well-known/openid-configuration", "https://a.example.test/.well-known/openid-configuration" })
        {
            var next = FormSnapshot.Copy(stored);
            next.DiscoveryUrl = address;
            OidcAdminRights.ForgetTrust(preset, stored, next, now);
            // As it's kept and read again.
            stored = FormSnapshot.Copy(next);
            times.Add(stored.ConnectionChanged);
        }

        Assert.Equal([now.AddTicks(1), now.AddTicks(2)], times);
    }

    /// <summary>An update, or a backup that was restored: HomePort can't know what changed before it started.</summary>
    [Fact]
    public async Task Without_a_time_nobody_is_named_until_they_sign_in_again()
    {
        using var client = await SignedInAsync();
        await ProviderAsync(p => p.ConnectionChanged = null, asSaved: false);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        var saved = await _test.WithDbAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Name == "oidc.ship", Ct));
        _test.Time.Offset += TimeSpan.FromSeconds(5);
        await OidcConnection.StartAsync(_test.App.Services, Ct);
        var started = await _test.WithDbAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Name == "oidc.ship", Ct));
        Assert.Equal(saved.Updated, started.Updated);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);

        _test.Time.Offset += TimeSpan.FromSeconds(5);
        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var again = _test.Client();
        using var signedIn = await _test.SignInAsync(again, OidcPresets.Ship);
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        // The next start leaves the time as it is.
        await OidcConnection.StartAsync(_test.App.Services, Ct);
        await ClickAsync(client);
        await ClickAsync(again);
        await Activity.RoundAsync(Ct);
        Assert.Equal(["sid-2"], Assert.Single(_calls).Keys);
    }

    /// <summary>One that isn't a time is replaced too, and the audit log says so. Another provider that can't be read is left as it is.</summary>
    [Fact]
    public async Task A_time_that_cant_be_read_is_set_at_the_start_and_recorded()
    {
        using var client = await SignedInAsync();
        const string Broken = """{"enabled":true,"clientId":"homeport","twoFactor":7}""";
        await _test.WithDbAsync(async db =>
        {
            var row = await db.Settings.SingleAsync(s => s.Name == "oidc.ship", Ct);
            var json = System.Text.Json.Nodes.JsonNode.Parse(row.Json)!;
            json[OidcConnection.Property] = new System.Text.Json.Nodes.JsonObject { ["at"] = 1 };
            row.Json = json.ToJsonString();
            db.Settings.Add(new SettingsSection { Name = "oidc.generic", Json = Broken, Updated = DateTime.UtcNow });
            db.Settings.Add(new SettingsSection { Name = "oidc.google", Json = """{"\ud800":1}""", Updated = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        await OidcConnection.StartAsync(_test.App.Services, Ct);
        await OidcConnection.StartAsync(_test.App.Services, Ct);

        var (ship, google, entries) = await _test.WithDbAsync(async db => (
            await db.Settings.AsNoTracking().Where(s => s.Name == "oidc.ship").Select(s => s.Json).SingleAsync(Ct),
            await db.Settings.AsNoTracking().Where(s => s.Name == "oidc.google").Select(s => s.Json).SingleAsync(Ct),
            await db.AuditLog.Where(a => a.Action == "settings.repair").Select(a => a.Detail).ToListAsync(Ct)));
        Assert.Equal(System.Text.Json.JsonValueKind.String, System.Text.Json.JsonElement.Parse(ship).GetProperty(OidcConnection.Property).ValueKind);
        Assert.Equal("""{"\ud800":1}""", google);
        Assert.StartsWith("Saved 'oidc.ship' again, which couldn't be read (connectionChanged)", Assert.Single(entries), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_while_homeport_gathers_who_to_name_sends_nothing()
    {
        using var client = await SignedInAsync();
        await ClickAsync(client);
        _test.Ship.Instead = null;
        var reads = 0;
        _test.Reads.Before = async text =>
        {
            if (text.Contains("\"ProviderSid\"", StringComparison.Ordinal) && reads++ == 0)
            {
                await ProviderAsync(p => p.ClientId = "another-client");
            }
        };
        await Activity.RoundAsync(Ct);
        Assert.Equal(1, reads);
        Assert.Empty(_test.Ship.Requests);
    }

    /// <summary>Signed in at one SHIP and asked for HomePort's code while the address changes: that sid is the old SHIP's.</summary>
    [Theory]
    [InlineData("address", true)]
    [InlineData("address, clock back", true)]
    [InlineData("address and back", true)]
    [InlineData("tenant", true)]
    [InlineData("client", true)]
    [InlineData("name", false)]
    [InlineData("nothing", false)]
    public async Task A_sign_in_waiting_for_its_code_ends_when_the_connection_changes(string what, bool changes)
    {
        const string key = "JBSWY3DPEHPK3PXP";
        using var first = await SignedInAsync();
        await Activity.RoundAsync(Ct);
        await ProviderAsync(p => p.TrustProviderTwoFactor = false);
        var alice = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct));
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(alice.Id), key, Ct);
        }

        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var client = _test.Client();
        using var callback = await _test.SignInAsync(client, OidcPresets.Ship);
        var page = new Uri(callback.Headers.Location!.OriginalString, UriKind.Relative);
        var html = await client.GetStringAsync(page, Ct);
        await ChangeConnectionAsync(what);
        await Activity.RoundAsync(Ct);

        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.7", page, html, "signin-2fa",
            ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", Totp.Code(key, Totp.StepAt(_test.Time.GetUtcNow()))));

        Assert.Equal(changes ? HttpStatusCode.OK : HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(changes ? 0 : 1, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.ProviderSid == "sid-2", Ct)));
        if (changes)
        {
            Assert.Contains("Please sign in again.", await done.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
    }

    /// <summary>The same while they're still at the provider. One that never had a time saved is no change.</summary>
    [Theory]
    [InlineData("address and back", true)]
    [InlineData("tenant", true)]
    [InlineData("client", true)]
    [InlineData("name", false)]
    [InlineData("never saved", false)]
    [InlineData("filled in", true)]
    public async Task A_sign_in_still_at_the_provider_ends_when_the_connection_changes(string what, bool changes)
    {
        using var first = await SignedInAsync();
        if (what is "never saved" or "filled in")
        {
            await ProviderAsync(p => p.ConnectionChanged = null, asSaved: false);
        }

        _test.Idp.Claims = new(_test.Idp.Claims!) { ["sid"] = "sid-2" };
        using var client = _test.Client();
        var authorize = await OidcTestApp.StartAsync(client, OidcPresets.Ship);
        var code = _test.Idp.Approve(authorize);
        await ChangeConnectionAsync(what);
        using var done = await client.GetAsync(new Uri($"/api/v2/oidc/ship/callback?code={code}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);

        Assert.Equal(changes ? 0 : 1, await _test.WithDbAsync(db => db.Sessions.CountAsync(s => s.ProviderSid == "sid-2", Ct)));
        if (changes)
        {
            Assert.Contains("changed while you were signing in. Please sign in again.", WebUtility.HtmlDecode(await done.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        }
    }

    /// <summary>With an address of its own, Microsoft's doesn't show the tenant.</summary>
    [Fact]
    public void Another_tenant_at_the_same_address_is_another_connection()
    {
        var stored = new OidcProviderSettings { DiscoveryUrl = FakeIdp.DiscoveryUrl, ClientId = "home", TenantId = "0a1b2c3d-0000-4000-8000-00000000abcd" };
        var next = FormSnapshot.Copy(stored);
        next.TenantId = "0a1b2c3d-0000-4000-8000-00000000abce";

        OidcAdminRights.ForgetTrust(OidcPresets.Find("entra")!, stored, next, _test.Time.GetUtcNow().UtcDateTime);

        Assert.NotEqual(OidcConnection.IdOf(stored), OidcConnection.IdOf(FormSnapshot.Copy(next)));
    }

    /// <summary>Without a secret HomePort has nothing to prove itself with, and that's when an Admin needs the line most.</summary>
    [Theory]
    [InlineData(OidcProviderSettings.AuthSecret)]
    [InlineData(OidcProviderSettings.AuthNone)]
    public async Task Ships_page_says_it_cant_work_without_a_client_secret(string auth)
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        Assert.Contains("about a minute after", await NoteAsync(OidcPresets.Ship), StringComparison.Ordinal);
        Assert.DoesNotContain("hp-ship-activity", await NoteAsync("keycloak"), StringComparison.Ordinal);

        await ProviderAsync(p => p.ClientAuth = auth);
        if (auth == OidcProviderSettings.AuthSecret)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().ApplyAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), string.Empty, Ct);
        }

        Assert.Contains("keep people signed in to SHIP. SHIP sign-in has no client secret. Make one", await NoteAsync(OidcPresets.Ship), StringComparison.Ordinal);

        await ProviderAsync(p => p.ClientId = string.Empty);
        Assert.DoesNotContain("hp-ship-activity", await NoteAsync(OidcPresets.Ship), StringComparison.Ordinal);

        async Task<string> NoteAsync(string provider)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<ShipActivityNote>(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(ShipActivityNote.ProviderId)] = provider }))).ToHtmlString());
        }
    }

    /// <summary>An Admin may save the secret in another tab.</summary>
    [Fact]
    public async Task The_line_on_an_open_page_notices_a_new_client_secret()
    {
        await _test.ConfigureAsync(OidcPresets.Ship);
        await ProviderAsync(p => p.ClientAuth = OidcProviderSettings.AuthNone);
        await using var scope = _test.App.Services.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        using var clock = new BrowserZone();
        var page = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CascadingValue<BrowserZone>>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(CascadingValue<>.Value)] = clock,
            [nameof(CascadingValue<>.ChildContent)] = (RenderFragment)(builder =>
            {
                builder.OpenComponent<ShipActivityNote>(0);
                builder.AddComponentParameter(1, nameof(ShipActivityNote.ProviderId), OidcPresets.Ship);
                builder.CloseComponent();
            }),
        })));
        Assert.Contains("no client secret", await HtmlAsync(), StringComparison.Ordinal);

        await ProviderAsync(p => p.ClientAuth = OidcProviderSettings.AuthSecret);
        clock.Tick();

        for (var tries = 0; tries < 100 && (await HtmlAsync()).Contains("no client secret", StringComparison.Ordinal); tries++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Contains("about a minute after", await HtmlAsync(), StringComparison.Ordinal);

        Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(page.ToHtmlString);
    }

    [Fact]
    public void The_line_on_ships_page_follows_the_pages_clock()
    {
        var folder = Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "Components", "Admin", "Oidc");
        var note = File.ReadAllText(Path.Combine(folder, "ShipActivityNote.razor"));
        Assert.Contains("Clock.Ticked += Refresh;", note, StringComparison.Ordinal);
        Assert.Contains("Clock.Ticked -= Refresh;", note, StringComparison.Ordinal);
        Assert.Contains("<BrowserZone><ShipActivityNote", File.ReadAllText(Path.Combine(folder, "OidcProviderAdmin.razor")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task After_a_no_homeport_asks_again_once_an_hour_or_with_another_connection(HttpStatusCode status)
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(status) { Headers = { Location = new Uri("https://elsewhere.example.com/") } });
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(ShipActivityState.NotAllowed, Activity.State);

        for (var minute = 0; minute < 59; minute++)
        {
            _test.Time.Offset += TimeSpan.FromMinutes(1);
            await ClickAsync(client);
            await Activity.RoundAsync(Ct);
        }

        Assert.Equal((1, 1), (_calls.Count, _tokens));
        _answers.Enqueue(new HttpResponseMessage(status));
        _test.Time.Offset += TimeSpan.FromMinutes(2);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(2, _calls.Count);

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(OidcPresets.Ship), "another synthetic one", Ct);
        }

        // The page stops showing the old answer, also when nobody uses HomePort.
        await Activity.RoundAsync(Ct);
        Assert.Equal((2, ShipActivityState.NotTried), (_calls.Count, Activity.State));

        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal(3, _calls.Count);
        Assert.Equal(ShipActivityState.On, Activity.State);
    }

    [Fact]
    public async Task Without_the_scope_ship_gives_no_token_and_homeport_stops_asking()
    {
        using var client = await SignedInAsync();
        _noToken = FakeShipFeed.Json(new { error = "invalid_scope" }, HttpStatusCode.BadRequest);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);

        Assert.Equal((0, 1), (_calls.Count, _tokens));
        Assert.Equal(ShipActivityState.NotAllowed, Activity.State);
        var text = ShipActivityNote.Text(Activity.State);
        Assert.Contains("open Settings, Apps (sign in with SHIP) in SHIP and turn on \"Keep SHIP sign-ins alive while people use this app\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ShipActivity.Scope, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_token_is_replaced_once_and_then_homeport_waits()
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal((2, 2, ShipActivityState.On), (_calls.Count, _tokens, Activity.State));

        // The same token again until it's nearly over.
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal((3, 2), (_calls.Count, _tokens));

        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        await Activity.RoundAsync(Ct);
        Assert.Equal((5, 3, ShipActivityState.Trouble), (_calls.Count, _tokens, Activity.State));
    }

    [Fact]
    public async Task Many_sessions_go_out_a_hundred_at_a_time()
    {
        using var client = await SignedInAsync();
        var user = (await SessionAsync(_ => true)).UserId;
        await _test.WithDbAsync(async db =>
        {
            db.Sessions.AddRange(Enumerable.Range(0, 250).Select(i => new Session
            {
                Id = $"session-{i}", UserId = user, Created = DateTime.UtcNow.AddSeconds(-30), LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1), Method = "oidc:ship", ProviderSid = $"many-{i}",
            }));
            return await db.SaveChangesAsync(Ct);
        });
        for (var i = 0; i < 250; i++)
        {
            Activity.Note($"session-{i}", TimeSpan.Zero);
        }

        await Activity.RoundAsync(Ct);

        Assert.Equal([100, 100, 50], _calls.Select(call => call.Count));
        Assert.Equal(250, _calls.SelectMany(call => call.Keys).Distinct().Count());
        Assert.Equal(1, _tokens);
    }

    /// <summary>A token that lasts less than half a minute does for its round, and never longer than it lasts.</summary>
    [Fact]
    public async Task A_short_token_is_used_for_its_round_and_not_after_its_end()
    {
        _expires = 20;
        using var client = await SignedInAsync();
        for (var i = 0; i < 150; i++)
        {
            Activity.Note($"session-{i}", TimeSpan.Zero);
        }

        var user = (await SessionAsync(_ => true)).UserId;
        await _test.WithDbAsync(async db =>
        {
            db.Sessions.AddRange(Enumerable.Range(0, 150).Select(i => new Session
            {
                Id = $"session-{i}", UserId = user, Created = DateTime.UtcNow.AddSeconds(-30), LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddDays(1), Method = "oidc:ship", ProviderSid = $"many-{i}",
            }));
            return await db.SaveChangesAsync(Ct);
        });
        await Activity.RoundAsync(Ct);
        Assert.Equal((2, 1), (_calls.Count, _tokens));

        _test.Time.Offset += TimeSpan.FromSeconds(20);
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);
        Assert.Equal((3, 2), (_calls.Count, _tokens));
    }

    /// <summary>Every call to SHIP puts its path right behind this address.</summary>
    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("//.well-known/openid-configuration")]
    [InlineData("/")]
    public async Task Ships_address_never_ends_in_a_slash(string typed)
    {
        using var client = await SignedInAsync();
        await ProviderAsync(p => p.DiscoveryUrl = FakeIdp.Issuer + typed);
        await using var scope = _test.App.Services.CreateAsyncScope();

        var (target, _) = await ShipFeedTarget.FindAsync(scope.ServiceProvider, Ct);

        Assert.Equal(FakeIdp.Issuer, target?.Issuer);
    }

    [Fact]
    public async Task A_sid_or_token_is_never_logged()
    {
        using var client = await SignedInAsync();
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        _answers.Enqueue(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await ClickAsync(client);
        await Activity.RoundAsync(Ct);

        Assert.DoesNotContain(_test.Logs.Entries, entry => entry.Message.Contains("sid-1", StringComparison.Ordinal) || entry.Message.Contains("token-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task Another_site_cant_say_somebody_is_there(string site)
    {
        using var client = await SignedInAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, ShipActivityEndpoints.Path) { Content = JsonContent.Create(new { ago = 0 }), Headers = { { "Sec-Fetch-Site", site } } };
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await Activity.RoundAsync(Ct);
        Assert.Empty(_calls);
    }

    private async Task ChangeConnectionAsync(string what)
    {
        if (what == "address, clock back")
        {
            _test.Time.ClockSet -= TimeSpan.FromMinutes(2);
        }

        if (what.StartsWith("address", StringComparison.Ordinal))
        {
            await ProviderAsync(p => p.DiscoveryUrl = "https://ship2.example.com/.well-known/openid-configuration");
        }

        await ProviderAsync(p =>
        {
            switch (what)
            {
                case "address and back":
                    p.DiscoveryUrl = FakeIdp.DiscoveryUrl;
                    break;
                case "tenant":
                    p.TenantId = "another-tenant";
                    break;
                case "client":
                    p.ClientId = "another-client";
                    break;
                case "filled in":
                    // As a start does for one that never had a time.
                    p.ConnectionChanged = _test.Time.GetUtcNow().UtcDateTime;
                    break;
                case "name":
                    p.Name = "Our sign-in";
                    break;
            }
        }, asSaved: what != "filled in");
    }

    private void WhileMakingTheToken(Func<Task> change)
    {
        var usual = _test.Ship.Instead!;
        _test.Ship.Instead = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/oidc/token")
            {
                Task.Run(change, Ct).GetAwaiter().GetResult();
            }

            return usual(request);
        };
    }

    private async Task<HttpClient> SignedInAsync()
    {
        // There from the start, as its worker sees to outside the tests.
        _ = Activity;
        await _test.ConfigureAsync(OidcPresets.Ship, provider: p => p.BackChannelLogout = true);
        await _test.NoSecondFactorAsync();
        await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        _test.Idp.Claims = new(FakeIdp.Person("sub-alice", "alice", "alice@example.test")) { ["sid"] = "sid-1", ["email_verified"] = true };
        await ProviderAsync(p => (p.TrustUsernames, p.ConnectionChanged) = (true, _test.Time.GetUtcNow().UtcDateTime.AddMinutes(-1)), asSaved: false);

        var client = _test.Client();
        using var signedIn = await _test.SignInAsync(client, OidcPresets.Ship);
        Assert.Equal("sid-1", (await SessionAsync(s => s.Method == "oidc:ship")).ProviderSid);
        // What a browser reports from the first second could be from before.
        _test.Time.Offset += TimeSpan.FromSeconds(2);
        return client;
    }

    [GeneratedRegex("name=\"PendingKey\" value=\"([^\"]+)\"")]
    private static partial Regex PendingKey();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }

    // As every way to save a provider does it.
    private async Task ProviderAsync(Action<OidcProviderSettings> change, bool asSaved = true)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(OidcPresets.Ship), Ct);
        var before = FormSnapshot.Copy(provider);
        change(provider);
        if (asSaved)
        {
            var now = await ProviderConnection.ChangedAtAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), "oidc.ship", _test.Time.GetUtcNow().UtcDateTime, Ct);
            OidcAdminRights.ForgetTrust(OidcPresets.Find(OidcPresets.Ship)!, before, provider, now);
        }

        await store.SaveAsync(OidcProviderSettings.SectionFor(OidcPresets.Ship), provider, Ct);
    }

    private static async Task PostAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(new Uri(path, UriKind.Relative), body, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> OpenAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/account/security")
        {
            Headers = { { "Sec-Fetch-User", "?1" }, { "Sec-Fetch-Mode", "navigate" }, { "Sec-Fetch-Dest", "document" }, { "Accept", "text/html" } },
        };
        return await client.SendAsync(request, Ct);
    }

    private static async Task<HttpStatusCode> ClickAsync(HttpClient client, int ago = 0)
    {
        using var response = await client.PostAsJsonAsync(new Uri(ShipActivityEndpoints.Path, UriKind.Relative), new { ago }, Ct);
        return response.StatusCode;
    }

    private Task<Session> SessionAsync(System.Linq.Expressions.Expression<Func<Session, bool>> which) => _test.WithDbAsync(db => db.Sessions.AsNoTracking().SingleAsync(which, Ct));

    private Task<int> ChangeAsync(System.Linq.Expressions.Expression<Func<Session, bool>> which, Action<Session> change) => _test.WithDbAsync(async db =>
    {
        foreach (var session in await db.Sessions.Include(s => s.User).Where(which).ToListAsync(Ct))
        {
            change(session);
        }

        return await db.SaveChangesAsync(Ct);
    });
}
