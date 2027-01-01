using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>"Confirm it's you before sensitive changes": the switch, its hours, each group's choice, and what ends or never starts them.</summary>
public sealed partial class ConfirmSettingTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string Totp32 = "JBSWY3DPEHPK3PXP";
    private static readonly Uri AnswerUrl = new(ConfirmEndpoints.AnswerPath, UriKind.Relative);

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Every_group_is_checked_somewhere_and_on_the_settings_page()
    {
        var groups = Enum.GetValues<ConfirmGroup>();
        Assert.Equal(groups, ConfirmedChanges.Groups.Select(g => g.Group).Order());
        Assert.All(ConfirmedChanges.Groups, g => Assert.NotEmpty(g.Changes));

        // A check that names no group doesn't compile, so nothing asks outside the setting. None is left out of it by default either.
        foreach (var method in new[] { typeof(AdminCall).GetMethod(nameof(AdminCall.ConfirmAsync))!, typeof(Confirmation).GetMethod(nameof(Confirmation.RequireAsync))! })
        {
            Assert.False(method.GetParameters().Single(p => p.ParameterType == typeof(ConfirmGroup)).HasDefaultValue);
        }

        var web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web");
        var used = Directory.EnumerateFiles(web, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && Path.GetFileName(f) != "ConfirmedChanges.cs")
            .SelectMany(f => GroupName().Matches(File.ReadAllText(f))).Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Empty(groups.Select(g => g.ToString()).Except(used));

        var (_, _, client) = await SignedInAsync();
        using var _1 = client;
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/admin/signin", UriKind.Relative), Ct));
        Assert.All(ConfirmedChanges.Groups, g =>
        {
            Assert.Contains($"<summary>{g.Title}</summary>", page, StringComparison.Ordinal);
            Assert.Contains($"When to ask for: {g.Title}", page, StringComparison.Ordinal);
            Assert.All(g.Changes, change => Assert.Contains(change.What, page, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void An_install_from_before_the_setting_asks_every_eight_hours_with_the_defaults()
    {
        var old = JsonSerializer.Deserialize<StepUpSettings>("""{"Required":false,"SsoMinutes":60,"AcceptSso":true}""")!;

        Assert.True(old.Ask);
        Assert.Equal(TimeSpan.FromHours(8), old.Window());
        Assert.Equal([ConfirmGroup.StrongTokens, ConfirmGroup.Plans], Enum.GetValues<ConfirmGroup>().Where(g => old.ChoiceFor(g) == ConfirmChoice.EveryTime));
        Assert.DoesNotContain(Enum.GetValues<ConfirmGroup>(), g => old.ChoiceFor(g) == ConfirmChoice.Never);
        Assert.False(old.Required);
    }

    [Fact]
    public async Task Each_group_follows_the_setting_or_asks_every_time_or_never()
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        var settings = new StepUpSettings { Required = false };
        settings.Choose(ConfirmGroup.Mail, ConfirmChoice.Never);
        settings.Choose(ConfirmGroup.People, ConfirmChoice.EveryTime);
        await StoreAsync(settings);

        Assert.True(await PassesAsync(caller, ConfirmGroup.Mail));
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.False(await PassesAsync(caller, ConfirmGroup.People));

        await AnswerAsync(client, new { password = Password });
        // The first use of it can be one that asks every time; after that only the others go on.
        Assert.True(await PassesAsync(caller, ConfirmGroup.People));
        Assert.False(await PassesAsync(caller, ConfirmGroup.People));
        Assert.False(await PassesAsync(caller, ConfirmGroup.StrongTokens));
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));

        // The hours count from then, whatever is done meanwhile.
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, DateTime.UtcNow.AddDays(1)), Ct));
        _test.Time.Offset = new TimeSpan(7, 59, 0);
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        _test.Time.Offset = new TimeSpan(8, 1, 0);
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));

        await StoreAsync(new StepUpSettings { Ask = false });
        Assert.All(Enum.GetValues<ConfirmGroup>(), g => Assert.True(PassesAsync(caller, g).GetAwaiter().GetResult()));
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("two-factor", true)]
    [InlineData("level", true)]
    [InlineData("sessions", true)]
    [InlineData("cli", true)]
    [InlineData("name", false)]
    public async Task Whatever_changes_the_account_ends_the_hours(string what, bool ends)
    {
        var (admin, caller, client) = await SignedInAsync();
        using var _1 = client;
        await AnswerAsync(client, new { password = Password });
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var second = await _test.AddUserAsync("carol", GroupLevels.Admin);
            var other = new CurrentUser(second.Id, second.Username, GroupLevels.Admin, "carols-session");
            switch (what)
            {
                case "password":
                    Assert.Null(await UserFormSave.SetPasswordAsync(db, other, admin.Id, "Another-horse-2", TimeProvider.System, Ct));
                    break;
                case "two-factor":
                    Assert.Null(await UserSignIns.ResetTwoFactorAsync(scope.ServiceProvider, other, admin.Id, Ct));
                    break;
                case "cli":
                    Assert.Null(await UserSignIns.ResetTwoFactorAsync(scope.ServiceProvider, AdminCommands.Caller, admin.Id, Ct));
                    break;
                case "sessions":
                    await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, User.NewSecurityStamp()), Ct);
                    break;
                case "level":
                    await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, GroupLevels.CoAdmin), Ct);
                    break;
                default:
                    await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "Alice"), Ct);
                    break;
            }
        }

        // Also where the session itself was kept.
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Ct));
        Assert.Equal(!ends, await PassesAsync(caller, ConfirmGroup.Apps));
    }

    public static TheoryData<string, int> WaysToBlock()
    {
        var data = new TheoryData<string, int>();
        foreach (var way in new[] { "page locked", "page disabled", "api locked", "api disabled", "organizr locked" })
        {
            data.Add(way, GroupLevels.Admin);
            data.Add(way, GroupLevels.CoAdmin);
        }

        return data;
    }

    // SHIP's ways are in ShipFollowerTests.
    [Theory]
    [MemberData(nameof(WaysToBlock))]
    public async Task Somebody_locked_or_disabled_confirms_again_once_they_are_let_back_in(string way, int level)
    {
        var target = await _test.AddUserAsync("dave", level, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        using var client = await _test.SignedInClientAsync(target);
        var caller = await CallerAsync(target);
        var (_, boss, bossClient) = await SignedInAsync();
        using var _1 = bossClient;
        var settings = new StepUpSettings { Required = false };
        settings.Choose(ConfirmGroup.People, ConfirmChoice.Never);
        await StoreAsync(settings);

        // The hours run, and one more was given for the next change.
        Assert.True((await AnswerAsync(client, new { password = Password })).Ok);
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.True((await AnswerAsync(client, new { password = Password })).Ok);

        await BlockAsync(true);
        Assert.True(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == target.Id && (u.Locked || u.Disabled), Ct)));
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));
        await BlockAsync(false);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == target.Id && (u.Locked || u.Disabled), Ct)));

        // Also where the session was kept.
        await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == target.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Ct));
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.False(await PassesAsync(caller, ConfirmGroup.StrongTokens));
        Assert.True((await AnswerAsync(client, new { password = Password })).Ok);
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));

        async Task BlockAsync(bool block)
        {
            var (door, what) = (way.Split(' ')[0], way.Split(' ')[1]);
            if (door == "page")
            {
                Assert.Null(await HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(_test.Scopes, boss, TimeProvider.System, async (services, current) =>
                {
                    var db = services.GetRequiredService<HomePortDb>();
                    var form = UserForm.From(await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id, Ct));
                    (form.Locked, form.Disabled) = (block && what == "locked", block && what == "disabled");
                    return await UserFormSave.GuardAsync(services, current, target.Id, form, () => UserFormSave.UpdateAsync(
                        db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), current, target.Id, form, TimeProvider.System, Ct), Ct);
                }));
                return;
            }

            using var request = door == "api"
                ? new HttpRequestMessage(HttpMethod.Patch, new Uri($"/api/admin/v1/users/{target.Id}", UriKind.Relative)) { Content = JsonContent.Create(new Dictionary<string, bool> { [what] = block }) }
                : new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v2/users/{target.Id}", UriKind.Relative)) { Content = JsonContent.Create(new { locked = block ? "1" : "0" }) };
            request.Headers.Add("RequestVerificationToken", FormKey().Match(await bossClient.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct)).Groups[1].Value);
            using var response = await bossClient.SendAsync(request, Ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_in_just_now_only_does_for_the_settings_while_a_password_is_enough(bool required)
    {
        await StoreAsync(new StepUpSettings { Required = required });
        // Nothing to confirm with: no password, no code, no provider.
        var dana = await _test.AddUserAsync("dana", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(dana);
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == dana.Id).Select(s => s.Id).SingleAsync(Ct));
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(dana.Id, dana.Username, GroupLevels.Admin, session));

        Assert.Equal(required ? "stepup.needs-2fa" : null, (await call.ConfirmAsync(ConfirmGroup.SignIn, Ct))?.Code);
        Assert.Equal("stepup.needs-2fa", (await SignInProof.RequireAsync(call, ConfirmGroup.Backups, null, "test-code", Ct))?.Code);
        Assert.Equal("stepup.needs-2fa", (await StepUpAdmin.SaveAsync(call, new StepUpSettings { Required = required, Ask = false }, null, Ct))?.Code);
        _test.Time.Offset = TimeSpan.FromMinutes(11);
        Assert.Equal("stepup.needs-2fa", (await call.ConfirmAsync(ConfirmGroup.SignIn, Ct))?.Code);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(60, false)]
    public async Task A_confirmation_noted_ahead_does_not_count(int minutesAhead, bool counts)
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        await _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, DateTime.UtcNow.AddDays(9)), Ct));
        var settings = new StepUpSettings { Required = false };
        settings.Choose(ConfirmGroup.People, ConfirmChoice.EveryTime);
        await StoreAsync(settings);
        _test.Time.Offset = TimeSpan.FromMinutes(minutesAhead);
        await AnswerAsync(client, new { password = Password });
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        await AnswerAsync(client, new { password = Password });

        // The clock is put right. For the next change first, then the hours.
        _test.Time.Offset = TimeSpan.Zero;
        Assert.Equal(counts, await PassesAsync(caller, ConfirmGroup.People));
        Assert.Equal(counts, await PassesAsync(caller, ConfirmGroup.Apps));

        await AnswerAsync(client, new { password = Password });
        Assert.True(await PassesAsync(caller, ConfirmGroup.People));
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
    }

    [Fact]
    public async Task A_sign_in_noted_ahead_is_not_one_just_now()
    {
        await StoreAsync(new StepUpSettings { Required = false });
        var dana = await _test.AddUserAsync("dana", GroupLevels.Admin);
        _test.Time.Offset = TimeSpan.FromHours(1);
        using var client = await _test.SignedInClientAsync(dana);
        var session = await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == dana.Id).Select(s => s.Id).SingleAsync(Ct));
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(dana.Id, dana.Username, GroupLevels.Admin, session));
        Assert.Null(await call.ConfirmAsync(ConfirmGroup.SignIn, Ct));

        _test.Time.Offset = TimeSpan.Zero;
        Assert.Equal("stepup.needs-2fa", (await call.ConfirmAsync(ConfirmGroup.SignIn, Ct))?.Code);
    }

    [Fact]
    public async Task Another_session_and_an_api_token_never_get_the_hours()
    {
        var (admin, caller, client) = await SignedInAsync();
        using var _1 = client;
        using var elsewhere = await _test.SignedInClientAsync(admin);
        var other = await _test.WithDbAsync(db => db.Sessions.Where(s => s.Id != caller.SessionId).Select(s => s.Id).SingleAsync(Ct));
        await AnswerAsync(client, new { password = Password });

        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.False(await PassesAsync(caller with { SessionId = other }, ConfirmGroup.Apps));
        await using var scope = _test.App.Services.CreateAsyncScope();
        var token = new AdminCall(scope.ServiceProvider, caller with { IsScopedToken = true }, AdminVia.Token(1, "agent"), new HashSet<string>());
        Assert.NotNull(await SignInProof.RequireAsync(token, ConfirmGroup.Apps, null, "test-code", Ct));
        Assert.NotNull(await StepUpAdmin.SaveAsync(token, new StepUpSettings { Ask = false }, null, Ct));
        Assert.NotNull(await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, CurrentUser.Guest), new StepUpSettings { Ask = false }, null, Ct));
        Assert.True((await StepUp.SettingsAsync(scope.ServiceProvider, Ct)).Ask);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("app", true)]
    [InlineData("recovery", true)]
    public async Task Only_a_sign_in_with_the_second_step_entered_starts_the_hours(string? code, bool starts)
    {
        var admin = await PersonAsync();
        using var client = _test.Client();
        var fields = new List<(string, string)> { ("username", admin.Username), ("password", Password) };
        if (code is not null)
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Totp32, Ct);
            fields.Add(("tfaCode", code == "app" ? Code() : await RecoveryCodeAsync(admin)));
        }

        using var signedIn = await SigninFixture.CompatLoginAsync(client, "203.0.113.9", [.. fields]);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var caller = await CallerAsync(admin);

        Assert.Equal(starts, await PassesAsync(caller, ConfirmGroup.Apps, ConfirmNeed.SecondStep));
        // What asks every time still does, right after it.
        Assert.False(await PassesAsync(caller, ConfirmGroup.StrongTokens));
        Assert.Equal(starts && code != "recovery", await PassesAsync(caller, ConfirmGroup.People, ConfirmNeed.NoRecoveryCode));
    }

    [Fact]
    public async Task Loosening_asks_once_also_with_the_hours_running_or_the_setting_off_and_is_recorded()
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        await AnswerAsync(client, new { password = Password });
        Assert.True(await PassesAsync(caller, ConfirmGroup.SignIn));
        await PassesAsync(caller, ConfirmGroup.StrongTokens);

        var dontAsk = new StepUpSettings();
        dontAsk.Choose(ConfirmGroup.Plans, ConfirmChoice.Never);
        foreach (var weaker in new[] { new StepUpSettings { Ask = false }, new StepUpSettings { Hours = 9 }, dontAsk })
        {
            Assert.Equal("stepup.needs-2fa", (await SaveAsync(caller, weaker))?.Code);
        }

        Assert.Equal("validation", (await SaveAsync(caller, new StepUpSettings { Hours = 25 }))?.Code);
        Assert.Null(await SaveAsync(caller, new StepUpSettings { Hours = 2 }));

        await AnswerAsync(client, new { password = Password });
        Assert.Null(await SaveAsync(caller, new StepUpSettings { Ask = false }));
        Assert.True(await PassesAsync(caller, ConfirmGroup.StrongTokens));
        // Off, nothing asks but loosening it further.
        Assert.NotNull(await SaveAsync(caller, new StepUpSettings { Ask = false, Required = false }));

        var audit = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action.StartsWith("stepup.")).OrderBy(a => a.Id).Select(a => new { a.Action, a.Detail }).ToListAsync(Ct));
        Assert.Equal([StepUpAdmin.UpdateAction, StepUpAdmin.WeakenAction], audit.Select(a => a.Action));
        Assert.Contains("Confirm it's you: every 2 hours", audit[0].Detail, StringComparison.Ordinal);
        Assert.Contains("Confirm it's you: off", audit[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_box_takes_what_is_right_from_homeports_own_pages_only()
    {
        var (admin, caller, client) = await SignedInAsync();
        using var _1 = client;

        Assert.False((await AnswerAsync(client, new { password = "wrong-password" })).Ok);
        Assert.False((await AnswerAsync(client, new { code = "123456" })).Ok);
        using (var request = new HttpRequestMessage(HttpMethod.Post, AnswerUrl) { Content = JsonContent.Create(new { password = Password }) })
        {
            request.Headers.Add("Origin", "https://evil.example.net");
            using var refused = await client.SendAsync(request, Ct);
            Assert.False(refused.IsSuccessStatusCode);
        }

        using var stranger = _test.Client();
        using var anonymous = await stranger.PostAsJsonAsync(AnswerUrl, new { password = Password }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));

        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Totp32, Ct);
        }

        // With a code the password doesn't do, and a recovery code that can't count isn't used up.
        Assert.False((await AnswerAsync(client, new { password = Password })).Ok);
        var recovery = await RecoveryCodeAsync(admin);
        Assert.False((await AnswerAsync(client, new { code = recovery, noRecoveryCode = true })).Ok);
        Assert.True((await AnswerAsync(client, new { code = recovery })).Ok);
        Assert.False(await PassesAsync(caller, ConfirmGroup.People, ConfirmNeed.NoRecoveryCode));
        Assert.False((await AnswerAsync(client, new { code = recovery })).Ok);
        Assert.True((await AnswerAsync(client, new { code = Code() })).Ok);
        Assert.True(await PassesAsync(caller, ConfirmGroup.People, ConfirmNeed.NoRecoveryCode));
    }

    [Fact]
    public async Task A_password_doesnt_open_what_needs_a_second_step()
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        await AnswerAsync(client, new { password = Password });

        Assert.False(await PassesAsync(caller, ConfirmGroup.Addresses, ConfirmNeed.SecondStep));
        Assert.True(await PassesAsync(caller, ConfirmGroup.Addresses));
        await StoreAsync(new StepUpSettings { Required = false });
        Assert.True(await PassesAsync(caller, ConfirmGroup.Addresses, ConfirmNeed.SecondStep));
    }

    [Fact]
    public async Task One_confirmation_covers_a_change_of_several_steps_but_a_weaker_pass_not_a_stricter_step()
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        await AnswerAsync(client, new { password = Password });
        await StoreAsync(new StepUpSettings { Required = false });
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, caller);

        var fresh = new Confirmation(null);
        foreach (var group in new[] { ConfirmGroup.Apps, ConfirmGroup.StrongTokens, ConfirmGroup.Addresses })
        {
            Assert.Null(await fresh.RequireAsync(call, group, "test-code", Ct));
        }

        // Passed by the hours alone, the step that asks every time still asks.
        var standing = new Confirmation(null);
        Assert.Null(await standing.RequireAsync(call, ConfirmGroup.Apps, "test-code", Ct));
        Assert.NotNull(await standing.RequireAsync(call, ConfirmGroup.StrongTokens, "test-code", Ct));
        Assert.Equal(ConfirmGroup.StrongTokens, standing.Asked?.Group);
    }

    public static TheoryData<string, string, bool> Pairs()
    {
        var pairs = new TheoryData<string, string, bool>();
        foreach (var first in Enum.GetNames<ConfirmChoice>())
        {
            foreach (var second in Enum.GetNames<ConfirmChoice>())
            {
                pairs.Add(first, second, false);
                pairs.Add(first, second, true);
            }
        }

        return pairs;
    }

    // As a page saves: refused, confirmed in the box, and run again from the start.
    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task A_change_of_two_groups_asks_once_at_most(string first, string second, bool inHours)
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;
        var settings = new StepUpSettings { Required = false };
        settings.Choose(ConfirmGroup.Apps, Enum.Parse<ConfirmChoice>(first));
        settings.Choose(ConfirmGroup.Addresses, Enum.Parse<ConfirmChoice>(second));
        await StoreAsync(settings);
        if (inHours)
        {
            await Confirmed.ForHoursAsync(_test.App.Services, caller, Ct);
        }

        async Task<AdminError?> SaveBothAsync()
        {
            await using var scope = _test.App.Services.CreateAsyncScope();
            var call = AdminCall.ForPage(scope.ServiceProvider, caller) with { Confirmation = new Confirmation(null) };
            return await call.ConfirmAsync(ConfirmGroup.Apps, Ct) ?? await call.ConfirmAsync(ConfirmGroup.Addresses, Ct);
        }

        var asks = new[] { first, second }.Any(c => c == nameof(ConfirmChoice.EveryTime) || (c == nameof(ConfirmChoice.Follow) && !inHours));
        Assert.Equal(asks, (await SaveBothAsync())?.Ask is not null);
        if (asks)
        {
            Assert.True((await AnswerAsync(client, new { password = Password })).Ok);
            Assert.Null(await SaveBothAsync());
        }

        // One answer was for one save.
        Assert.Equal(first == nameof(ConfirmChoice.EveryTime) || second == nameof(ConfirmChoice.EveryTime), (await SaveBothAsync())?.Ask is not null);
    }

    [Theory]
    [InlineData(nameof(ConfirmGroup.Apps), false)]
    [InlineData(nameof(ConfirmGroup.Mail), true)]
    public async Task An_api_call_uses_up_what_was_just_confirmed_unless_its_group_never_asks(string group, bool left)
    {
        var (admin, caller, client) = await SignedInAsync();
        using var _1 = client;
        var settings = new StepUpSettings { Required = false };
        settings.Choose(ConfirmGroup.Mail, ConfirmChoice.Never);
        settings.Choose(ConfirmGroup.People, ConfirmChoice.EveryTime);
        await StoreAsync(settings);
        await Confirmed.ForHoursAsync(_test.App.Services, caller, Ct);
        Confirmed.WithPassword(_test.App.Services, caller.SessionId!, admin.SecurityStamp, forOwn: true);

        await using var scope = _test.App.Services.CreateAsyncScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        Assert.Null((await SignInProof.ForApiAsync(http, caller, Enum.Parse<ConfirmGroup>(group), null, null, "a test")).Error);

        Assert.Equal(left, (await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)).Confirmed);
        Assert.Equal(left, await PassesAsync(caller, ConfirmGroup.People));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Someone_locked_or_disabled_meanwhile_confirms_nothing(bool locked)
    {
        var (admin, caller, client) = await SignedInAsync();
        using var _1 = client;
        await AnswerAsync(client, new { password = Password });
        Assert.True(await PassesAsync(caller, ConfirmGroup.Apps));
        await AnswerAsync(client, new { password = Password });

        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == admin.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Locked, locked).SetProperty(u => u.Disabled, !locked), Ct));

        // Neither the hours nor what was just given.
        Assert.False(await PassesAsync(caller, ConfirmGroup.Apps));
        Assert.False(await PassesAsync(caller, ConfirmGroup.StrongTokens));
        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.False((await SignInProof.OfferAsync(scope.ServiceProvider, caller, Ct)).Confirmed);
    }

    [Fact]
    public async Task Two_admins_at_once_each_confirm_for_themselves()
    {
        var (_, alice, client) = await SignedInAsync();
        using var _1 = client;
        var second = await _test.AddUserAsync("carol", GroupLevels.Admin, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        using var carolsClient = await _test.SignedInClientAsync(second);
        var carol = await CallerAsync(second);
        await StoreAsync(new StepUpSettings { Required = false });

        async Task<(bool Alice, bool Carol)> BothAsync(ConfirmGroup group)
        {
            var (first, other) = (PassesAsync(alice, group), PassesAsync(carol, group));
            return (await first, await other);
        }

        await AnswerAsync(client, new { password = Password });
        Assert.Equal((true, false), await BothAsync(ConfirmGroup.Apps));

        // Both at the same moment, for a group that asks every time: one change each.
        Assert.All(await Task.WhenAll(AnswerAsync(client, new { password = Password }), AnswerAsync(carolsClient, new { password = Password })), a => Assert.True(a.Ok));
        Assert.Equal((true, true), await BothAsync(ConfirmGroup.StrongTokens));
        Assert.Equal((false, false), await BothAsync(ConfirmGroup.StrongTokens));
        Assert.Equal((true, true), await BothAsync(ConfirmGroup.Apps));

        // A session of one with the other's account counts for nobody.
        Assert.False(await PassesAsync(carol with { SessionId = alice.SessionId }, ConfirmGroup.Apps));
    }

    /// <summary>Every value of every setting into every other, with everything else at its default, switched on and off.</summary>
    [Fact]
    public async Task Each_choice_asks_unless_it_only_asks_for_more()
    {
        var (_, caller, client) = await SignedInAsync();
        using var _1 = client;

        async Task CheckAsync(bool asks, string what, Action<StepUpSettings> from, Action<StepUpSettings> to)
        {
            var (before, after) = (new StepUpSettings(), new StepUpSettings());
            from(before);
            to(after);
            await StoreAsync(before);
            var error = await SaveAsync(caller, after);
            Assert.True(asks == (error?.Code == "stepup.needs-2fa") && asks == (error is not null), $"{what}: {error?.Code}");
        }

        foreach (var on in new[] { true, false })
        {
            await CheckAsync(true, $"sso on to off, {on}", s => s.Ask = on, s => (s.Ask, s.AcceptSso) = (on, false));
            await CheckAsync(true, $"sso off to on, {on}", s => (s.Ask, s.AcceptSso) = (on, false), s => s.Ask = on);
            await CheckAsync(true, $"required on to off, {on}", s => s.Ask = on, s => (s.Ask, s.Required) = (on, false));
            await CheckAsync(false, $"required off to on, {on}", s => (s.Ask, s.Required) = (on, false), s => s.Ask = on);
            await CheckAsync(true, $"more hours, {on}", s => s.Ask = on, s => (s.Ask, s.Hours) = (on, 9));
            await CheckAsync(false, $"fewer hours, {on}", s => s.Ask = on, s => (s.Ask, s.Hours) = (on, 7));
            foreach (var group in Enum.GetValues<ConfirmGroup>())
            {
                foreach (var (was, now) in Enum.GetValues<ConfirmChoice>().SelectMany(a => Enum.GetValues<ConfirmChoice>().Where(b => b != a).Select(b => (a, b))))
                {
                    await CheckAsync(now < was, $"{group} {was} to {now}, {on}", s => { s.Ask = on; s.Choose(group, was); }, s => { s.Ask = on; s.Choose(group, now); });
                }
            }
        }

        await CheckAsync(true, "off", _ => { }, s => s.Ask = false);
        await CheckAsync(false, "on", s => s.Ask = false, _ => { });
        await CheckAsync(true, "on, with less that counts", s => s.Ask = false, s => s.AcceptSso = false);
    }

    [Fact]
    public void The_stronger_of_two_settings_wins_choice_by_choice()
    {
        var a = new StepUpSettings { Ask = false, Hours = 2 };
        a.Choose(ConfirmGroup.Plans, ConfirmChoice.Never);
        a.Choose(ConfirmGroup.Mail, ConfirmChoice.EveryTime);
        var b = new StepUpSettings { Hours = 12, AcceptSso = false };
        b.Choose(ConfirmGroup.People, ConfirmChoice.Never);

        foreach (var both in new[] { a.StrongerOf(b), b.StrongerOf(a) })
        {
            Assert.Equal((true, 12, true, false), (both.Ask, both.Hours, both.Required, both.AcceptSso));
            Assert.Equal((ConfirmChoice.EveryTime, ConfirmChoice.EveryTime, ConfirmChoice.Follow),
                (both.Chosen(ConfirmGroup.Plans), both.Chosen(ConfirmGroup.Mail), both.Chosen(ConfirmGroup.People)));
            // What counts as a second step asks whichever way it changes.
            both.AcceptSso = a.AcceptSso;
            Assert.False(a.IsWeakenedBy(both));
            both.AcceptSso = b.AcceptSso;
            Assert.False(b.IsWeakenedBy(both));
        }

        Assert.Equal(3, new StepUpSettings { Hours = 3 }.StrongerOf(new StepUpSettings { Hours = 5 }).Hours);
    }

    private async Task<(User Admin, CurrentUser Caller, HttpClient Client)> SignedInAsync()
    {
        var admin = await PersonAsync();
        var client = await _test.SignedInClientAsync(admin);
        return (admin, await CallerAsync(admin), client);
    }

    private Task<User> PersonAsync() => _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test", u => u.PasswordHash = UserRules.HashPassword(u, Password));

    private async Task<CurrentUser> CallerAsync(User user) =>
        new(user.Id, user.Username, user.GroupId, await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct)));

    private async Task<bool> PassesAsync(CurrentUser caller, ConfirmGroup group, ConfirmNeed need = ConfirmNeed.Any)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await SignInProof.RequireAsync(AdminCall.ForPage(scope.ServiceProvider, caller), group, null, "test-code", Ct, need) is null;
    }

    private async Task<AdminError?> SaveAsync(CurrentUser caller, StepUpSettings next)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, caller), next, null, Ct);
    }

    private async Task StoreAsync(StepUpSettings settings)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, settings, Ct);
    }

    private sealed record Answered(bool Ok, string? Message);

    private static async Task<Answered> AnswerAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync(AnswerUrl, body, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = (await response.Content.ReadFromJsonAsync<Answered>(Ct))!;
        Assert.Equal(answer.Ok, answer.Message is null);
        return answer;
    }

    private async Task<string> RecoveryCodeAsync(User user)
    {
        const string code = "abcde-fghjk";
        var hashed = Totp.HashRecoveryCodes([code]);
        await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpRecoveryCodes, hashed), Ct));
        return code;
    }

    private static string Code() => Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }

    [GeneratedRegex(@"ConfirmGroup\.(\w+)")]
    private static partial Regex GroupName();

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"")]
    private static partial Regex FormKey();
}
