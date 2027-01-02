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

    private readonly TempDirectory _data = new();
    private readonly HomePortFactory _factory;

    public AddressApiTests() => _factory = new HomePortFactory
    {
        DataFolder = _data.Path,
        Settings = [("HomePort:PublicUrl", "https://portal.example.com"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"), ("HomePort:CookieDomain", ".example.com")],
        TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }),
    };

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
    public async Task A_token_waits_ten_minutes_after_a_change_nobody_kept()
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

        // An Admin's undo counts as not kept, for this token only.
        Assert.Null(await ChangeAsync((_, call, pending) => AddressChanges.UndoAsync(call, pending, Ct), admin));
        using var undone = await PatchAsync(token, Frames);
        Assert.Equal(HttpStatusCode.TooManyRequests, undone.StatusCode);
        using var byOther = await PatchAsync(other, """{"frameAncestors":["https://c.example.com"]}""");
        Assert.Equal(HttpStatusCode.OK, byOther.StatusCode);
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
        Assert.Empty((await RowAsync()).TokenTrials);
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

    private async Task<PlansAdmin.Outcome> ApproveAsync(CurrentUser approver, string id, string? code, Func<IServiceProvider, AdminCall>? by = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var hash = await _factory.QueryAsync(db => db.AgentPlans.Where(p => p.Id == id).Select(p => p.Hash).SingleAsync(Ct));
        return await PlansAdmin.ApproveAsync(by?.Invoke(scope.ServiceProvider) ?? AdminCall.ForPage(scope.ServiceProvider, approver), id, hash, code, Ct);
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
