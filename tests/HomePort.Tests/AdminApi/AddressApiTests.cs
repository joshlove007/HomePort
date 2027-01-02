using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Plans;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

/// <summary>
/// HomePort's address and network settings in the admin API: who reads them, what a token may change by itself, and the plan
/// step <c>address.update</c>.
/// </summary>
public sealed class AddressApiTests : IDisposable
{
    private const string Path = "/api/admin/v1/address";
    private const string Frames = """{"frameAncestors":["https://a.example.com"]}""";
    private const string OtherFrames = """{"frameAncestors":["https://b.example.com"]}""";

    // A wide network is taken, with a warning.
    private const string Wide = """{"trustedProxyNetworks":["10.0.0.0/8"]}""";
    private static readonly string[] Direct = [AgentScopes.Read, AgentScopes.AddressWrite, AgentScopes.AdminHigh];

    private TempDirectory _data = null!;
    private HomePortFactory _factory = null!;

    public AddressApiTests() =>
        Start(("HomePort:PublicUrl", "https://portal.example.com"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"), ("HomePort:CookieDomain", ".example.com"));

    private void Start(params (string, string)[] compose)
    {
        _data = new TempDirectory();
        _factory = new HomePortFactory
        {
            DataFolder = _data.Path,
            Settings = compose,
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }),
        };
    }

    /// <summary>A new HomePort with these Compose values instead.</summary>
    private void StartAgain(params (string, string)[] compose)
    {
        Dispose();
        Start(compose);
    }

    // The one a test's browser opens, for pages.
    private void StartAtLocalhost() => StartAgain(("HomePort:PublicUrl", "http://localhost"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ManualTimers Clock => (ManualTimers)_factory.Services.GetRequiredService<TimeProvider>();

    private HomePortOptions Options => _factory.Services.GetRequiredService<HomePortOptions>();

    public void Dispose()
    {
        _factory.Dispose();
        _data.Dispose();
    }

    [Fact]
    public async Task Reading_needs_the_same_rights_as_the_page()
    {
        foreach (var (level, allowed) in new[] { (GroupLevels.Admin, true), (GroupLevels.CoAdmin, false) })
        {
            var user = await _factory.AddUserAsync($"address-reader-{level}", level);
            var token = (await TokenAsync(user, ApiToken.KindScript, [AgentScopes.Read])).Token;
            using var byToken = await SendAsync(HttpMethod.Get, token);
            using var browser = await _factory.SignedInClientAsync(user);
            using var inPerson = await browser.GetAsync(new Uri(Path, UriKind.Relative), Ct);

            // A Co-Admin's token isn't taken at all.
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, byToken.StatusCode);
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, inPerson.StatusCode);
            foreach (var answer in new[] { byToken, inPerson })
            {
                Assert.Equal(allowed, (await answer.Content.ReadAsStringAsync(Ct)).Contains("10.9.0.1", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task A_direct_change_needs_both_scopes_and_an_admin_with_a_second_step()
    {
        var owner = await OwnerAsync();
        foreach (var (scopes, missing) in new[]
        {
            (new[] { AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh }, AgentScopes.AddressWrite),
            ([AgentScopes.Read, AgentScopes.AddressWrite], AgentScopes.AdminHigh),
            ([AgentScopes.AddressWrite, AgentScopes.AdminHigh], AgentScopes.Read),
        })
        {
            using var refused = await SendAsync(HttpMethod.Patch, (await TokenAsync(owner, ApiToken.KindScript, scopes)).Token, Frames, "\"x\"");
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains(missing, (await AdminApiTests.ProblemAsync(refused)).ToString(), StringComparison.Ordinal);
        }

        var without = await _factory.AddUserAsync("address-no-2fa", GroupLevels.Admin);
        var token = (await TokenAsync(without, ApiToken.KindScript, Direct)).Token;
        using var noSecondStep = await PatchAsync(token, Frames);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.owner-second-step"), (noSecondStep.StatusCode, await CodeAsync(noSecondStep)));
        Assert.Empty(Options.FrameAncestors);
    }

    [Fact]
    public async Task A_token_that_applies_without_approval_never_changes_the_address()
    {
        var owner = await OwnerAsync();
        foreach (var scopes in new[]
        {
            new[] { AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.ConfigApply },
            [AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.ConfigApply, AgentScopes.AddressWrite],
            [AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.ConfigApply, AgentScopes.AddressWrite, AgentScopes.AdminHigh],
        })
        {
            foreach (var kind in new[] { ApiToken.KindAgent, ApiToken.KindService })
            {
                var (token, _) = await TokenAsync(owner, kind, scopes, row => (row.TrustedSince, row.OwnerScope) = (DateTime.UtcNow, kind == ApiToken.KindService ? "rigging" : null));
                using var direct = await SendAsync(HttpMethod.Patch, token, Frames, "\"x\"");
                Assert.True(direct.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, direct.StatusCode.ToString());
                using var planned = await PlanAsync(token, Frames);
                if (kind == ApiToken.KindService || scopes.Contains(AgentScopes.AddressWrite))
                {
                    Assert.True(planned.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, planned.StatusCode.ToString());
                }
                else
                {
                    // An agent's own plan waits like any other.
                    Assert.Equal("Pending", (await JsonAsync(planned)).GetProperty("status").GetString(), ignoreCase: true);
                }
            }
        }

        Assert.Empty(Options.FrameAncestors);
        Assert.Null((await RowAsync()).Pending);
    }

    [Fact]
    public async Task Going_back_to_a_wider_cookie_domain_from_Compose_is_a_warning_too()
    {
        StartAgain([("HomePort:PublicUrl", "https://portal.home.example.com"), ("HomePort:CookieDomain", ".example.com")]);
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings { Saved = new AddressValues { CookieDomain = ".home.example.com" } }, Ct));
        await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        Assert.Equal(".home.example.com", Options.CookieDomain);

        using var change = await PatchAsync(token, """{"useCompose":["cookieDomain"]}""");
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "address.warnings"), (change.StatusCode, await CodeAsync(change)));
        Assert.Equal(".home.example.com", Options.CookieDomain);
    }

    [Fact]
    public async Task A_change_starts_from_what_was_read_and_accepts_no_warning()
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);

