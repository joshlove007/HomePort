using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Confirming sensitive actions: a single sign-on second step in place of a HomePort code, and its settings.</summary>
public sealed class StepUpTests : IDisposable
{
    private const string Totp32 = "JBSWY3DPEHPK3PXP";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task A_providers_second_step_counts_for_its_window_and_no_longer()
    {
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (user, _) = await SignedInAsync("pwd", "mfa");

        Assert.True(await CountsAsync(user));
        _test.Time.Offset = new TimeSpan(7, 59, 0);
        Assert.True(await CountsAsync(user));
        _test.Time.Offset = new TimeSpan(8, 1, 0);
        Assert.False(await CountsAsync(user));
        await SaveSettingsAsync(new StepUpSettings { Hours = 9 });
        Assert.True(await CountsAsync(user));
    }

    [Fact]
    public async Task The_window_counts_from_auth_time_when_the_provider_reports_it()
    {
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.AddHours(-9).ToUnixTimeSeconds();
        var (user, _) = await SignedInAsync("pwd", "mfa");

        Assert.False(await CountsAsync(user));
    }

    [Fact]
    public async Task It_counts_only_for_that_persons_proved_live_session_at_a_trusted_enabled_provider()
    {
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (user, session) = await SignedInAsync("pwd", "mfa");
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);

        // Someone else's session, no session, a token.
        Assert.False(await CountsAsync(other, sessionId: session));
        Assert.False(await CountsAsync(user, sessionId: "none"));
        Assert.False(await CountsAsync(user, via: AdminVia.Token(1, "agent")));

        await SaveSettingsAsync(new StepUpSettings { AcceptSso = false });
        Assert.False(await CountsAsync(user));
        await SaveSettingsAsync(new StepUpSettings());

        await ReconfigureAsync(p => p.TrustProviderTwoFactor = false);
        Assert.False(await CountsAsync(user));
        await ReconfigureAsync(p => p.Enabled = false);
        Assert.False(await CountsAsync(user));
        await ReconfigureAsync();
        Assert.True(await CountsAsync(user));

        // Settings saved since the session began: it could have been pointed anywhere.
        await _test.ConfigureAsync();
        Assert.False(await CountsAsync(user));
        await AgeSettingsAsync();

        // An identity linked after the session began.
        await UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddHours(1)), Ct));
        Assert.False(await CountsAsync(user));
        await UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        Assert.True(await CountsAsync(user));
    }

    [Fact]
    public async Task Someone_with_no_HomePort_code_turns_on_apply_without_approval_with_their_providers_second_step()
    {
        var (user, session) = await SignedInAsync("pwd", "totp", "mfa");
        var token = new ApiToken
        {
            Name = "Rigging for alice",
            Kind = ApiToken.KindService,
            OwnerScope = "rigging",
            TokenHash = ApiToken.HashOf("synthetic"),
            Scopes = "config:plan",
            UserId = user.Id,
            Created = DateTime.UtcNow,
            Expires = DateTime.UtcNow.AddDays(1),
        };
        await UpdateAsync(async db =>
        {
            db.ApiTokens.Add(token);
            return await db.SaveChangesAsync(Ct);
        });

        async Task<AdminError?> TurnOnAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return await ApiTokenTrust.SetAsync(AdminCall.ForPage(scope.ServiceProvider, Caller(user, session)), token.Id, true, null, Ct);
        }

        // It asks every time, so the sign-in isn't enough and confirming there again is.
        Assert.Equal("token.trust-needs-2fa", (await TurnOnAsync())?.Code);
        using (await CallbackAsync(_client!, await StartConfirmAsync(_client!)))
        {
        }

        Assert.Null(await TurnOnAsync());
        Assert.NotNull((await _test.WithDbAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(Ct))).TrustedSince);
    }

    [Fact]
    public async Task Asking_for_less_needs_confirming_and_is_recorded()
    {
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var session = await SessionAsync();
        var off = new StepUpSettings { Required = false };
        // A sign-in just now does for somebody with nothing to confirm with.
        await UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow.AddHours(-1)), Ct));

        Assert.Equal("stepup.needs-2fa", (await SaveAsync(admin, session, off, null))?.Code);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Totp32, Ct);
        }

        Assert.Equal("stepup.code", (await SaveAsync(admin, session, off, null))?.Code);
        Assert.Equal("stepup.code", (await SaveAsync(admin, session, new StepUpSettings { Hours = 9 }, null))?.Code);

        // Asking for more needs nothing.
        Assert.Null(await SaveAsync(admin, session, new StepUpSettings { Hours = 2 }, null));
        Assert.Equal("stepup.code", (await SaveAsync(admin, session, new StepUpSettings { Hours = 3 }, null))?.Code);
        Assert.Null(await SaveAsync(admin, session, off, Code()));

        Assert.True(await CountsAsync(admin, sessionId: session));
        Assert.Equal([StepUpAdmin.UpdateAction, StepUpAdmin.WeakenAction], await _test.WithDbAsync(db => db.AuditLog
            .Where(a => a.Action.StartsWith("stepup.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
        Assert.Equal("stepup.forbidden", (await SaveAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin), session, new StepUpSettings(), null))?.Code);
    }

    [Fact]
    public async Task Confirming_at_the_provider_again_renews_this_session_only()
    {
        var (user, session) = await SignedInAsync("pwd", "mfa");
        _test.Time.Offset = TimeSpan.FromHours(9);
        Assert.False(await CountsAsync(user));
        var client = _client!;

        var authorize = await StartConfirmAsync(client);
        var query = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal("login", query["prompt"]);
        Assert.Equal("0", query["max_age"]);
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using var back = await CallbackAsync(client, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.True(await CountsAsync(user));
        var row = Assert.Single(await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct)));
        Assert.Equal(session, row.Id);
        Assert.StartsWith("mfa:keycloak#", row.ConfirmedProvider, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("mfa")]
    [InlineData("stale")]
    public async Task A_confirmation_that_proves_too_little_changes_nothing(string outcome)
    {
        var (user, _) = await SignedInAsync("pwd", "mfa");
        _test.Time.Offset = TimeSpan.FromHours(9);
        var before = await ConfirmedAtAsync();
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case "account":
                _test.Idp.Claims["sub"] = "sub-mallory";
                break;
            case "mfa":
                _test.Idp.Claims["amr"] = new[] { "pwd" };
                break;
            default:
                _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddHours(-1).ToUnixTimeSeconds();
                break;
        }

        using var back = await CallbackAsync(_client!, await StartConfirmAsync(_client!));

        Assert.Equal("/admin/plans/pl_1?confirm=" + outcome, back.Headers.Location!.OriginalString);
        Assert.Equal(before, await ConfirmedAtAsync());
        Assert.False(await CountsAsync(user));
    }

    [Theory]
    [InlineData("pwd otp", null, false)]
    [InlineData("pwd swk", "https://id.example.test/other", false)]
    [InlineData("pwd swk mfa", null, true)]
    [InlineData("pwd otp", "https://id.example.test/mfa", true)]
    public async Task Only_a_provider_that_says_it_asked_for_a_second_step_starts_the_hours(string amr, string? acr, bool starts)
    {
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (acr is not null)
        {
            _test.Idp.Claims["acr"] = acr;
        }

        var (user, session) = await SignedInAsync(p => p.TwoFactorAcr = "https://id.example.test/mfa", amr.Split(' '));

        // For signing in each of them is a second step, as before.
        Assert.Equal(OidcAssurance.ByProvider, await _test.WithDbAsync(db => db.Sessions.Select(s => s.SecondFactor).SingleAsync(Ct)));
        Assert.Equal(starts, await CountsAsync(user));

        using (var back = await CallbackAsync(_client!, await StartConfirmAsync(_client!)))
        {
            Assert.Equal("/admin/plans/pl_1" + (starts ? string.Empty : "?confirm=unclear"), back.Headers.Location!.OriginalString);
        }

        Assert.Equal(starts, await CountsAsync(user));
        if (starts)
        {
            return;
        }

        // The box says why and what does work; with a HomePort code they give that.
        using (var tab = await CallbackAsync(_client!, await StartConfirmAsync(_client!, OidcConfirm.DonePath)))
        {
            Assert.Contains("say clearly", WebUtility.HtmlDecode(await _client!.GetStringAsync(tab.Headers.Location, Ct)), StringComparison.Ordinal);
        }

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, "synthetic"), Ct));
            var offer = await SignInProof.OfferForPageAsync(scope.ServiceProvider, Caller(user, session), ConfirmNeed.Any, Ct);
            Assert.NotNull(offer!.Unclear);
            Assert.True(offer.Password);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp32, Ct);
            Assert.True((await SignInProof.OfferForPageAsync(scope.ServiceProvider, Caller(user, session), ConfirmNeed.SecondStep, Ct))!.Code);
        }

        // For their own account page it does, as before, so they can set a code up there.
        using var start = await _client!.GetAsync(new Uri("/oidc/keycloak/confirm?signins=1&rd=%2Faccount%2Fsecurity", UriKind.Relative), Ct);
        using var own = await CallbackAsync(_client!, start.Headers.Location!);
        Assert.DoesNotContain("confirm=unclear", own.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.False(await CountsAsync(user));
    }

    [Fact]
    public async Task Auth_time_is_asked_for_but_not_required()
    {
        await SignedInAsync("pwd", "mfa");
        Assert.False(QueryHelpers.ParseQuery((await StartConfirmAsync(_client!)).Query).ContainsKey("claims"));

        await using var scope = _test.App.Services.CreateAsyncScope();
        _test.Idp.Discovery["claims_parameter_supported"] = true;
        await scope.ServiceProvider.GetRequiredService<OidcHttp>().GetDiscoveryAsync(FakeIdp.DiscoveryUrl, fresh: true, Ct);
        var authorize = await StartConfirmAsync(_client!);
        Assert.Equal("""{"id_token":{"auth_time":null}}""", QueryHelpers.ParseQuery(authorize.Query)["claims"]);

        _test.Idp.Claims.Remove("auth_time");
        using var back = await CallbackAsync(_client!, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.NotNull((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt);
        Assert.Contains("didn't say when", await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == OidcConfirm.AuditAction).Select(a => a.Detail).SingleAsync(Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_providers_page_says_when_a_confirmation_had_no_sign_in_time_until_one_has_it()
    {
        // An ordinary sign-in isn't asked for the time, so one without it says nothing about confirming.
        _test.Idp.Claims.Remove("auth_time");
        await SignedInAsync("pwd", "mfa");
        Assert.False(await SaysSoAsync());

        using (await CallbackAsync(_client!, await StartConfirmAsync(_client!)))
        {
        }

        Assert.True(await SaysSoAsync());

        // Set up for another client, what the old one left out doesn't count.
        await ReconfigureAsync(p => p.ClientId = "another");
        Assert.False(await SaysSoAsync());

        // Switched off, nobody can make it go away.
        await ReconfigureAsync(p => p.Enabled = false);
        Assert.False(await SaysSoAsync());
        await ReconfigureAsync();
        Assert.True(await SaysSoAsync());

        // Neither does an ordinary sign-in without it take the note away, but one that has it does.
        using var again = _test.Client();
        using (await _test.SignInAsync(again))
        {
        }

        Assert.True(await SaysSoAsync());
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using (await _test.SignInAsync(again))
        {
        }

        Assert.False(await SaysSoAsync());

        async Task<bool> SaysSoAsync() => await TimeNoteAsync() is not null;
    }

    private async Task<string?> TimeNoteAsync(string provider = "keycloak")
    {
        var page = System.Net.WebUtility.HtmlDecode(await _client!.GetStringAsync(new Uri("/admin/oidc/" + provider, UriKind.Relative), Ct));
        var at = page.IndexOf("hp-provider-no-time", StringComparison.Ordinal);
        return at < 0 ? null : page[at..page.IndexOf("Read more", at, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData("google", "can't get the time people signed in from Google", "auth_time")]
    [InlineData("entra", "and choose Add.", "If it can")]
    [InlineData("keycloak", "If it can, have it put", "Entra")]
    public async Task The_note_about_the_sign_in_time_only_gives_steps_that_work_there(string provider, string says, string not)
    {
        await SignedInAsync("pwd", "mfa");
        await _test.ConfigureAsync(provider);
        var preset = OidcPresets.Find(provider)!;
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var settings = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(provider), Ct);
            await scope.ServiceProvider.GetRequiredService<OidcSignInTimes>().NoteAsync(
                preset, settings, OidcTimeFault.Missing, OidcAnswer.Confirmed, Ct);
        }

        var note = await TimeNoteAsync(provider);

        Assert.Contains(says, note, StringComparison.Ordinal);
        Assert.DoesNotContain(not, note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_time_in_the_future_counts_as_none()
    {
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        _test.Idp.Claims["auth_time"] = future;
        await SignedInAsync("pwd", "mfa");
        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).AuthTime);

        using var back = await CallbackAsync(_client!, await StartConfirmAsync(_client!));

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        var confirmed = (await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt;
        Assert.InRange(confirmed!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddSeconds(5));
        Assert.Contains(OidcSignInTimes.AuditNote(OidcTimeFault.ClockAhead)!, await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == OidcConfirm.AuditAction).Select(a => a.Detail).SingleAsync(Ct)), StringComparison.Ordinal);

        var note = await TimeNoteAsync();
        Assert.Contains("ahead of HomePort's clock", note, StringComparison.Ordinal);
        Assert.DoesNotContain("doesn't say when", note, StringComparison.Ordinal);

        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var right = await CallbackAsync(_client!, await StartConfirmAsync(_client!));
        Assert.Null(await TimeNoteAsync());
    }

    [Fact]
    public async Task A_confirmation_that_took_too_long_goes_back_to_the_page_and_changes_nothing()
    {
        await SignedInAsync("pwd", "mfa");
        var before = await ConfirmedAtAsync();
        var authorize = await StartConfirmAsync(_client!);
        _test.Time.Offset = TimeSpan.FromMinutes(11);

        using var back = await CallbackAsync(_client!, authorize);

        Assert.Equal("/admin/plans/pl_1?confirm=expired", back.Headers.Location!.OriginalString);
        Assert.Equal(before, await ConfirmedAtAsync());
    }

    [Fact]
    public async Task A_confirmation_in_a_new_tab_ends_on_a_page_that_says_how_it_went()
    {
        await SignedInAsync("pwd", "mfa");

        using var done = await CallbackAsync(_client!, await StartConfirmAsync(_client!, OidcConfirm.DonePath));
        Assert.Equal("/oidc/confirmed?confirm=ok", done.Headers.Location!.OriginalString);
        var page = await _client!.GetStringAsync(done.Headers.Location, Ct);
        Assert.Contains("Close this window and carry on", page, StringComparison.Ordinal);
        Assert.Contains("/js/confirm-done.js\" data-result=\"ok\" data-page=\"\"", page, StringComparison.Ordinal);

        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var refused = await CallbackAsync(_client!, await StartConfirmAsync(_client!, OidcConfirm.DonePath));
        Assert.Equal("/oidc/confirmed?confirm=mfa", refused.Headers.Location!.OriginalString);
        Assert.Contains("confirm a second step", await _client!.GetStringAsync(refused.Headers.Location, Ct), StringComparison.Ordinal);

        // Opened by hand, or with a word it doesn't know, it never says it worked, and shows only its own words.
        foreach (var address in new[] { "/oidc/confirmed", "/oidc/confirmed?confirm=%22%3E%3Cb%3Eno", "/oidc/confirmed?page=%22%3E%3Cb%3Eno&provider=%22%3E%3Cb%3Eno" })
        {
            var other = await _client!.GetStringAsync(new Uri(address, UriKind.Relative), Ct);
            Assert.Contains("work. Try again.", other, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>no", other, StringComparison.Ordinal);
            Assert.DoesNotContain("/confirm?rd", other, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_confirmations_at_once_each_answer_their_own_form(bool firstFirst)
    {
        await SignedInAsync("pwd", "mfa");
        var started = new[]
        {
            (Page: "aa", Url: await StartConfirmAsync(_client!, OidcConfirm.DoneUrl("", "keycloak", "aa"))),
            (Page: "bb", Url: await StartConfirmAsync(_client!, OidcConfirm.DoneUrl("", "keycloak", "bb"))),
        };

        // The second to answer is told no, so both what worked and what didn't reach the right form.
        foreach (var (page, url) in firstFirst ? started : started.Reverse())
        {
            var result = _test.Idp.Claims["amr"] is string[] and ["pwd"] ? "mfa" : OidcConfirm.Done;
            using var back = await CallbackAsync(_client!, url);
            Assert.Equal($"/oidc/confirmed?provider=keycloak&page={page}&confirm={result}", back.Headers.Location!.OriginalString);
            Assert.Contains($"data-result=\"{result}\" data-page=\"{page}\"", await _client!.GetStringAsync(back.Headers.Location, Ct), StringComparison.Ordinal);
            _test.Idp.Claims["amr"] = new[] { "pwd" };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_in_started_next_to_a_confirmation_keeps_out_of_its_way(bool confirmFirst)
    {
        await SignedInAsync("pwd", "mfa");
        var confirm = await StartConfirmAsync(_client!, OidcConfirm.DoneUrl("", "keycloak", "aa"));
        var signIn = await OidcTestApp.StartAsync(_client!);

        if (confirmFirst)
        {
            using var confirmed = await CallbackAsync(_client!, confirm);
            Assert.EndsWith("&confirm=ok", confirmed.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        using var signedIn = await CallbackAsync(_client!, signIn);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.DoesNotContain("confirm", signedIn.Headers.Location!.OriginalString, StringComparison.Ordinal);
        if (!confirmFirst)
        {
            // Signing in made a new session, so the old one's confirmation counts for nothing and says so.
            using var late = await CallbackAsync(_client!, confirm);
            Assert.Equal("/oidc/confirmed?provider=keycloak&page=aa", late.Headers.Location!.OriginalString);
            Assert.DoesNotContain(await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct)), s => s.ConfirmedAt is not null);
        }
    }

    [Fact]
    public async Task Sign_ins_of_other_browsers_leave_your_two_tabs_alone()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        for (var strangers = 0; strangers <= OidcSlots.Count; strangers++)
        {
            var first = await OidcTestApp.StartAsync(client);
            for (var i = 0; i < strangers; i++)
            {
                using var stranger = _test.Client();
                await OidcTestApp.StartAsync(stranger);
            }

            var second = await OidcTestApp.StartAsync(client);
            foreach (var tab in new[] { first, second })
            {
                using var signedIn = await CallbackAsync(client, tab);
                Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            }

            // Signed out again for the next round, with the same cookies.
            await _test.WithDbAsync(db => db.Sessions.ExecuteDeleteAsync(Ct));
        }
    }

    [Fact]
    public async Task Without_a_free_place_the_oldest_goes()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        var started = new List<Uri>();
        for (var i = 0; i < OidcSlots.Count; i++)
        {
            started.Add(await OidcTestApp.StartAsync(client));
            await Task.Delay(5, Ct);
        }

        // One in the middle is done, so the next has a free place, and only the one after that pushes the oldest out.
        using (var done = await CallbackAsync(client, started[1]))
        {
            Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        }

        started.RemoveAt(1);
        started.Add(await OidcTestApp.StartAsync(client));
        started.Add(await OidcTestApp.StartAsync(client));
        using (var gone = await CallbackAsync(client, started[0]))
        {
            Assert.Equal(HttpStatusCode.OK, gone.StatusCode);
        }

        foreach (var tab in started.Skip(1))
        {
            using var signedIn = await CallbackAsync(client, tab);
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        }
    }

    [Fact]
    public async Task Waiting_sign_ins_with_long_addresses_stay_small_and_still_go_back_there()
    {
        await SignedInAsync("pwd", "mfa");
        var jar = new Dictionary<string, string>();
        using var bare = _test.App.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
        using (var signedIn = await bare.GetAsync(new Uri($"/test/signin?user={(await _test.WithDbAsync(db => db.Users.SingleAsync(Ct))).Id}", UriKind.Relative), Ct))
        {
            Keep(signedIn);
        }

        // A dashboard with its filters in the address, in every tab, and then more confirmations.
        var page = "/dashboard?" + string.Join('&', Enumerable.Range(0, 200).Select(i => $"filter{i}=a+b%20c"));
        Uri? last = null;
        for (var i = 0; i < OidcSlots.Count * 3; i++)
        {
            var path = i % 3 == 2 ? "/oidc/keycloak/confirm?rd=" : "/api/v2/oidc/keycloak/authorize?rd=";
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path + Uri.EscapeDataString(page), UriKind.Relative));
            request.Headers.Add("Cookie", Header());
            using var start = await bare.SendAsync(request, Ct);
            Assert.StartsWith(FakeIdp.Issuer, start.Headers.Location!.AbsoluteUri, StringComparison.Ordinal);
            Keep(start);
            last = i % 3 == 2 ? last : start.Headers.Location;
        }

        // Everything the callback gets: the waiting ones and the session. nginx takes 8 KB for all cookies together.
        Assert.Equal(OidcSlots.Count, jar.Keys.Count(name => name.StartsWith(OidcPending.CookiePrefix, StringComparison.Ordinal)));
        Assert.InRange(Header().Length, 1000, 3500);

        using var callback = new HttpRequestMessage(HttpMethod.Get, new Uri(
            $"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(last!)}&state={QueryHelpers.ParseQuery(last!.Query)["state"]}", UriKind.Relative));
        callback.Headers.Add("Cookie", Header());
        using var back = await bare.SendAsync(callback, Ct);
        Assert.Equal(page, back.Headers.Location!.OriginalString);

        string Header() => string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}"));

        void Keep(HttpResponseMessage response)
        {
            foreach (var cookie in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
            {
                var pair = cookie.Split(';')[0].Split('=', 2);
                jar[pair[0]] = pair[1];
            }
        }
    }

    [Fact]
    public void Long_return_addresses_are_kept_for_the_newest_sign_ins_only()
    {
        var urls = new OidcReturnUrls(capacity: 2);
        urls.Keep("one", "/1");
        urls.Keep("two", "/2");
        urls.Keep("three", "/3");
        urls.Keep("huge", "/" + new string('x', OidcReturnUrls.Longest));

        Assert.Null(urls.Find("one"));
        Assert.Equal("/2", urls.Find("two"));
        Assert.Equal("/3", urls.Find("three"));
        Assert.Null(urls.Find("huge"));
    }

    [Fact]
    public async Task Only_the_newest_few_wait_and_an_answer_that_is_gone_offers_to_try_again()
    {
        await SignedInAsync("pwd", "mfa");
        var cookies = new HashSet<string>();
        var started = new List<Uri>();
        for (var i = 0; i < OidcSlots.Count + 2; i++)
        {
            using var start = await _client!.GetAsync(new Uri("/oidc/keycloak/confirm?rd=" + Uri.EscapeDataString(OidcConfirm.DoneUrl("", "keycloak", "aa")), UriKind.Relative), Ct);
            started.Add(start.Headers.Location!);
            cookies.UnionWith(start.Headers.GetValues("Set-Cookie").Select(c => c.Split('=')[0]).Where(c => c.StartsWith(OidcPending.CookiePrefix, StringComparison.Ordinal)));
        }

        Assert.Equal(OidcSlots.Count, cookies.Count);
        using (var gone = await CallbackAsync(_client!, started[1]))
        {
            Assert.Equal("/oidc/confirmed?provider=keycloak&confirm=failed", gone.Headers.Location!.OriginalString);
            var page = WebUtility.HtmlDecode(await _client!.GetStringAsync(gone.Headers.Location, Ct));
            Assert.Contains("href=\"/oidc/keycloak/confirm?rd=%2Foidc%2Fconfirmed%3Fprovider%3Dkeycloak\">Try again", page, StringComparison.Ordinal);
        }

        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt);
        foreach (var url in started.Skip(2))
        {
            using var back = await CallbackAsync(_client!, url);
            Assert.EndsWith("&confirm=ok", back.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        // Answered twice: also back to where confirming ends.
        using var twice = await CallbackAsync(_client!, started[^1]);
        Assert.Equal("/oidc/confirmed?provider=keycloak&confirm=failed", twice.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_confirmation_started_by_another_session_is_ignored()
    {
        await SignedInAsync("pwd", "mfa");
        var authorize = await StartConfirmAsync(_client!);
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        using (var switched = await _client!.GetAsync(new Uri($"/test/signin?user={other.Id}", UriKind.Relative), Ct))
        {
            switched.EnsureSuccessStatusCode();
        }

        using var back = await CallbackAsync(_client, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.DoesNotContain(await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct)), s => s.ConfirmedAt is not null);
    }

    [Fact]
    public async Task A_link_to_the_address_a_provider_had_before_is_no_second_step()
    {
        var (user, session) = await SignedInAsync("pwd", "mfa");
        Assert.True(await HasSecondStepAsync(user));
        Assert.Equal(["keycloak"], await CanConfirmAsync(user, session));

        // The provider moved, and trusting its second step was switched on again there.
        await LinkedAtAsync("https://old.example.com");

        Assert.False(await HasSecondStepAsync(user));
        Assert.Empty(await CanConfirmAsync(user, session));
        Assert.False(await CountsAsync(user));

        // They go on like somebody who never had one, and aren't sent to a provider that can't confirm it.
        foreach (var need in Enum.GetValues<ConfirmNeed>())
        {
            var (page, own) = await OffersAsync(need);
            Assert.Empty(page.Providers);
            Assert.Empty(own.Providers);
            await UpdateAsync(db => db.ExternalLogins.ExecuteDeleteAsync(Ct));
            Assert.Equal((page.Missing, page.Password, page.Confirmed, own.Missing, own.Password, own.Confirmed), await OffersAsync(need) is var (bare, bareOwn)
                ? (bare.Missing, bare.Password, bare.Confirmed, bareOwn.Missing, bareOwn.Password, bareOwn.Confirmed) : default);
            await UpdateAsync(async db =>
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = "https://old.example.com", Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
                return await db.SaveChangesAsync(Ct);
            });
        }

        async Task<(SignInProofOffer Page, SignInProofOffer Own)> OffersAsync(ConfirmNeed need)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            return ((await SignInProof.OfferForPageAsync(scope.ServiceProvider, Caller(user, session), need, Ct))!, await SignInProof.OfferAsync(scope.ServiceProvider, Caller(user, session), Ct));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_the_provider_doesnt_answer_its_own_link_still_counts_and_an_old_one_doesnt(bool inTransaction)
    {
        var (user, _) = await SignedInAsync("pwd", "mfa");
        // Saved after the link was made, so that doesn't tell either.
        await UpdateAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddHours(-1)), Ct));
        // Nobody waits for it inside a transaction, not even for one that never answers.
        (_test.Idp.DiscoveryDown, _test.Idp.DiscoveryHangs) = (!inTransaction, inTransaction);

        Assert.True(await AfterRestartAsync());
        await LinkedAtAsync("https://old.example.com");
        Assert.False(await AfterRestartAsync());
        // Made with the settings as they are now: that only tells while nobody knows who the provider last said it is.
        await UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow), Ct));
        Assert.False(await AfterRestartAsync());
        await UpdateAsync(db => db.Settings.Where(s => s.Name.StartsWith("known-issuer.")).ExecuteDeleteAsync(Ct));
        Assert.True(await AfterRestartAsync());

        async Task<bool> AfterRestartAsync()
        {
            ((MemoryCache)_test.App.Services.GetRequiredService<IMemoryCache>()).Clear();
            await using var scope = _test.App.Services.CreateAsyncScope();
            await using var transaction = inTransaction ? await scope.ServiceProvider.GetRequiredService<HomePortDb>().Database.BeginTransactionAsync(Ct) : null;
            return await StepUp.SecondStepAsync(scope.ServiceProvider, user.Id, Ct).WaitAsync(TimeSpan.FromSeconds(4), Ct) == SecondStep.Has;
        }
    }

    private Task<int> LinkedAtAsync(string issuer) => UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Issuer, issuer), Ct));

    private async Task<bool> HasSecondStepAsync(User user)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await StepUp.SecondStepAsync(scope.ServiceProvider, user.Id, Ct) == SecondStep.Has;
    }

    private async Task<string[]> CanConfirmAsync(User user, string session)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return [.. (await StepUp.StatusAsync(scope.ServiceProvider, Caller(user, session), Ct)).CanConfirm.Select(p => p.Id)];
    }

    private HttpClient? _client;

    // An Admin with the identity linked a day ago, signed in through the provider with these amr values.
    private async Task<(User User, string Session)> SignedInAsync(params string[] amr) => await SignedInAsync(null, amr);

    private async Task<(User User, string Session)> SignedInAsync(Action<OidcProviderSettings>? provider, string[] amr)
    {
        await _test.ConfigureAsync(provider: provider);
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims["amr"] = amr;
        _client = _test.Client();
        using var signedIn = await _test.SignInAsync(_client);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        return (user, await SessionAsync());
    }

    private Task<string> SessionAsync() => _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));

    private static CurrentUser Caller(User user, string? session) => new(user.Id, user.Username, user.GroupId, session);

    private Task<DateTime?> ConfirmedAtAsync() => _test.WithDbAsync(db => db.Sessions.Select(s => s.ConfirmedAt).SingleAsync(Ct));

    // Whether a change that follows the setting and needs a second step goes on without asking.
    private async Task<bool> CountsAsync(User user, string? sessionId = null, AdminVia? via = null)
    {
        var session = sessionId ?? await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Ct));
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = new AdminCall(scope.ServiceProvider, Caller(user, session), via ?? AdminVia.Page);
        return await SignInProof.RequireAsync(call, ConfirmGroup.SignIn, null, "test-code", Ct, ConfirmNeed.SecondStep) is null;
    }

    // Saved as if before the session began, so only what the settings say is tested.
    private async Task ReconfigureAsync(Action<OidcProviderSettings>? provider = null)
    {
        await _test.ConfigureAsync(provider: provider);
        await AgeSettingsAsync();
    }

    private Task<int> AgeSettingsAsync() =>
        UpdateAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));

    private async Task SaveSettingsAsync(StepUpSettings settings)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, settings, Ct);
    }

    private async Task<AdminError?> SaveAsync(User admin, string session, StepUpSettings next, string? code)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, Caller(admin, session)), next, code, Ct);
    }

    private static string Code() => Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow));

    private Task<T> UpdateAsync<T>(Func<HomePortDb, Task<T>> change) => _test.WithDbAsync(change);

    private static async Task<Uri> StartConfirmAsync(HttpClient client, string returnTo = "/admin/plans/pl_1")
    {
        using var start = await client.GetAsync(new Uri("/oidc/keycloak/confirm?rd=" + Uri.EscapeDataString(returnTo), UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        return start.Headers.Location!;
    }

    private async Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri authorize)
    {
        var code = _test.Idp.Approve(authorize);
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative), Ct);
    }
}