        using var noTag = await SendAsync(HttpMethod.Patch, token, Frames);
        Assert.Equal(HttpStatusCode.PreconditionRequired, noTag.StatusCode);
        using var stale = await SendAsync(HttpMethod.Patch, token, Frames, "\"stale\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        foreach (var body in new[]
        {
            """{"publicUrl":null}""", """{"frameAncestors":null}""", """{"useCompose":null}""", """{"useCompose":[null]}""", """{"useCompose":["everything"]}""",
            """{"keepOldHost":null}""", """{"frameAncestors":["https://a.example.com"],"useCompose":["frameAncestors"]}""",
            """{"trustedProxyNetworks":["10.0.0.0/8"],"acceptWarnings":true}""", """{"frameAncestors":["https://a.example.com"],"acceptWarnings":false}""",
        })
        {
            using var invalid = await PatchAsync(token, body);
            Assert.True(invalid.StatusCode == HttpStatusCode.UnprocessableEntity, $"{body}: {invalid.StatusCode}");
        }

        using var warned = await PatchAsync(token, Wide);
        var problem = await AdminApiTests.ProblemAsync(warned);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "address.warnings"), (warned.StatusCode, problem.GetProperty("code").GetString()));
        Assert.Contains("address.update", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.NotEmpty(problem.GetProperty("warnings").EnumerateArray());

        using var changed = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var view = await JsonAsync(changed);
        Assert.Equal("saved", view.GetProperty("frameAncestors").GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Object, view.GetProperty("pending").ValueKind);
        Assert.Equal(JsonValueKind.Array, view.GetProperty("notes").ValueKind);
        Assert.Equal(["https://a.example.com"], Options.FrameAncestors);
        using var second = await PatchAsync(token, OtherFrames);
        Assert.Equal((HttpStatusCode.Conflict, "address.pending"), (second.StatusCode, await CodeAsync(second)));
    }

    [Fact]
    public async Task Tokens_wait_ten_minutes_after_a_change_nobody_kept()
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        var (other, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        using var first = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();
        Assert.Empty(Options.FrameAncestors);

        Clock.Advance(TimeSpan.FromMinutes(4));
        using var paused = await PatchAsync(token, OtherFrames);
        Assert.Equal((HttpStatusCode.TooManyRequests, "address.token-pause"), (paused.StatusCode, await CodeAsync(paused)));
        var wait = paused.Headers.RetryAfter!.Delta!.Value;
        Assert.InRange(wait, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(6));

        Clock.Advance(wait);
        using var again = await PatchAsync(token, OtherFrames);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        // Kept this time, so there's nothing to wait for.
        var admin = await AdminAsync(owner);
        Assert.Null(await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), admin));
        using var next = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        // An Admin's undo counts as not kept, for every token.
        Assert.Null(await ChangeAsync((_, call, pending) => AddressChanges.UndoAsync(call, pending, Ct), admin));
        using var undone = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.TooManyRequests, undone.StatusCode);
        using var byOther = await PatchAsync(other, """{"frameAncestors":["https://c.example.com"]}""");
        Assert.Equal((HttpStatusCode.TooManyRequests, "address.token-pause"), (byOther.StatusCode, await CodeAsync(byOther)));
    }

    [Fact]
    public async Task The_pause_ends_after_ten_minutes_also_when_the_clock_was_set_back()
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);
        using var first = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();

        Clock.Advance(TimeSpan.FromHours(-1));
        using var paused = await PatchAsync(token, OtherFrames);
        Assert.Equal(HttpStatusCode.TooManyRequests, paused.StatusCode);
        Assert.InRange(paused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromMinutes(5), AddressSettings.TokenPause);

        Clock.RunOn(AddressSettings.TokenPause);
        using var again = await PatchAsync(token, OtherFrames);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Keeping_a_token_s_change_asks_to_confirm_it_s_them_and_undoing_never_does()
    {
        await _factory.UpdateAsync(db => new SettingsStore(db, Clock).SaveAsync(StepUpSettings.Section, Confirmed.EveryTime(), Ct));
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        using var tried = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, tried.StatusCode);
        var session = await AdminAsync(owner, confirmed: false);

        var asked = await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), session);
        Assert.Equal((ConfirmGroup.Addresses, ConfirmNeed.SecondStep), (asked?.Ask?.Group, asked?.Ask?.Need));
        Assert.NotNull((await RowAsync()).Pending);

        // Confirmed once, it's used up by this change.
        var confirmed = await AdminAsync(owner);
        Assert.Null(await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), confirmed));
        Assert.Null((await RowAsync()).Pending);
        Assert.Equal(["https://a.example.com"], Options.FrameAncestors);

        using var next = await PatchAsync(token, OtherFrames);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.NotNull((await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), session))?.Ask);
        Assert.Null(await ChangeAsync((_, call, pending) => AddressChanges.UndoAsync(call, pending, Ct), session));
        Assert.Equal(["https://a.example.com"], Options.FrameAncestors);
    }

    [Fact]
    public async Task The_page_s_form_keeps_a_token_s_change_only_once_they_confirmed()
    {
        StartAtLocalhost();
        await _factory.UpdateAsync(db => new SettingsStore(db, Clock).SaveAsync(StepUpSettings.Section, Confirmed.EveryTime(), Ct));
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        using var tried = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, tried.StatusCode);
        using var browser = await _factory.SignedInClientAsync(owner);
        var html = await browser.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct);
        Assert.Contains("A script is trying new settings", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Does HomePort still work?", html, StringComparison.Ordinal);
        Assert.Contains("sites that may show HomePort: none -&gt; https://a.example.com", html, StringComparison.Ordinal);
        var field = System.Text.RegularExpressions.Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        var id = (await RowAsync()).Pending!.Id;

        Assert.EndsWith("confirmed=confirm", await KeepAsync(), StringComparison.Ordinal);
        Assert.NotNull((await RowAsync()).Pending);

        var (session, stamp) = await _factory.QueryAsync(async db =>
            (await db.Sessions.Where(s => s.UserId == owner.Id).Select(s => s.Id).FirstAsync(Ct), await db.Users.Where(u => u.Id == owner.Id).Select(u => u.SecurityStamp).SingleAsync(Ct)));
        SignInProof.Keep(_factory.Services, session, new SignInProof.FreshSignIn(stamp, "code", string.Empty));
        Assert.EndsWith("confirmed=yes", await KeepAsync(), StringComparison.Ordinal);
        Assert.Null((await RowAsync()).Pending);

        async Task<string> KeepAsync()
        {
            using var form = new FormUrlEncodedContent([new("__RequestVerificationToken", field), new(AddressEndpoints.IdField, id)]);
            using var answer = await browser.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), form, Ct);
            return answer.Headers.Location?.ToString() ?? answer.StatusCode.ToString();
        }
    }

    [Theory]
    [InlineData("https://new.example.com", true)]
    [InlineData("https://portal.example.com:8443", true)]
    [InlineData("http://portal.example.com:8443", true)]
    [InlineData("http://portal.example.com", true)]
    [InlineData("https://portal.example.com", false)]
    [InlineData("https://portal.example.com:443", false)]
    public async Task A_token_needs_a_plan_to_move_HomePort_to_another_address(string url, bool refused)
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        var body = $$"""{"publicUrl":"{{url}}"}""";
        using var direct = await PatchAsync(token, body);
        if (!refused)
        {
            Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
            return;
        }

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "address.warnings"), (direct.StatusCode, await CodeAsync(direct)));
        Assert.Equal("https://portal.example.com", Options.PublicUrl);

        // In a plan the approver sees that; an Admin moving it on the page doesn't.
        var (agent, _) = await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(agent, body);
        var plan = await JsonAsync(made);
        Assert.Contains("password resets", plan.GetProperty("steps")[0].GetProperty("warnings").ToString(), StringComparison.Ordinal);
        await using var scope = _factory.Services.CreateAsyncScope();
        var check = await _factory.Services.GetRequiredService<AddressChanges>().CheckAsync(scope.ServiceProvider,
            new AddressEdit(new AddressValues { PublicUrl = url }, new HashSet<string>(), false, false), "portal.example.com", null, Ct);
        Assert.DoesNotContain(check.Warnings, warning => warning.Contains("password resets", StringComparison.Ordinal));

        var done = await ApproveAsync(await AdminAsync(owner), plan.GetProperty("id").GetString()!, null);
        Assert.True(done.Applied, done.Error?.Message);
        Assert.Equal(url, Options.PublicUrl);
    }

    [Theory]
    [InlineData("http://portal.example.com", "https://portal.example.com", true)]
    [InlineData("http://portal.example.com:8443", "https://portal.example.com:8443", true)]
    [InlineData("http://portal.example.com", "http://portal.example.com:80", false)]
    [InlineData("https://portal.example.com:8443", "https://portal.example.com", true)]
    public async Task Another_scheme_or_port_is_another_address_for_a_token(string now, string url, bool refused)
    {
        StartAgain(("HomePort:PublicUrl", now), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"));
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);
        using var direct = await PatchAsync(token, $$"""{"publicUrl":"{{url}}"}""");
        Assert.Equal(refused ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, direct.StatusCode);
        Assert.Equal(refused, (await direct.Content.ReadAsStringAsync(Ct)).Contains("password resets", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_s_change_that_only_saves_today_s_values_is_tried_too()
    {
        StartAtLocalhost();
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        const string Pin = """{"trustedProxyNetworks":["10.9.0.1/32"]}""";
        using var pinned = await PatchAsync(token, Pin);
        Assert.Equal(HttpStatusCode.OK, pinned.StatusCode);
        Assert.Equal(JsonValueKind.Object, (await JsonAsync(pinned)).GetProperty("pending").ValueKind);
        using (var browser = await _factory.SignedInClientAsync(owner))
        {
            Assert.Contains("trusted proxies: stays the same, and is saved in HomePort instead of coming from Compose",
                await browser.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct), StringComparison.Ordinal);
        }

        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();
        Assert.Null((await RowAsync()).Saved.TrustedProxyNetworks);
        using var paused = await PatchAsync(token, Pin);
        Assert.Equal(HttpStatusCode.TooManyRequests, paused.StatusCode);

        // An Admin's own needs nobody to try it.
        var edit = new AddressEdit(new AddressValues { TrustedProxyNetworks = ["10.9.0.1/32"] }, new HashSet<string>(), false, false);
        Assert.Null(await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit, "portal.example.com", null, Ct)).Error, await AdminAsync(owner)));
        Assert.NotNull((await RowAsync()).Saved.TrustedProxyNetworks);
        Assert.Null((await RowAsync()).Pending);
    }

    [Fact]
    public async Task The_plan_page_says_what_only_comes_from_elsewhere()
    {
        StartAtLocalhost();
        var owner = await OwnerAsync();
        var (agent, _) = await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(agent, """{"trustedProxyNetworks":["10.9.0.1/32"],"frameAncestors":["https://a.example.com"]}""");
        var id = (await JsonAsync(made)).GetProperty("id").GetString()!;
        using var browser = await _factory.SignedInClientAsync(owner);
        var html = await browser.GetStringAsync(new Uri("/admin/plans/" + id, UriKind.Relative), Ct);

        Assert.Matches("Changes HomePort(&#x27;|')s <span class=\"hp-plan-untrusted\">address and network settings</span>", html);
        Assert.Contains("stays the same, and is saved in HomePort instead of coming from Compose", html, StringComparison.Ordinal);
        Assert.Equal(1, html.Split("hp-plan-before").Length - 1);
    }

    [Fact]
    public async Task Every_trial_s_page_says_what_changes_and_who_started_it()
    {
        StartAtLocalhost();
        var owner = await OwnerAsync();
        var (agent, _) = await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(agent, Frames);
        var id = (await JsonAsync(made)).GetProperty("id").GetString()!;
        var approver = await OwnerAsync();
        var done = await ApproveAsync(await AdminAsync(approver), id, null);
        Assert.True(done.Applied, done.Error?.Message);
        await ShowsAsync($"{approver.Username} approved plan {id} of API token &quot;address&quot;.");

        Assert.Null(await ChangeAsync((_, call, pending) => AddressChanges.UndoAsync(call, pending, Ct), await AdminAsync(owner)));
        var edit = new AddressEdit(new AddressValues { FrameAncestors = ["https://a.example.com"] }, new HashSet<string>(), false, false);
        Assert.Null(await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit, "portal.example.com", null, Ct)).Error, await AdminAsync(owner)));
        await ShowsAsync($"{owner.Username} changed them.");

        async Task ShowsAsync(string who)
        {
            using var browser = await _factory.SignedInClientAsync(owner);
            var html = await browser.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct);
            Assert.Contains(who, html, StringComparison.Ordinal);
            Assert.Contains("sites that may show HomePort: none -&gt; https://a.example.com", html, StringComparison.Ordinal);
            Assert.Contains("Does HomePort still work?", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_public_address_every_name_goes_on_answering_while_the_first_one_waits(bool byPlan)
    {
        StartAgain();
        var owner = await OwnerAsync();
        await TryAsync();
        Assert.Equal("http://new.example.com", Options.PublicUrl);
        foreach (var host in new[] { "box.example.com", "other.example.com", "new.example.com" })
        {
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(host));
        }

        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();
        Assert.Null(Options.PublicUrl);

        // Kept: only its own names, as ever.
        await TryAsync();
        Assert.Null(await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), await AdminAsync(owner)));
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.OK), (await StatusAsync("other.example.com"), await StatusAsync("new.example.com")));

        async Task TryAsync()
        {
            if (byPlan)
            {
                var done = await ApproveNewAsync(owner, """{"publicUrl":"http://new.example.com"}""", "box.example.com");
                Assert.True(done.Applied, done.Error?.Message);
                return;
            }

            var edit = new AddressEdit(new AddressValues { PublicUrl = "http://new.example.com" }, new HashSet<string>(), false, false);
            Assert.Null(await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit, "box.example.com", null, Ct)).Error, await AdminAsync(owner)));
        }

        async Task<HttpStatusCode> StatusAsync(string host)
        {
            using var client = _factory.AnonymousClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
            request.Headers.Host = host;
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task Without_a_public_address_a_cookie_domain_is_checked_against_the_approver_s_name()
    {
        StartAgain();
        var owner = await OwnerAsync();
        const string Body = """{"cookieDomain":".home.example.com"}""";
        using var direct = await PatchAsync((await TokenAsync(owner, ApiToken.KindScript, Direct)).Token, Body);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "address.warnings"), (direct.StatusCode, await CodeAsync(direct)));

        Assert.Equal("plan.page-only", (await ApproveNewAsync(owner, Body, null)).Error?.Code);
        Assert.Contains("isn't under .home.example.com", (await ApproveNewAsync(owner, Body, "box.example.com")).Error?.Message, StringComparison.Ordinal);
        Assert.Null(Options.CookieDomain);
        var done = await ApproveNewAsync(owner, Body, "portal.home.example.com");
        Assert.True(done.Applied, done.Error?.Message);
        Assert.Equal(".home.example.com", Options.CookieDomain);
    }

    [Fact]
    public async Task An_admin_on_the_page_replaces_what_a_token_tries()
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        using var tried = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, tried.StatusCode);
        var admin = await AdminAsync(owner);
        var trial = (await RowAsync()).Pending!;
        var edit = new AddressEdit(new AddressValues { AdditionalHosts = ["other.example.com"] }, new HashSet<string>(), KeepOldHost: false, AcceptWarnings: false);

        // Only once the page has said so.
        Assert.Equal("address.pending", (await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit, "portal.example.com", null, Ct)).Error, admin))?.Code);
        Assert.Null(await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit with { Replaces = trial.Id }, "portal.example.com", null, Ct)).Error, admin));

        Assert.Empty(Options.FrameAncestors);
        Assert.Equal(["other.example.com"], Options.AdditionalHosts);
        var row = await RowAsync();
        Assert.Null(row.Pending!.TokenId);
        Assert.Null(row.Pending.Previous.FrameAncestors);
        using var paused = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.Conflict, paused.StatusCode);

        // Going back goes to what was there before both.
        Clock.Advance(AddressSettings.ConfirmWithinOnceReached + TimeSpan.FromSeconds(1));
        await TickAsync();
        Assert.Empty(Options.AdditionalHosts);
        Assert.Empty(Options.FrameAncestors);
        Assert.Contains("API token 'address'", await _factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == AddressChanges.UndoAction).OrderBy(a => a.Id).Select(a => a.Detail).FirstAsync(Ct)), StringComparison.Ordinal);
    }

    /// <summary>Never shown as if nothing were saved, and never written over by a token, alone or in a plan.</summary>
    [Theory]
    [InlineData("""{"saved":7}""")]
    [InlineData("""{"saved":null}""")]
    [InlineData("""{"saved":{"frameAncestors":[null]}}""")]
    [InlineData("""{"saved":{"trustedProxyNetworks":[null],"additionalHosts":[null]},"formerCookieDomains":[null]}""")]
    [InlineData("not json")]
    public async Task Saved_settings_that_can_t_be_read_are_answered_as_that(string damaged)
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        var (agent, _) = await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(agent, Frames);
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var plan = (await JsonAsync(made)).GetProperty("id").GetString()!;
        using var read = await SendAsync(HttpMethod.Get, token);
        var etag = read.Headers.ETag!.ToString();
        await StoreAsync(damaged);

        using var unreadable = await SendAsync(HttpMethod.Get, token);
        using var change = await SendAsync(HttpMethod.Patch, token, Frames, etag);
        using var planned = await PlanAsync(agent, Frames);
        foreach (var response in new[] { unreadable, change, planned })
        {
            Assert.Equal((HttpStatusCode.Conflict, "settings.unreadable"), (response.StatusCode, await CodeAsync(response)));
        }

        var approved = await ApproveAsync(await AdminAsync(owner), plan, null);
        Assert.False(approved.Applied);
        Assert.Contains(PlanRunner.UnreadableSettings.Message, approved.Message, StringComparison.Ordinal);
        Assert.Equal(damaged, await StoredAsync());
        Assert.Empty(Options.FrameAncestors);

        // An Admin sets them up again on the page.
        Assert.Null(await ChangeAsync(async (changes, call, _) =>
            (await changes.SaveAsync(call, new AddressEdit(new AddressValues { FrameAncestors = ["https://b.example.com"] }, new HashSet<string>(), true, AcceptWarnings: true), null, null, Ct)).Error,
            await AdminAsync(owner)));
        using var again = await SendAsync(HttpMethod.Get, token);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    /// <summary>The same answer as for every other reader, so a waiting change never looks like none.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"formerCookieDomains":[]}""")]
    [InlineData("""{"pending":{}}""")]
    [InlineData("""{"saved":7}""")]
    public async Task While_a_change_waits_a_row_without_it_is_answered_as_unreadable(string damaged)
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        var (agent, _) = await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var tried = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, tried.StatusCode);
        await StoreAsync(damaged);

        using var read = await SendAsync(HttpMethod.Get, token);
        using var change = await SendAsync(HttpMethod.Patch, token, OtherFrames, tried.Headers.ETag!.ToString());
        using var planned = await PlanAsync(agent, OtherFrames);
        foreach (var response in new[] { read, change, planned })
        {
            Assert.Equal((HttpStatusCode.Conflict, "settings.unreadable"), (response.StatusCode, await CodeAsync(response)));
        }
    }

    /// <summary>HomePort can run on older values for a few seconds after the row changed, by the admin command for example.</summary>
    [Theory]
    [InlineData("""{"publicUrl":"https://moved.example.com"}""")]
    [InlineData("""{"trustedProxyNetworks":["10.9.0.1/32","10.0.0.0/8"]}""")]
    public async Task A_change_is_compared_with_what_is_saved_not_with_what_still_runs(string values)
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);
        await StoreAsync($$"""{"saved":{{values}}}""");
        await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        await StoreAsync("""{"saved":{}}""");

        using var change = await PatchAsync(token, values);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "address.warnings"), (change.StatusCode, await CodeAsync(change)));
        Assert.Null((await RowAsync()).Pending);
    }

    [Fact]
    public async Task An_admin_s_change_is_tried_when_homeport_still_runs_on_the_same_values()
    {
        var owner = await OwnerAsync();
        await StoreAsync("""{"saved":{"publicUrl":"https://moved.example.com"}}""");
        await _factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        await StoreAsync("""{"saved":{}}""");

        await TryAsync(owner, new AddressValues { PublicUrl = "https://moved.example.com" });
        Assert.Equal("https://portal.example.com", (await RowAsync()).Pending!.OldPublicUrl);
    }

    /// <summary>A name that's only on trial gives nobody anything that would stay.</summary>
    [Fact]
    public async Task Rights_go_by_the_settled_values()
    {
        StartAgain(("HomePort:PublicUrl", "https://portal.example.com"));
        var owner = await OwnerAsync();
        var (trusted, _) = await TokenAsync(owner, ApiToken.KindService, [AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.GateRead, AgentScopes.GateWrite, AgentScopes.CertificatesWrite],
            token => (token.TrustedSince, token.OwnerScope) = (DateTime.UtcNow, "rigging"));
        await TryAsync(owner, new AddressValues { CookieDomain = ".example.com", AdditionalHosts = ["tried.portal.example.com"] });

        foreach (var host in new[] { "other.example.com", "tried.portal.example.com" })
        {
            using var refused = await ImportAsync(trusted, host);
            Assert.Equal((HttpStatusCode.Forbidden, "auth.high-risk"), (refused.StatusCode, await CodeAsync(refused)));
        }

        using var certificate = await SendAsync(HttpMethod.Post, trusted, """{"id":"c1","names":["other.example.com"],"newKey":false}""", path: "/api/admin/v1/certificates/requests");
        Assert.Equal("certificates.name-not-allowed", await CodeAsync(certificate));
        using var own = await ImportAsync(trusted, "app.portal.example.com");
        Assert.True(own.IsSuccessStatusCode, await own.Content.ReadAsStringAsync(Ct));

        // Once an Admin keeps it, it counts.
        Assert.Null(await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), await AdminAsync(owner)));
        using var kept = await ImportAsync(trusted, "other.example.com");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
    }

    [Fact]
    public async Task HomePort_s_address_before_and_after_a_waiting_change_is_never_an_app_s()
    {
        var owner = await OwnerAsync();
        var (token, _) = await TokenAsync(owner, ApiToken.KindScript, [AgentScopes.Read, AgentScopes.GateRead, AgentScopes.GateWrite, AgentScopes.AdminHigh]);
        await TryAsync(owner, new AddressValues { PublicUrl = "https://moved.example.com" });
        foreach (var host in new[] { "portal.example.com", "moved.example.com" })
        {
            using var refused = await ImportAsync(token, host);
            Assert.Contains("HomePort's own host", (await refused.Content.ReadAsStringAsync(Ct)).Replace("\\u0027", "'", StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_gate_needs_an_address_that_stays()
    {
        StartAgain();
        var owner = await OwnerAsync();
        await TryAsync(owner, new AddressValues { PublicUrl = "https://portal.example.com" });
        Assert.Contains("PublicUrl", (await TurnOnAsync())?.Message, StringComparison.Ordinal);
        Assert.Null(await ChangeAsync((changes, call, pending) => changes.ConfirmAsync(call, pending, Ct), await AdminAsync(owner)));
        Assert.Null(await TurnOnAsync());

        async Task<AdminError?> TurnOnAsync() => await ChangeAsync((_, call, _) =>
            GateAdmin.SaveSettingsAsync(call.Db, call.Caller, call.Time, Options, true, null, _ => Task.FromResult<AdminError?>(null)), await AdminAsync(owner));
    }

    [Theory]
    [InlineData(".example.com", ".portal.example.com", false)]
    [InlineData(".portal.example.com", ".example.com", true)]
    [InlineData(null, ".portal.example.com", true)]
    public async Task A_cookie_domain_that_reaches_more_names_needs_an_admin(string? now, string next, bool warns)
    {
        StartAgain([("HomePort:PublicUrl", "https://portal.example.com"), .. now is null ? Array.Empty<(string, string)>() : [("HomePort:CookieDomain", now)]]);
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct);
        using var change = await PatchAsync(token, $$"""{"cookieDomain":"{{next}}"}""");
        Assert.Equal(warns ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, change.StatusCode);
        if (warns)
        {
            Assert.Equal("address.warnings", await CodeAsync(change));
        }
    }

    private async Task TryAsync(User owner, AddressValues values)
    {
        var edit = new AddressEdit(values, new HashSet<string>(), KeepOldHost: false, AcceptWarnings: true);
        Assert.Null(await ChangeAsync(async (changes, call, _) => (await changes.SaveAsync(call, edit, "portal.example.com", null, Ct)).Error, await AdminAsync(owner)));
        Assert.NotNull((await RowAsync()).Pending);
    }

    private Task<HttpResponseMessage> ImportAsync(string token, string host) => SendAsync(HttpMethod.Post, token,
        $$"""{"format":"homeport-gate/1.1","apps":[{"host":"{{host}}","upstream":"http://192.168.0.30:8096","mode":"open"}]}""", path: "/api/admin/v1/gate/import?preview=false");

    [Fact]
    public async Task A_plan_that_only_saves_today_s_values_is_tried_too()
    {
        var done = await ApproveNewAsync(await OwnerAsync(), """{"trustedProxyNetworks":["10.9.0.1/32"]}""", "portal.example.com");
        Assert.True(done.Applied, done.Error?.Message);
        Assert.True(done.TriesAddress);
        var pending = (await RowAsync()).Pending!;
        Assert.Null(pending.TokenId);
        Clock.Advance(AddressSettings.ConfirmWithin);
        await TickAsync();
        Assert.Null((await RowAsync()).Saved.TrustedProxyNetworks);
    }

    [Fact]
    public async Task A_plan_changes_the_address_alone_and_only_for_an_admin_s_token_that_reads()
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.ConfigApply]);
        using var two = await SendAsync(HttpMethod.Post, token, """{"steps":[{"op":"address.update","body":{"frameAncestors":[]}},{"op":"category.create","body":{"name":"x"}}]}""", path: "/api/admin/v1/plans");
        Assert.Equal("plan.address-alone", await CodeAsync(two));
        var (blind, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.ConfigPlan]);
        using var cannotRead = await PlanAsync(blind, Wide);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), (cannotRead.StatusCode, await CodeAsync(cannotRead)));

        using var made = await PlanAsync(token, Wide);
        var plan = await JsonAsync(made);
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        Assert.Equal("High", plan.GetProperty("risk").GetString());
        Assert.NotEmpty(plan.GetProperty("steps")[0].GetProperty("warnings").EnumerateArray());
        Assert.Null((await RowAsync()).Pending);

        // Nobody else's token sees it.
        var (reader, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var others = await SendAsync(HttpMethod.Get, reader, path: "/api/admin/v1/plans/" + plan.GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, others.StatusCode);
        using var list = await SendAsync(HttpMethod.Get, reader, path: "/api/admin/v1/plans");
        Assert.DoesNotContain("10.0.0.0", await list.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approving_confirms_it_s_them_starts_the_trial_and_names_both_in_the_alert()
    {
        var (token, tokenId) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(token, Wide);
        var id = (await JsonAsync(made)).GetProperty("id").GetString()!;
        await _factory.UpdateAsync(db => new SettingsStore(db, Clock).SaveAsync(StepUpSettings.Section, Confirmed.EveryTime(), Ct));
        var approver = await OwnerAsync();
        var session = await AdminAsync(approver, confirmed: false);
        await ScanAsync();

        var asked = await ApproveAsync(session, id, null);
        Assert.False(asked.Applied);
        Assert.NotNull(asked.Error);
        Assert.Null((await RowAsync()).Pending);

        var byCommand = await ApproveAsync(session, id, null, AdminCall.ForCommandLine);
        Assert.Equal("plan.page-only", byCommand.Error?.Code);

        var done = await ApproveAsync(session, id, await CodeAsync(approver));
        Assert.True(done.Applied, done.Message + done.Error?.Message);
        Assert.True(done.TriesAddress);
        Assert.Equal("10.0.0.0/8", Assert.Single(Options.TrustedProxyNetworks));
        var pending = (await RowAsync()).Pending!;
        Assert.Equal((approver.Username, null), (pending.By, pending.TokenId));

        var entry = await _factory.QueryAsync(db => db.AuditLog.AsNoTracking().OrderBy(a => a.Id).LastAsync(a => a.Action == AddressChanges.UpdateAction, Ct));
        Assert.Equal($"plan:{id}", entry.Via);
        var alert = Assert.Single(await ScanAsync(), a => a.Title == "Address or network settings changed");
        Assert.StartsWith($"{approver.Username} approved a plan of API token {tokenId} (\"address\"), which changed", alert.Text, StringComparison.Ordinal);

        // The token's pause is for what it does by itself; the trial still ends by itself.
        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();
        Assert.Equal(["10.9.0.1/32"], Options.TrustedProxyNetworks);
        Assert.Null((await RowAsync()).TokenTrialEnded);
    }

    [Fact]
    public async Task Approving_asks_what_the_address_page_asks_also_when_plans_don_t()
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(token, Wide);
        var id = (await JsonAsync(made)).GetProperty("id").GetString()!;
        var settings = Confirmed.EveryTime();
        settings.Choose(ConfirmGroup.Plans, ConfirmChoice.Never);
        await _factory.UpdateAsync(db => new SettingsStore(db, Clock).SaveAsync(StepUpSettings.Section, settings, Ct));
        var approver = await OwnerAsync();
        var session = await AdminAsync(approver, confirmed: false);

        var asked = await ApproveAsync(session, id, null);
        Assert.Equal(ConfirmGroup.Addresses, asked.Error?.Ask?.Group);
        Assert.Null((await RowAsync()).Pending);
        var done = await ApproveAsync(session, id, await CodeAsync(approver));
        Assert.True(done.Applied, done.Error?.Message);
    }

    [Theory]
    [InlineData("values")]
    [InlineData("device")]
    [InlineData("trial")]
    public async Task A_plan_is_not_applied_once_something_about_it_differs(string what)
    {
        var (token, _) = await TokenAsync(await OwnerAsync(), ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan]);
        using var made = await PlanAsync(token, Wide);
        var id = (await JsonAsync(made)).GetProperty("id").GetString()!;
        var approver = await OwnerAsync();
        var session = await AdminAsync(approver);
        switch (what)
        {
            case "values":
                await _factory.UpdateAsync(async db =>
                {
                    var (settings, _, _) = await AddressSettings.ReadAsync(db, Ct);
                    settings.Saved.FrameAncestors = ["https://z.example.com"];
                    await new SettingsStore(db, Clock).SaveAsync(AddressSettings.Section, settings, Ct);
                });
                break;
            case "device":
                await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == approver.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.IpAddress, "10.1.2.3"), Ct));
                break;
            default:
                using (var tried = await PatchAsync((await TokenAsync(await OwnerAsync(), ApiToken.KindScript, Direct)).Token, Frames))
                {
                    Assert.Equal(HttpStatusCode.OK, tried.StatusCode);
                }

                break;
        }

        var refused = await ApproveAsync(session, id, await CodeAsync(approver));

        Assert.False(refused.Applied);
        Assert.Equal(what == "trial" ? "address.pending" : "plan.stale", refused.Error?.Code);
        Assert.DoesNotContain("10.0.0.0/8", Options.TrustedProxyNetworks);
        if (what != "trial")
        {
            return;
        }

        // The plan still waits, and works once the other change has ended.
        Clock.Advance(AddressSettings.ConfirmWithin + TimeSpan.FromSeconds(1));
        await TickAsync();
        var later = await ApproveAsync(session, id, await CodeAsync(approver));
        Assert.True(later.Applied, later.Error?.Message);
    }

    [Fact]
    public async Task The_alert_names_the_token_that_changed_it_by_itself()
    {
        var owner = await OwnerAsync();
        var (token, id) = await TokenAsync(owner, ApiToken.KindScript, Direct);
        await ScanAsync();
        using var changed = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        var alert = Assert.Single(await ScanAsync(), a => a.Title == "Address or network settings changed");
        Assert.True(alert.Always);
        Assert.StartsWith($"API token {id} (\"address\") of {owner.Username} changed", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_scope_is_only_for_a_script_s_token_with_what_it_needs()
    {
        var owner = await OwnerAsync();
        foreach (var (kind, scopes) in new[]
        {
            (ApiToken.KindAgent, Direct), (ApiToken.KindService, [AgentScopes.Read, AgentScopes.AddressWrite]),
            (ApiToken.KindScript, [AgentScopes.AddressWrite, AgentScopes.AdminHigh]), (ApiToken.KindScript, [AgentScopes.Read, AgentScopes.AddressWrite]),
        })
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var (created, error) = await ApiTokensAdmin.CreateAsync(Confirmed.Page(scope.ServiceProvider, owner), new ApiTokensAdmin.TokenRequest("address", 1, scopes)
            {
                Kind = kind, AgentName = "Agent", OwnerScope = kind == ApiToken.KindService ? "rigging" : null,
            }, Ct);
            Assert.Null(created);
            Assert.Contains("address:write", error!.Message, StringComparison.Ordinal);
        }
    }

    private async Task<User> OwnerAsync()
    {
        var owner = await _factory.AddUserAsync("address-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), Totp.NewSecret(), Ct);
        return owner;
    }

    private async Task<string> CodeAsync(User user)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var secret = await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(user.Id), Ct);
        return Totp.Code(secret!, Totp.StepAt(Clock.GetUtcNow()));
    }

    /// <summary>The Admin in a browser; <paramref name="confirmed"/>: they just confirmed it's them.</summary>
    private async Task<CurrentUser> AdminAsync(User user, bool confirmed = true)
    {
        using var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Ct));
        if (confirmed)
        {
            var stamp = await _factory.QueryAsync(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).SingleAsync(Ct));
            SignInProof.Keep(_factory.Services, session, new SignInProof.FreshSignIn(stamp, "code", string.Empty));
        }

        return new CurrentUser(user.Id, user.Username, user.GroupId, session);
    }

    private async Task<(string Token, int Id)> TokenAsync(User owner, string kind, string[] scopes, Action<ApiToken>? change = null)
    {
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "address", Kind = kind, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(5),
        };
        change?.Invoke(row);
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Ct);
        });
        return (token, row.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string token, string? body = null, string? etag = null, string path = Path)
    {
        using var client = _factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request, Ct);
    }

    // Reads, then sends the ETag along.
    private async Task<HttpResponseMessage> PatchAsync(string token, string body)
    {
        using var read = await SendAsync(HttpMethod.Get, token);
        return await SendAsync(HttpMethod.Patch, token, body, read.Headers.ETag!.ToString());
    }

    private Task<HttpResponseMessage> PlanAsync(string token, string body) =>
        SendAsync(HttpMethod.Post, token, $$"""{"steps":[{"op":"address.update","body":{{body}}}]}""", path: "/api/admin/v1/plans");

    /// <summary>A token's plan for <paramref name="body"/>, approved by <paramref name="owner"/> with HomePort open at <paramref name="host"/>.</summary>
    private async Task<PlansAdmin.Outcome> ApproveNewAsync(User owner, string body, string? host)
    {
        using var made = await PlanAsync((await TokenAsync(owner, ApiToken.KindAgent, [AgentScopes.Read, AgentScopes.ConfigPlan])).Token, body);
        return await ApproveAsync(await AdminAsync(owner), (await JsonAsync(made)).GetProperty("id").GetString()!, null, host: host);
    }

    private async Task<PlansAdmin.Outcome> ApproveAsync(CurrentUser approver, string id, string? code, Func<IServiceProvider, AdminCall>? by = null, string? host = "portal.example.com")
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var hash = await _factory.QueryAsync(db => db.AgentPlans.Where(p => p.Id == id).Select(p => p.Hash).SingleAsync(Ct));
        return await PlansAdmin.ApproveAsync(by?.Invoke(scope.ServiceProvider) ?? AdminCall.ForPage(scope.ServiceProvider, approver) with { RequestHost = host }, id, hash, code, Ct);
    }

    private async Task<AdminError?> ChangeAsync(Func<AddressChanges, AdminCall, string?, Task<AdminError?>> change, CurrentUser admin)
    {
        var changes = _factory.Services.GetRequiredService<AddressChanges>();
        var pending = (await RowAsync()).Pending?.Id;
        await using var scope = _factory.Services.CreateAsyncScope();
        var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => change(changes, AdminCall.ForPage(scope.ServiceProvider, admin), pending), Ct);
        await changes.RefreshAsync(Ct);
        return error;
    }

    private Task StoreAsync(string json) => _factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == AddressSettings.Section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = AddressSettings.Section, Json = json, Updated = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    });

    private Task<string> StoredAsync() => _factory.QueryAsync(db => db.Settings.Where(s => s.Name == AddressSettings.Section).Select(s => s.Json).SingleAsync(Ct));

    private async Task<AddressSettings> RowAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return (await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings;
    }

    private Task TickAsync() => _factory.Services.GetRequiredService<AddressChanges>().TickAsync(read: true, Ct);

    private Task<IReadOnlyList<SecurityAlert>> ScanAsync() => _factory.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static async Task<string?> CodeAsync(HttpResponseMessage response) => (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString();
}
