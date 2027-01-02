using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Mail;
using HomePort.Web.Settings;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Sso.Seerr;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Which stored settings can't be read, which only look odd, and how they're put right.</summary>
public sealed class RepairSettingsTests : IDisposable
{
    private const string Secret = "JBSWY3DPEHPK3PXP";

    private readonly SigninFixture _fixture = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    /// <summary>What earlier versions, the Organizr import and the config API really saved.</summary>
    [Theory]
    [InlineData("""{"enabled":true,"mode":"both","hosts":["ldap://dc.example.com"],"userPrefix":"","userSuffix":"","bindUsername":"","useSsl":false,"useStartTls":false,"baseDn":"","directoryType":"activeDirectory","verifyCertificate":true}""", "both")]
    [InlineData("""{"enabled":true,"mode":"external","hosts":["ldap://dc.example.com"],"userPrefix":null,"userSuffix":null,"bindUsername":null,"verifyCertificate":true}""", "external")]
    [InlineData("""{"mode":"internal","hosts":[],"userPrefix":"","userSuffix":"","bindUsername":"","useSsl":false,"useStartTls":false,"baseDn":"","enabled":false,"directoryType":"activeDirectory"}""", "internal")]
    [InlineData("""{"mode":"","hosts":[],"enabled":false,"directoryType":"activeDirectory"}""", "")]
    [InlineData("""{"hosts":["ldap://dc.example.com"]}""", "internal")]
    [InlineData("""{"enabled":true,"hosts":["ldap://dc.example.com"]}""", "internal")]
    [InlineData("""{"mode":"External","enabled":false}""", "External")]
    [InlineData("""{"mode":"none","enabled":false,"verifyCertificate":true}""", "none")]
    public async Task What_HomePort_saved_for_the_directory_can_be_read(string json, string mode)
    {
        var ldap = await StoredAsync<LdapSettings>(LdapSettings.Section, json);
        Assert.Equal((false, mode), (ldap.Damaged, ldap.Mode));
        Assert.NotNull(ldap.UserPrefix);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"enabled":true,"mode":""}""")]
    [InlineData("""{"enabled":true,"hosts":["ldap://dc.example.com"],"verifyCertificate":true}""")]
    [InlineData("""{"mode":"both","hosts":null}""")]
    [InlineData("""{"mode":"both","hosts":[null]}""")]
    [InlineData("""{"mode":"both","groups":null}""")]
    [InlineData("""{"mode":"both","attributes":null}""")]
    [InlineData("""{"mode":"both","enabled":null}""")]
    public async Task What_is_missing_or_null_for_the_directory_cant(string json)
    {
        var ldap = await StoredAsync<LdapSettings>(LdapSettings.Section, json);
        Assert.Equal((true, LdapSettings.External), (ldap.Damaged, ldap.Mode));
        await _fixture.WithScopeAsync(async services =>
        {
            await Assert.ThrowsAnyAsync<JsonException>(() => services.GetRequiredService<SettingsStore>().GetCheckedAsync<LdapSettings>(LdapSettings.Section, Ct));
            return true;
        });
    }

    [Theory]
    [InlineData("""{"enabled":true,"name":"","tenantId":"","clientId":"homeport","clientSecretExpires":"","discoveryUrl":"","scopes":[],"groupClaim":"","groupMappings":{},"updateGroupsOnLogin":"global"}""", false, false)]
    [InlineData("""{"enabled":true,"name":null,"clientId":"homeport","groupMappings":null,"twoFactor":"admins"}""", false, false)]
    [InlineData("""{"clientId":"homeport"}""", false, true)]
    [InlineData("{}", true, false)]
    [InlineData("""{"enabled":true,"clientId":null}""", true, false)]
    [InlineData("""{"enabled":true,"twoFactor":null}""", true, false)]
    [InlineData("""{"enabled":true,"twoFactor":"Everyone"}""", true, false)]
    [InlineData("""{"enabled":true,"pinnedKeys":null}""", true, false)]
    [InlineData("""{"enabled":true,"scopes":[null]}""", true, false)]
    public async Task A_providers_settings(string json, bool damaged, bool unknown)
    {
        var provider = await StoredAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"), json);
        Assert.Equal(damaged, provider.Damaged);
        Assert.Equal(!damaged && unknown, provider.EnabledUnknown);
        Assert.NotNull(provider.Name);
    }

    [Theory]
    [InlineData("""{"issuer":"https://ship.example.com","links":[]}""", null, false, false)]
    [InlineData("""{"issuer":"https://ship.example.com","links":[]}""", "https://ship.example.com", false, true)]
    [InlineData("""{"on":false,"issuer":null,"links":[]}""", null, false, false)]
    [InlineData("""{"on":true,"issuer":"https://ship.example.com","links":[]}""", "https://ship.example.com", true, false)]
    [InlineData("""{"on":true,"issuer":null,"links":[]}""", null, false, true)]
    [InlineData("""{"on":false,"links":null}""", null, false, true)]
    [InlineData("{}", null, false, true)]
    [InlineData("null", null, false, true)]
    public async Task Following_SHIP(string json, string? copiedFrom, bool on, bool unreadable)
    {
        if (copiedFrom is not null)
        {
            await _fixture.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState { Issuer = copiedFrom });
        }

        await StoreAsync(ShipDirectorySettings.Section, json);
        Assert.Equal((on, unreadable), await ShipAsync());

        // Whoever follows SHIP has the Local account, so then it may be following.
        await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        Assert.Equal((on || unreadable, unreadable), await ShipAsync());

        Task<(bool On, bool Unreadable)> ShipAsync() => _fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            return (await ShipMode.IsOnAsync(db, Ct), await ShipMode.IsUnreadableAsync(db, Ct));
        });
    }

    [Theory]
    [InlineData("""{"ask":false,"groups":{"People":null}}""", true)]
    [InlineData("""{"ask":false,"groups":{"People":"Allways"}}""", true)]
    [InlineData("""{"ask":false,"groups":null}""", true)]
    [InlineData("""{"ask":false,"groups":{"People":"EveryTime"}}""", false)]
    [InlineData("""{"required":true,"acceptSso":true,"ssoMinutes":15}""", false)]
    public async Task What_asks_to_confirm_its_you(string json, bool damaged)
    {
        var stepUp = await StoredAsync<StepUpSettings>(StepUpSettings.Section, json);
        Assert.Equal(damaged, stepUp.Damaged);
        Assert.Equal(damaged || !json.Contains("false", StringComparison.Ordinal), stepUp.Ask);
    }

    [Theory]
    [InlineData("""{"mode":"both","groups":{"enabled":true,"mappings":{"Staff":null}}}""", true)]
    [InlineData("""{"mode":"both","newer":[null],"other":{"list":[null]}}""", false)]
    public async Task A_null_deep_inside_counts_but_not_in_fields_HomePort_doesnt_have(string json, bool damaged) =>
        Assert.Equal(damaged, (await StoredAsync<LdapSettings>(LdapSettings.Section, json)).Damaged);

    [Theory]
    [InlineData("""{"sandbox":null}""", true)]
    [InlineData("""{"frameSources":null}""", true)]
    [InlineData("""{"sandbox":"","iframeAllow":null,"frameSources":"any"}""", false)]
    public async Task The_portals_frame_limits(string json, bool damaged) =>
        Assert.Equal(damaged, (await StoredAsync<PortalSettings>(PortalSettings.Section, json)).Damaged);

    /// <summary>A choice HomePort doesn't know is never the looser one.</summary>
    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"STARTTLS\"")]
    public async Task An_unknown_choice_is_the_strict_one(string security)
    {
        await StoreAsync(MailSettings.Section, $$"""{"host":"smtp.example.com","port":587,"security":{{security}},"username":"mailer","fromAddress":"homeport@example.com"}""");
        var mail = await ToRepairAsync<MailSettings>(MailSettings.Section);
        Assert.Equal((true, MailSettings.SecurityStartTls, "smtp.example.com"), (mail.Damaged, mail.Security, mail.Host));
        Assert.Equal(["security"], mail.Lost!);
        Assert.True(CredentialBindings.NeedsSecretsAgain(MailSettings.Section, mail, FormSnapshot.Copy(mail)));

        Assert.Equal((5, 3), (GroupMapper.Pick([3, 1, 5], "highest"), GroupMapper.Pick([3, 1, 5], OidcSettings.ModeFirst)));
        var moves = new OidcSettings { UpdateGroupsOnLogin = true };
        Assert.Equal((true, true, true, false, false), (Moves("global"), Moves(""), Moves("on"), Moves("off"), Moves("ON")));
        bool Moves(string word) => new OidcProviderSettings { UpdateGroupsOnLogin = word }.ShouldUpdateGroups(moves);
        Assert.Equal((true, false), (new PortalSettings { FrameSources = "tab" }.LimitsFrameSources, new PortalSettings { FrameSources = "any" }.LimitsFrameSources));
    }

    /// <summary>Texts an older version saved as null read the same for the pages and the admin API.</summary>
    [Fact]
    public async Task Both_ways_of_reading_go_by_the_same_rules()
    {
        await StoreAsync(LdapSettings.Section, """{"enabled":true,"mode":"both","hosts":["ldap://dc.example.com"],"userPrefix":null,"bindUsername":null,"verifyCertificate":true}""");
        var ldap = await _fixture.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetCheckedAsync<LdapSettings>(LdapSettings.Section, Ct));
        Assert.Equal((string.Empty, string.Empty, LdapSettings.Both), (ldap.UserPrefix, ldap.BindUsername, ldap.Mode));
    }

    /// <summary>It says how reading went: nothing stored or sent sets it, and it's never written.</summary>
    [Fact]
    public async Task Not_knowing_whether_a_provider_is_on_is_no_setting()
    {
        var provider = await StoredAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"enabledUnknown":true,"clientId":"homeport"}""");
        Assert.False(provider.EnabledUnknown);
        var unknown = await StoredAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"), """{"clientId":"homeport","enabledUnknown":false}""");
        Assert.True(unknown is { EnabledUnknown: true, Enabled: false });
        Assert.DoesNotContain("unknown", JsonSerializer.Serialize(unknown, JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unknown", JsonSerializer.Serialize(new OidcSettings(), JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only too little time fails this, never a slow machine.</summary>
    [Fact]
    public async Task A_refused_name_takes_as_long_as_a_checked_password()
    {
        await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        await _fixture.AddUserAsync("coadmin", "Correct-horse-1", GroupLevels.CoAdmin);
        await StoreAsync(LdapSettings.Section, "{");
        foreach (var name in new[] { "nobody", "coadmin" })
        {
            var (refused, check) = await FastestAsync(() => _fixture.WithScopeAsync(async services =>
            {
                var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
                http.Connection.RemoteIpAddress = IPAddress.Parse(SigninFixture.NewIp());
                var signIn = services.GetRequiredService<PasswordSignIn>();
                Assert.Equal(SignInStatus.Failed, (await signIn.CheckPasswordAsync(http, new SigninSettings { MaxLoginAttempts = 100 }, name, "Wrong-horse-1", Ct)).Status);
                return true;
            }), () => LocalPasswords.SpendTimeAsIfVerifying("Wrong-horse-1"));
            Assert.True(refused > 0.8 * check, $"{name}: {refused} against {check}");
        }

        // In turns, so a machine that's busy for a while slows both.
        static async Task<(TimeSpan Refused, TimeSpan Check)> FastestAsync(Func<Task> refused, Action check)
        {
            var fastest = (Refused: TimeSpan.MaxValue, Check: TimeSpan.MaxValue);
            for (var i = 0; i < 8; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await refused();
                fastest.Refused = clock.Elapsed < fastest.Refused ? clock.Elapsed : fastest.Refused;
                clock.Restart();
                check();
                fastest.Check = clock.Elapsed < fastest.Check ? clock.Elapsed : fastest.Check;
            }

            return fastest;
        }
    }

    /// <summary>A password nobody wrote down the origin of is the directory's only when there's another way in for sure.</summary>
    [Fact]
    public async Task An_Admins_password_of_unknown_origin_works_until_theres_a_Local_account()
    {
        var admin = await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin, change: u => u.PasswordFromDirectory = null);
        await StoreAsync(LdapSettings.Section, "{");
        Assert.True(await WorksAsync(admin.Id));

        var local = await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        Assert.False(await WorksAsync(admin.Id));
        Assert.True(await WorksAsync(local.Id));

        Task<bool> WorksAsync(int id) => _fixture.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, Ct);
            return await ldap.LocalPasswordWorksAsync(db, await db.Users.SingleAsync(u => u.Id == id, Ct), Ct);
        });
    }

    [Fact]
    public async Task The_sign_in_form_saved_as_it_is_repairs_both_parts()
    {
        var caller = await AdminAsync();
        var local = await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => (u.IsLocalAccount, u.DirectorySignInDisabled) = (true, true));
        await StoreAsync(LdapSettings.Section, "{");
        await StoreAsync(SigninSettings.Section, "{}");

        Assert.Equal("stepup.code", (await SaveSigninAsync(caller, code: null))?.Code);
        // Without its code nobody gets in with the Local account.
        Assert.Equal(SigninSettingsAdmin.ChooseAgain, (await SaveSigninAsync(caller, Code()))?.Message);
        await ForgetCodesAsync();
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(local.Id), Secret, Ct);
            return true;
        });
        Assert.Null(await SaveSigninAsync(caller, Code()));
        Assert.False((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        Assert.False((await ReadAsync<SigninSettings>(SigninSettings.Section)).Damaged);
    }

    [Fact]
    public async Task Without_another_way_in_an_Admin_chooses_again_how_passwords_are_checked()
    {
        var caller = await AdminAsync();
        await StoreAsync(LdapSettings.Section, "{");

        Assert.Equal(SigninSettingsAdmin.ChooseAgain, (await SaveSigninAsync(caller, Code()))?.Message);
        Assert.True((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        await ForgetCodesAsync();
        Assert.Null(await SaveSigninAsync(caller, Code(), ldap => ldap.Mode = LdapSettings.Internal));
        Assert.False((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
    }

    [Fact]
    public async Task An_empty_mode_from_an_import_is_saved_as_internal()
    {
        var caller = await AdminAsync();
        await StoreAsync(LdapSettings.Section, """{"mode":"","hosts":[],"enabled":false}""");
        Assert.Null(await SaveSigninAsync(caller, Code(), ldap => ldap.Enabled = true));
        Assert.Equal((false, LdapSettings.Internal), await ReadAsync<LdapSettings>(LdapSettings.Section) is var ldap ? (ldap.Damaged, ldap.Mode) : default);
    }

    [Theory]
    [InlineData("{", "allow-scripts allow-same-origin allow-forms")]
    [InlineData("""{"sandbox":"allow-scripts","frameSources":null,"newer":1}""", "allow-scripts")]
    [InlineData("""{"frameSources":null,"title":"Home","autoExpandNavBar":false}""", "allow-scripts allow-same-origin allow-forms")]
    public async Task Repairing_the_portal_settings_keeps_the_frame_limits(string json, string sandbox)
    {
        var caller = await AdminAsync();
        await StoreAsync(PortalSettings.Section, json);
        var shown = await ToRepairAsync<PortalSettings>(PortalSettings.Section);
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            PortalSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), FormSnapshot.Copy(shown), Ct)));
        var saved = await ReadAsync<PortalSettings>(PortalSettings.Section);
        Assert.Equal((false, sandbox, true), (saved.Damaged, saved.Sandbox, saved.LimitsFrameSources));
        if (json.Contains("title", StringComparison.Ordinal))
        {
            var stored = JsonNode.Parse(await JsonAsync(PortalSettings.Section))!;
            Assert.Equal(("Home", false), ((string?)stored["title"], (bool?)stored["autoExpandNavBar"]));
        }
    }

    [Fact]
    public async Task Other_pages_saved_as_they_are_repair_theirs()
    {
        var caller = await AdminAsync();
        foreach (var section in new[] { StepUpSettings.Section, PlexSsoSettings.Section, PortalSettings.Section, OidcSettings.Section, OidcProviderSettings.SectionFor("generic") })
        {
            await StoreAsync(section, """{"enabled":[],"hours":[],"frameSources":[],"newer":{"a":1}}""");
        }

        await SavedAsync<StepUpSettings>(StepUpSettings.Section, (call, stored) => StepUpAdmin.SaveAsync(call, stored.Copy(), Code(), Ct));
        await SavedAsync<PlexSsoSettings>(PlexSsoSettings.Section, (call, stored) => PlexSsoAdmin.SaveAsync(call.Db, call.Caller, stored.Enabled, TimeProvider.System, Ct));
        await SavedAsync<PortalSettings>(PortalSettings.Section, (call, stored) => PortalSettingsAdmin.SaveAsync(call, FormSnapshot.Copy(stored), Ct));
        await SavedAsync<OidcSettings>(OidcSettings.Section, (call, stored) => OidcAdminActions.SaveGlobalAsync(call, stored, FormSnapshot.Copy(stored), new Confirmation(Code()), Ct));
        await SavedAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("generic"),
            (call, stored) => OidcAdminActions.SaveProviderAsync(call, "generic", FormSnapshot.Copy(stored), SecretStore.Masked, new Confirmation(Code()), Ct));

        async Task SavedAsync<T>(string section, Func<AdminCall, T, Task<AdminError?>> save)
            where T : ReadableWhenDamaged, new()
        {
            await ForgetCodesAsync();
            var stored = await ToRepairAsync<T>(section);
            Assert.True(stored.Damaged, section);
            var refused = await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) => save(AdminCall.ForPage(services, current), stored));
            Assert.True(refused is null, $"{section}: {refused?.Message}");
            Assert.False((await ReadAsync<T>(section)).Damaged, section);
            Assert.Equal(1, (int?)JsonNode.Parse(await JsonAsync(section))!["newer"]?["a"]);
            Assert.Single(await RepairsAsync(), detail => detail.Contains($"'{section}'", StringComparison.Ordinal));
        }
    }

    /// <summary>The Sign-in page doesn't show the directory groups, so what it saves keeps them, or nobody gets in by them.</summary>
    [Theory]
    [InlineData("""{"enabled":true,"mode":"External","hosts":["ldap://dc.example.com"],"verifyCertificate":true,"groups":{"enabled":true,"mappings":{"Staff":2},"denyWhenNoMatch":true}}""", 1)]
    [InlineData("""{"enabled":true,"hosts":["ldap://dc.example.com"],"verifyCertificate":true,"groups":{"enabled":true,"mappings":{"Staff":2},"denyWhenNoMatch":true}}""", 1)]
    [InlineData("""{"enabled":true,"mode":"both","groups":{"enabled":true,"mappings":{"Staff":null},"denyWhenNoMatch":true}}""", 0)]
    [InlineData("""{"enabled":true,"mode":"Both","groups":[]}""", 0)]
    [InlineData("{", 0)]
    public async Task Repairing_the_directory_never_lets_in_more_people(string json, int mappings)
    {
        var caller = await AdminAsync();
        await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        await StoreAsync(LdapSettings.Section, json);
        Assert.Null(await SaveSigninAsync(caller, Code(), ldap => (ldap.Enabled, ldap.Mode, ldap.Hosts) = (true, LdapSettings.Both, ["ldap://dc.example.com"])));
        var ldap = await ReadAsync<LdapSettings>(LdapSettings.Section);
        Assert.Equal((false, true, mappings), (ldap.Damaged, ldap.UsedForSignIn, ldap.Groups.Mappings.Count));
        Assert.Equal(DirectoryGroupOutcome.Deny, DirectoryGroupMapper.Decide(ldap.Groups, new LdapGroups([])).Outcome);
        Assert.NotNull(ldap.Groups.Query(ldap));
        var repair = Assert.Single(await RepairsAsync());
        Assert.Equal(mappings == 0, repair.Contains("directory groups", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_provider_shows_what_is_left_and_strict_choices_for_the_rest()
    {
        var section = OidcProviderSettings.SectionFor("generic");
        await StoreAsync(section, """{"enabled":true,"clientId":"homeport","twoFactor":"Everyone","trustProviderTwoFactor":true,"pinnedKeys":["abc"],"groupMappings":{},"newer":{"a":1}}""");
        var left = await ToRepairAsync<OidcProviderSettings>(section);
        Assert.Equal((true, false, "homeport", OidcProviderSettings.TwoFactorEveryone, false), (left.Damaged, left.Enabled, left.ClientId, left.TwoFactor, left.TrustProviderTwoFactor));
        Assert.Equal(["twoFactor"], left.Lost);
        Assert.Equal(["abc"], left.PinnedKeys);
        var used = await ReadAsync<OidcProviderSettings>(section);
        Assert.Equal((true, false), (used.Damaged, used.Enabled));

        await StoreAsync(section, """{"enabled":true,"clientId":"homeport","twoFactor":"admins","pinnedKeys":[null]}""");
        left = await ToRepairAsync<OidcProviderSettings>(section);
        Assert.Equal((false, OidcProviderSettings.TwoFactorAdmins), (left.Enabled, left.TwoFactor));
    }

    [Fact]
    public async Task Confirm_its_you_keeps_what_can_still_be_read()
    {
        await StoreAsync(StepUpSettings.Section, """{"ask":true,"hours":4,"acceptSso":false,"groups":{"People":"Allways","Mail":"Never"}}""");
        var left = await ToRepairAsync<StepUpSettings>(StepUpSettings.Section);
        Assert.Equal((true, 4, false, ConfirmChoice.EveryTime, ConfirmChoice.Never), (left.Damaged, left.Hours, left.AcceptSso, left.Chosen(ConfirmGroup.People), left.Chosen(ConfirmGroup.Mail)));
    }

    /// <summary>The import leaves what can't be read alone, and says so before and after.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_Organizr_import_leaves_settings_it_cant_read(bool apply)
    {
        string[] sections = [LdapSettings.Section, OidcProviderSettings.SectionFor("entra"), SigninSettings.Section, "mail"];
        using var organizr = new OrganizrFixture();
        foreach (var section in sections)
        {
            await StoreAsync(section, "{\"enabled\":true,\"twoFactor\":\"everyone\"");
        }

        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "before", Ct);
            return true;
        });
        var report = await OrganizrImportTests.RunAsync(_fixture.Factory, organizr, apply);
        foreach (var section in sections)
        {
            Assert.Equal("{\"enabled\":true,\"twoFactor\":\"everyone\"", await JsonAsync(section));
        }

        foreach (var section in sections[..3])
        {
            Assert.Single(report.Warnings, w => w.Message.StartsWith($"{section}: not imported", StringComparison.Ordinal));
        }

        Assert.Equal("before", await _fixture.WithScopeAsync(services => services.GetRequiredService<SecretStore>().GetAsync(LdapSettings.BindPasswordSecret, Ct)));
    }

    /// <summary>The section for what nothing maps stays as it is, and so do its secrets: both those the import has and those it hasn't.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"plugins":["\ud800"]}""")]
    public async Task The_Organizr_import_leaves_an_unmapped_section_it_cant_read(string json)
    {
        using var organizr = new OrganizrFixture();
        await StoreAsync("unmapped", json);
        await _fixture.WithScopeAsync(async services =>
        {
            var secrets = services.GetRequiredService<SecretStore>();
            await secrets.SetAsync("unmapped.examplePluginToken", "before", Ct);
            await secrets.SetAsync("unmapped.gone", "kept", Ct);
            return true;
        });
        var report = await OrganizrImportTests.RunAsync(_fixture.Factory, organizr, true);
        Assert.Equal(json, await JsonAsync("unmapped"));
        Assert.Single(report.Warnings, w => w.Message.StartsWith("unmapped: not imported", StringComparison.Ordinal));
        Assert.Equal(("before", "kept"), await _fixture.WithScopeAsync(async services =>
        {
            var secrets = services.GetRequiredService<SecretStore>();
            return (await secrets.GetAsync("unmapped.examplePluginToken", Ct), await secrets.GetAsync("unmapped.gone", Ct));
        }));
    }

    /// <summary>Half a character takes only the field it's in, and the audit log names that.</summary>
    [Theory]
    [InlineData("""{"title":"Our house","loginMessage":"Hi","\ud800":1}""", "a field without a readable name")]
    [InlineData("""{"title":"Our house","loginMessage":"Hi","other":"\ud800"}""", "other")]
    [InlineData("""{"title":"Our house","loginMessage":"Hi","other":{"deep":[{"\udc00":1}]}}""", "other")]
    public async Task Half_a_character_loses_nothing_else(string json, string lost)
    {
        var caller = await AdminAsync();
        var whole = JsonSerializer.SerializeToNode(new SigninSettings(), JsonSerializerOptions.Web)!.AsObject();
        var stored = whole.ToJsonString()[..^1] + "," + json[1..];
        stored = stored.Replace("\"title\":\"\",", "", StringComparison.Ordinal);
        await StoreAsync(SigninSettings.Section, stored);
        Assert.Equal("Our house", (await ToRepairAsync<SigninSettings>(SigninSettings.Section)).Title);
        Assert.Null(await SaveSigninAsync(caller, Code()));
        var saved = await JsonAsync(SigninSettings.Section);
        Assert.True(SettingsCheck.CanBeRead(SigninSettings.Section, saved), saved);
        Assert.Equal(("Our house", "Hi"), ((string?)JsonNode.Parse(saved)!["title"], (string?)JsonNode.Parse(saved)!["loginMessage"]));
        Assert.Contains($"({lost})", Assert.Single(await RepairsAsync()), StringComparison.Ordinal);
    }

    /// <summary>The same on the portal's page, which keeps fields it doesn't know.</summary>
    [Theory]
    [InlineData(""","other":"\ud800"}""", "other")]
    [InlineData(""","\ud800":1}""", "a field without a readable name")]
    public async Task Half_a_character_in_the_portal_settings_loses_nothing_else(string end, string lost)
    {
        var caller = await AdminAsync();
        // As strict as what stands in for them, so there's nothing to confirm.
        var limited = new PortalSettings { FrameSources = PortalSettings.TabFrameSources, Sandbox = FramePolicy.Strict.Sandbox!, IframeAllow = FramePolicy.Strict.Allow! };
        var whole = JsonSerializer.SerializeToNode(limited, JsonSerializerOptions.Web)!.AsObject();
        whole["newer"] = "kept";
        await StoreAsync(PortalSettings.Section, whole.ToJsonString()[..^1] + end);
        var form = FormSnapshot.Copy(await ToRepairAsync<PortalSettings>(PortalSettings.Section));
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            PortalSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), form, Ct)));
        var saved = await JsonAsync(PortalSettings.Section);
        Assert.True(SettingsCheck.CanBeRead(PortalSettings.Section, saved), saved);
        Assert.Equal("kept", (string?)JsonNode.Parse(saved)!["newer"]);
        Assert.Contains($"({lost})", Assert.Single(await RepairsAsync()), StringComparison.Ordinal);
    }

    /// <summary>What a switch keeps as it was stored can't be written with half a character in it, so nothing is.</summary>
    [Fact]
    public async Task A_change_that_would_keep_half_a_character_is_refused()
    {
        const string json = """{"url":"https://plex.example.com","other":"\ud800"}""";
        await StoreAsync("homepage.plex", json);
        await _fixture.WithScopeAsync(async services =>
        {
            var store = services.GetRequiredService<SettingsStore>();
            await Assert.ThrowsAsync<DamagedSettingsException>(() => store.GetAsync<Dictionary<string, JsonNode?>>("homepage.plex", Ct));
            var kept = new Dictionary<string, JsonElement> { ["other"] = JsonElement.Parse("""["\ud800"]""") };
            await Assert.ThrowsAsync<DamagedSettingsException>(() => store.SaveAsync("homepage.plex", kept, Ct));
            return true;
        });
        Assert.Equal(json, await JsonAsync("homepage.plex"));
    }

    [Theory]
    [InlineData("ldap", """{"enabled":true,"mode":"Both"}""", false)]
    [InlineData("ldap", """{"enabled":true,"mode":"both","userPrefix":""}""", true)]
    [InlineData("oidc.entra", """{"twoFactor":"Everyone"}""", false)]
    [InlineData("oidc.entra", """{"clientId":"homeport"}""", true)]
    [InlineData("portal", "{", false)]
    [InlineData("nobodys", "{}", true)]
    [InlineData("sso.jellyfin", """{"enabled":"perhaps"}""", false)]
    [InlineData("sso.jellyfin", """{"enabled":true,"url":null}""", false)]
    [InlineData("gate", """{"hosts":[null]}""", false)]
    public void A_restore_and_the_import_know_what_can_be_read(string section, string json, bool readable) =>
        Assert.Equal(readable, SettingsCheck.CanBeRead(section, json));

    [Theory]
    [InlineData("mail", "/admin", null)]
    [InlineData("mail", "/admin/security-alerts", null)]
    [InlineData("mail", "/admin", null, """{"host":"mail.example.com","\ud800":1}""")]
    [InlineData("mail", "/admin", null, """{"host":"mail.example.com","host":"mail.example.com"}""")]
    [InlineData(ShipDirectorySettings.Section, "/admin/oidc/ship/people", "hp-ship-unreadable")]
    [InlineData(LdapSettings.Section, "/admin/signin/directory-groups", "hp-dirgroups-unreadable")]
    public Task Admin_pages_open_and_say_what_cant_be_read(string section, string page, string? note, string json = "{") => PageSaysAsync(section, json, page, note);

    /// <summary>Single sign-on and a provider both say that they're off, and not only what's lost.</summary>
    [Theory]
    [InlineData("oidc", "/admin/oidc", "Not readable: groupMappings. Single sign-on is off until")]
    [InlineData("oidc.generic", "/admin/oidc/generic", "Not readable: groupMappings. It&#x27;s off until")]
    public Task A_single_sign_on_page_says_that_its_off(string section, string page, string note) =>
        PageSaysAsync(section, """{"enabled":true,"clientId":"homeport","twoFactor":"none","groupMappings":[[]]}""", page, note);

    private async Task PageSaysAsync(string section, string json, string page, string? note)
    {
        await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        var ip = SigninFixture.NewIp();
        using var client = _fixture.Factory.AnonymousClient();
        using var signedIn = await SigninFixture.PostSignInPageAsync(client, ip, "", "signin", ("Username", "alex"), ("Password", "Correct-horse-1"));
        var cookie = SigninFixture.FindCookie(signedIn, AuthSetup.CookieName)!.Value;
        await StoreAsync(section, json);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(page, UriKind.Relative));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        request.Headers.Add("Cookie", $"{cookie.Name}={cookie.Value}");
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(note ?? "<html", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>While the directory is off, HomePort checks its own passwords whatever the mode says, so these are no damage.</summary>
    [Theory]
    [InlineData("""{"mode":"External","enabled":false}""")]
    [InlineData("""{"mode":"none","enabled":false}""")]
    public async Task A_mode_from_Organizr_stays_usable_while_the_directory_is_off(string json)
    {
        var caller = await AdminAsync();
        var own = await _fixture.AddUserAsync("own", "Correct-horse-1");
        await StoreAsync(LdapSettings.Section, json);
        Assert.True(SettingsCheck.CanBeRead(LdapSettings.Section, json));
        Assert.True(await _fixture.WithScopeAsync(async services =>
        {
            var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, Ct);
            return await ldap.LocalPasswordWorksAsync(services.GetRequiredService<HomePortDb>(), own, Ct);
        }));

        // Switched on, by the config API or on the page, it's still HomePort's own.
        Assert.Null(await ConfigAsync("authBackend", "ldap"));
        Assert.Equal((false, LdapSettings.Internal), await ReadAsync<LdapSettings>(LdapSettings.Section) is var api ? (api.Damaged, api.Mode) : default);
        await StoreAsync(LdapSettings.Section, json);
        Assert.Null(await SaveSigninAsync(caller, Code(), ldap => ldap.Enabled = true));
        Assert.Equal((false, LdapSettings.Internal), await ReadAsync<LdapSettings>(LdapSettings.Section) is var page ? (page.Damaged, page.Mode) : default);
    }

    [Theory]
    [InlineData("groupMappings", """{"Staff":"User"}""")]
    [InlineData("groupClaim", "5")]
    [InlineData("recheckHours", "\"daily\"")]
    [InlineData("twoFactorAcr", "5")]
    [InlineData("updateGroupsOnLogin", "null")]
    [InlineData("idTokenOnly", "\"yes\"")]
    public async Task A_provider_stays_off_until_an_Admin_has_looked_at_what_is_lost(string field, string json)
    {
        var section = OidcProviderSettings.SectionFor("generic");
        var stored = JsonSerializer.SerializeToNode(new OidcProviderSettings { Enabled = true, ClientId = "homeport" }, JsonSerializerOptions.Web)!;
        stored[field] = JsonNode.Parse(json);
        await StoreAsync(section, stored.ToJsonString());
        var left = await ToRepairAsync<OidcProviderSettings>(section);
        Assert.Equal((true, false), (left.Damaged, left.Enabled));
        Assert.Equal([field], left.Lost);
        Assert.Equal(field == "recheckHours" ? 24 : 0, left.RecheckHours);
        Assert.Equal($"Not readable: {field}.", SettingsRepair.Names(left));
    }

    /// <summary>The audit log compares with what was stored: what was off already isn't weakened, what nobody can tell may be.</summary>
    [Theory]
    [InlineData("\"useSsl\":false,\"mode\":\"Both\"", "mode", false)]
    [InlineData("\"useSsl\":true,\"mode\":\"Both\"", "mode", true)]
    [InlineData("\"useSsl\":\"true\",\"mode\":\"both\"", "useSsl", true)]
    public async Task Saving_the_directory_without_TLS_after_a_repair(string fields, string lost, bool weakened)
    {
        var caller = await AdminAsync();
        await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => u.IsLocalAccount = true);
        await StoreAsync(LdapSettings.Section, $$"""{"enabled":true,{{fields}},"hosts":["ldap://dc.example.com"],"verifyCertificate":true}""");
        var left = await ToRepairAsync<LdapSettings>(LdapSettings.Section);
        // Without groups there never were any.
        Assert.Equal((true, !fields.Contains(":true", StringComparison.Ordinal), false), (left.UseSsl, left.LdapsTurnedOn, left.GroupsLost));
        Assert.Null(await SaveSigninAsync(caller, Code(), ldap => (ldap.Mode, ldap.UseSsl) = (LdapSettings.Both, false)));
        var audit = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.Select(a => a.Action).ToListAsync(Ct));
        Assert.Equal(weakened, audit.Contains(HomePort.Web.SecurityAlerts.TlsChanges.Action));
        Assert.Contains($"({lost})", Assert.Single(await RepairsAsync()), StringComparison.Ordinal);
    }

    /// <summary>The directory's Admins keep a way in: their groups come first, on their own page, and nobody is signed out over what was lost.</summary>
    [Fact]
    public async Task Lost_directory_groups_are_set_again_before_the_directory()
    {
        const string Damaged = """{"enabled":true,"mode":"external","hosts":["ldap://dc.example.com"],"baseDn":"DC=example,DC=com","useSsl":true,"verifyCertificate":true,"groups":{"enabled":true,"mappings":null,"denyWhenNoMatch":true},"newer":1}""";
        await StoreAsync(LdapSettings.Section, Damaged.Replace("null", """{"HP Admins":0}""", StringComparison.Ordinal));
        foreach (var name in new[] { "ada", "abe" })
        {
            _fixture.Ldap.Accounts[name] = "Dir-pass-1";
            _fixture.Ldap.People[name] = new($"{name}@example.com", name, null, Groups: new LdapGroups([new LdapGroup("CN=HP Admins,DC=example,DC=com", ["HP Admins"])]));
            Assert.True(await SignsInAsync(name));
        }

        var admin = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == "ada", Ct));
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Secret, Ct);
            return true;
        });
        var caller = await SessionAsync(admin);
        await StoreAsync(LdapSettings.Section, Damaged);

        Assert.Equal(SigninSettingsAdmin.GroupsFirst, await SaveSigninAsync(caller, Code()));
        Assert.Equal(Damaged, await JsonAsync(LdapSettings.Section));
        await ForgetCodesAsync();
        Assert.Equal(DirectoryGroupsAdmin.NobodyNamed, await SaveGroupsAsync([]));
        Assert.Equal(Damaged, await JsonAsync(LdapSettings.Section));

        // With a Local account the directory may wait: it refuses people, and takes nothing from them.
        var local = await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => (u.IsLocalAccount, u.DirectorySignInDisabled) = (true, true));
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(local.Id), Secret, Ct);
            return true;
        });
        await ForgetCodesAsync();
        Assert.Null(await SaveSigninAsync(caller, Code()));
        Assert.True((await ReadAsync<LdapSettings>(LdapSettings.Section)) is { Damaged: false, Groups.Unreadable: true });
        Assert.False(await SignsInAsync("ada"));
        Assert.True(await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Sessions.AnyAsync(s => s.Id == caller.SessionId && !s.Revoked, Ct)));

        // Set again on their own page, also straight away.
        await StoreAsync(LdapSettings.Section, Damaged);
        await ForgetCodesAsync();
        Assert.Null(await SaveGroupsAsync(new() { ["HP Admins"] = GroupLevels.Admin }));
        var ldap = await ReadAsync<LdapSettings>(LdapSettings.Section);
        Assert.Equal((false, LdapSettings.External, false), (ldap.Damaged, ldap.Mode, ldap.Groups.Unreadable));
        Assert.Equal(1, (int?)JsonNode.Parse(await JsonAsync(LdapSettings.Section))!["newer"]);
        await _fixture.Factory.UpdateAsync(db => db.Secrets.Where(s => s.Name == PasswordSignIn.TotpSecretName(admin.Id)).ExecuteDeleteAsync(Ct));
        Assert.True(await SignsInAsync("ada"));
        Assert.True(await SignsInAsync("abe"));

        Task<AdminError?> SaveGroupsAsync(Dictionary<string, int> mappings) => AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            DirectoryGroupsAdmin.SaveAsync(services, current, TimeProvider.System, new DirectoryGroupSettings { Enabled = true, DenyWhenNoMatch = true, Mappings = mappings }, true, Code(), Ct));
    }

    /// <summary>Saving the groups never makes a section whole that doesn't say how passwords are checked.</summary>
    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"enabled":true,"groups":null}""")]
    [InlineData("""{"enabled":true,"mode":"external","baseDn":"\ud800","groups":null}""")]
    [InlineData("""{"enabled":true,"\ud800":"external","groups":null}""")]
    public async Task Directory_groups_set_again_leave_the_rest_unreadable(string json)
    {
        var caller = await AdminAsync();
        await StoreAsync(LdapSettings.Section, json);
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            DirectoryGroupsAdmin.SaveAsync(services, current, TimeProvider.System, new DirectoryGroupSettings { Enabled = true, DenyWhenNoMatch = true, Mappings = new() { ["Staff"] = 2 } }, true, Code(), Ct)));
        Assert.True((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        var left = await ToRepairAsync<LdapSettings>(LdapSettings.Section);
        Assert.Equal((LdapSettings.External, false, 1), (left.Mode, left.GroupsLost, left.Groups.Mappings.Count));
        Assert.Single(await RepairsAsync());
    }

    /// <summary>
    /// Nobody can tell which address the directory had, so the links go to the one that's saved, and a directory-only Admin still gets
    /// in afterwards.
    /// </summary>
    [Theory]
    [InlineData(LdapSettings.External, "useSsl")]
    [InlineData(LdapSettings.External, "useStartTls")]
    [InlineData(LdapSettings.Both, "useSsl")]
    [InlineData(LdapSettings.Both, "useStartTls")]
    public async Task An_Admin_from_the_directory_signs_in_after_its_repair(string mode, string lost)
    {
        _fixture.Ldap.Accounts["ada"] = "Dir-pass-1";
        _fixture.Ldap.People["ada"] = new LdapPerson("ada@example.com", "Ada", null, Groups: new LdapGroups([new LdapGroup("CN=Admins,DC=example,DC=com", ["Admins"])]));
        var json = $$$"""{"enabled":true,"mode":"{{{mode}}}","hosts":["dc.example.com"],"useSsl":false,"useStartTls":false,"baseDn":"DC=example,DC=com","verifyCertificate":true,"groups":{"enabled":true,"mappings":{"Admins":0},"denyWhenNoMatch":true}}""";
        await StoreAsync(LdapSettings.Section, json);
        await StoreAsync(StepUpSettings.Section, """{"required":false,"ask":true}""");
        Assert.True(await SignedInAsync());
        var ada = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == "ada", Ct));
        Assert.Equal(GroupLevels.Admin, ada.GroupId);
        var caller = await SessionAsync(ada);

        await StoreAsync(LdapSettings.Section, json.Replace($"\"{lost}\":false", $"\"{lost}\":\"false\"", StringComparison.Ordinal));
        var (signin, ldap) = (FormSnapshot.Copy(await ToRepairAsync<SigninSettings>(SigninSettings.Section)), FormSnapshot.Copy(await ToRepairAsync<LdapSettings>(LdapSettings.Section)));
        var moved = 0;
        Assert.Null(await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
        {
            Confirmed.WithPassword(services, caller.SessionId!, ada.SecurityStamp);
            return SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), signin, ldap, SecretStore.Masked, null, "again", count => moved = count, Ct);
        }));
        Assert.Equal(ldap.UseSsl ? 1 : 0, moved);
        Assert.False((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        Assert.True(await SignedInAsync());

        async Task<bool> SignedInAsync()
        {
            using var client = _fixture.Factory.AnonymousClient();
            using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "", "signin", ("Username", "ada"), ("Password", "Dir-pass-1"));
            return SigninFixture.FindCookie(response, AuthSetup.CookieName) is not null;
        }
    }

    /// <summary>
    /// The same names may be other people in another directory. So a repair moves no account there, and an ordinary change, which says
    /// what it does, comes after it.
    /// </summary>
    [Theory]
    [InlineData("useSsl", "other.example.com", "DC=example,DC=com")]
    [InlineData("hosts", "other.example.com", "DC=example,DC=com")]
    [InlineData("hosts", "dc.example.com, other.example.com", "DC=example,DC=com")]
    [InlineData("baseDn", "dc.example.com", "DC=other,DC=test")]
    public async Task A_repair_hands_no_account_to_another_directory(string lost, string hosts, string baseDn)
    {
        _fixture.Ldap.Accounts["ada"] = "Dir-pass-1";
        _fixture.Ldap.People["ada"] = new LdapPerson("ada@example.com", "Ada", null);
        var whole = new LdapSettings { Enabled = true, Mode = LdapSettings.External, Hosts = ["ldaps://dc.example.com"], UseSsl = true, BaseDn = "DC=example,DC=com" };
        await _fixture.SaveAsync(LdapSettings.Section, whole);
        await StoreAsync(StepUpSettings.Section, """{"required":false,"ask":true}""");
        Assert.True(await SignedInAsync());
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Username == "ada").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Ct));
        var ada = await _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.AsNoTracking().SingleAsync(u => u.Username == "ada", Ct));
        var caller = await SessionAsync(ada);
        var damaged = JsonSerializer.SerializeToNode(whole, JsonSerializerOptions.Web)!;
        damaged[lost] = new JsonArray(new JsonArray());
        await StoreAsync(LdapSettings.Section, damaged.ToJsonString());

        // Nobody else could sign in, so it isn't saved at all.
        Assert.Equal(SigninSettingsAdmin.AnotherDirectory, (await RepairAsync(hosts, baseDn))?.Message);
        Assert.True((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);

        var local = await _fixture.AddUserAsync("emergency", "Correct-horse-1", GroupLevels.Admin, change: u => (u.IsLocalAccount, u.DirectorySignInDisabled) = (true, true));
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(local.Id), Secret, Ct);
            return true;
        });
        Assert.Null(await RepairAsync(hosts, baseDn));
        Assert.False((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        Assert.False(await SignedInAsync());
        Assert.Equal(PasswordSignIn.DirectoryIssuer(whole), await IssuerAsync());

        // With the address it had it's the same one again, and an ordinary change moves them.
        await StoreAsync(LdapSettings.Section, damaged.ToJsonString());
        Assert.Null(await RepairAsync("ldaps://dc.example.com:3269", "DC=example,DC=com"));
        Assert.True(await SignedInAsync());
        Assert.Null(await RepairAsync(hosts, baseDn));
        Assert.True(await SignedInAsync());
        Assert.Equal(PasswordSignIn.DirectoryIssuer(await ReadAsync<LdapSettings>(LdapSettings.Section)), await IssuerAsync());

        Task<string> IssuerAsync() => _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().ExternalLogins.Where(l => l.UserId == ada.Id).Select(l => l.Issuer).SingleAsync(Ct));

        async Task<AdminError?> RepairAsync(string servers, string dn)
        {
            var (signin, ldap) = (FormSnapshot.Copy(await ToRepairAsync<SigninSettings>(SigninSettings.Section)), FormSnapshot.Copy(await ToRepairAsync<LdapSettings>(LdapSettings.Section)));
            (ldap.Hosts, ldap.BaseDn) = ([.. servers.Split(", ")], dn);
            return await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            {
                Confirmed.WithPassword(services, caller.SessionId!, ada.SecurityStamp);
                return SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), signin, ldap, SecretStore.Masked, null, "again", _ => { }, Ct);
            });
        }

        async Task<bool> SignedInAsync()
        {
            using var client = _fixture.Factory.AnonymousClient();
            using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "", "signin", ("Username", "ada"), ("Password", "Dir-pass-1"));
            return SigninFixture.FindCookie(response, AuthSetup.CookieName) is not null;
        }
    }

    [Theory]
    [InlineData("ldap://dc.example.com:389/dc=example,dc=com", "ldaps://dc.example.com:636/dc=example,dc=com", true)]
    [InlineData("ldaps://dc1.example.com,dc2.example.com:636/dc=x", "ldaps://dc2.example.com:636/dc=x", true)]
    [InlineData("ldaps://dc1.example.com:636/dc=x", "ldaps://dc1.example.com,dc2.example.com:636/dc=x", false)]
    [InlineData("ldaps://[2001:db8::1]:636/dc=x", "ldap://[2001:db8::1]:389/dc=x", true)]
    [InlineData("ldaps://[2001:db8::1]:636/dc=x", "ldaps://[2001:db8::2]:636/dc=x", false)]
    [InlineData("ldaps://dc.example.com:636/dc=a", "ldaps://dc.example.com:636/dc=b", false)]
    [InlineData("ldap://:389/", "ldap://:389/", false)]
    [InlineData("", "ldaps://dc.example.com:636/", false)]
    public void Only_a_port_or_tls_makes_it_the_same_directory(string before, string after, bool same) =>
        Assert.Equal(same, DirectoryLinks.IsSameDirectory(before, after));

    /// <summary>The email password and a client secret are typed again after a repair, when nobody can tell where they went.</summary>
    [Fact]
    public async Task A_stored_password_or_client_secret_isnt_sent_by_guesswork()
    {
        var caller = await AdminAsync();
        await _fixture.WithScopeAsync(async services =>
        {
            var secrets = services.GetRequiredService<SecretStore>();
            await secrets.SetAsync(MailSettings.PasswordSecret, "before", Ct);
            await secrets.SetAsync(OidcProviderSettings.SecretName("entra"), "before", Ct);
            return true;
        });

        await StoreAsync(MailSettings.Section, """{"host":"smtp.example.com","port":[2525],"security":"tls","username":"homeport","fromAddress":"homeport@example.com"}""");
        var (sent, message) = await _fixture.WithScopeAsync(services => MailAdmin.SendTestAsAsync(services, caller, "ada@example.com", "a test", Ct));
        Assert.Equal((false, MailAdmin.CantBeRead), (sent, message));
        Assert.Equal(MailAdmin.ReenterPassword, (await SaveMailAsync(SecretStore.Masked))?.Message);
        Assert.True((await ReadAsync<MailSettings>(MailSettings.Section)).Damaged);
        Assert.Null(await SaveMailAsync("typed again"));
        Assert.False((await ReadAsync<MailSettings>(MailSettings.Section)).Damaged);

        // The lost address reads as the provider's own, which is where this form points too.
        var section = OidcProviderSettings.SectionFor("entra");
        await StoreAsync(section, """{"enabled":true,"clientId":"homeport","tenantId":"contoso.example.com","discoveryUrl":["https://login.example.com"]}""");
        await ForgetCodesAsync();
        Assert.Equal(OidcAdminActions.ReenterClientSecret, (await SaveProviderAsync(SecretStore.Masked))?.Message);
        Assert.Null(await SaveProviderAsync("typed again"));
        Assert.False((await ReadAsync<OidcProviderSettings>(section)).Damaged);

        Task<AdminError?> SaveMailAsync(string password) => AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, async (services, current) =>
        {
            var form = FormSnapshot.Copy(await services.GetRequiredService<SettingsStore>().GetToRepairAsync<MailSettings>(MailSettings.Section, Ct));
            return await MailAdmin.SaveAsync(AdminCall.ForPage(services, current) with { Confirmation = new Confirmation(Code()) }, form, password, Ct);
        });

        Task<AdminError?> SaveProviderAsync(string secret) => AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, async (services, current) =>
        {
            var form = FormSnapshot.Copy(await services.GetRequiredService<SettingsStore>().GetToRepairAsync<OidcProviderSettings>(section, Ct));
            return await OidcAdminActions.SaveProviderAsync(AdminCall.ForPage(services, current), "entra", form, secret, new Confirmation(Code()), Ct);
        });
    }

    /// <summary>Setting Jellyfin up again has no field to type the key in, so without knowing how it was sent the address goes too.</summary>
    [Fact]
    public async Task Jellyfins_address_goes_when_its_certificate_options_cant_be_read()
    {
        var caller = await AdminAsync();
        await StoreAsync(JellyfinSsoSettings.Section, """{"enabled":true,"url":"https://jellyfin.example.com","publicUrl":"https://watch.example.com","disableCertCheck":"no","newer":1}""");
        Assert.Null(await SetUpAsync<JellyfinSsoSettings>(caller, JellyfinSsoSettings.Section, Code()));
        var jellyfin = await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section);
        Assert.Equal((false, false, "", "https://watch.example.com"), (jellyfin.Damaged, jellyfin.Enabled, jellyfin.Url, jellyfin.PublicUrl));
        Assert.Equal(1, jellyfin.Other!["newer"].GetInt32());
        Assert.Contains("entered again", Assert.Single(await RepairsAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Jellyfin_and_Seerr_are_set_up_again_from_what_is_left()
    {
        var caller = await AdminAsync();
        var coAdmin = await SessionAsync(await _fixture.AddUserAsync("helper", "Correct-horse-1", GroupLevels.CoAdmin));
        await StoreAsync(JellyfinSsoSettings.Section, """{"enabled":true,"url":["http://jellyfin.example.com"],"publicUrl":"https://watch.example.com","newer":1}""");
        await StoreAsync(SeerrSsoSettings.Section, """{"enabled":true,"url":"http://seerr.example.com","fallbackUser":5}""");
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(JellyfinSsoSettings.ApiKeySecret, "before", Ct);
            return true;
        });
        // Signing in goes on without it.
        Assert.True(await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section) is { Damaged: true, Enabled: false });
        Assert.Equal(AdminWrite.Damaged.Message, await SsoAdmin.SaveJellyfinAsync(Scopes, caller, new JellyfinSsoSettings(), SecretStore.Masked, new Confirmation(Code()), Ct));

        Assert.Equal(403, (await SetUpAsync<JellyfinSsoSettings>(coAdmin, JellyfinSsoSettings.Section, null))?.Status);
        Assert.Equal("stepup.code", (await SetUpAsync<JellyfinSsoSettings>(caller, JellyfinSsoSettings.Section, null))?.Code);
        Assert.Null(await SetUpAsync<JellyfinSsoSettings>(caller, JellyfinSsoSettings.Section, Code()));
        await ForgetCodesAsync();
        Assert.Null(await SetUpAsync<SeerrSsoSettings>(caller, SeerrSsoSettings.Section, Code()));
        Assert.Null(await SetUpAsync<SeerrSsoSettings>(caller, SeerrSsoSettings.Section, null));

        var jellyfin = await ReadAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section);
        Assert.Equal((false, false, "", "https://watch.example.com", false), (jellyfin.Damaged, jellyfin.Enabled, jellyfin.Url, jellyfin.PublicUrl, jellyfin.QuickConnectForOidc));
        Assert.Equal(1, jellyfin.Other!["newer"].GetInt32());
        Assert.True(await ReadAsync<SeerrSsoSettings>(SeerrSsoSettings.Section) is { Damaged: false, Enabled: true, Url: "http://seerr.example.com", FallbackUser: "" });
        Assert.Equal(2, (await RepairsAsync()).Count);
        Assert.Contains(await RepairsAsync(), detail => detail.Contains("'sso.jellyfin'", StringComparison.Ordinal) && detail.Contains("(url)", StringComparison.Ordinal));

        // The key only goes to a new address when it's typed again.
        await ForgetCodesAsync();
        jellyfin.Url = "http://elsewhere.example.com";
        Assert.StartsWith("Enter the API key again", await SsoAdmin.SaveJellyfinAsync(Scopes, caller, jellyfin, SecretStore.Masked, new Confirmation(Code()), Ct), StringComparison.Ordinal);
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, caller, jellyfin, "typed", new Confirmation(Code()), Ct));
    }

    private Task<AdminError?> SetUpAsync<T>(CurrentUser who, string section, string? code)
        where T : ReadableWhenDamaged, new() =>
        AdminPage.RunAsCallerAsync(Scopes, who, TimeProvider.System, (services, current) =>
            SettingsRepair.SetUpAgainAsync<T>(AdminCall.ForPage(services, current) with { Confirmation = new Confirmation(code) }, section, ConfirmGroup.Apps, Ct));

    /// <summary>What doesn't decide who signs in can be repaired by key, and its secret doesn't go along to an address nobody can compare.</summary>
    [Theory]
    [InlineData("""{"url":["http://plex.example.com"]}""", "plexURL", "http://plex.example.com", null, 422)]
    [InlineData("""{"url":["http://plex.example.com"]}""", "plexURL", "http://plex.example.com", "typed", null)]
    [InlineData("""{"url":["http://plex.example.com"]}""", "plexURL", "", null, null)]
    [InlineData("""{"url":"http://plex.example.com","disableCertCheck":"perhaps"}""", "plexDisableCertCheck", "false", null, 422)]
    [InlineData("""{"url":"http://plex.example.com","disableCertCheck":"perhaps"}""", "plexDisableCertCheck", "false", "typed", null)]
    [InlineData("""{"url":"http://plex.example.com","disableCertCheck":"perhaps"}""", "plexURL", "http://plex.example.com/", "typed", 409)]
    [InlineData("""{"url":["http://plex.example.com"]}""", null, null, "typed", 409)]
    [InlineData("{", "plexURL", "http://plex.example.com", "typed", null)]
    public async Task The_config_API_repairs_a_homepage_section_when_all_of_it_can_be_read_afterwards(string json, string? key, string? value, string? token, int? refused)
    {
        const string Section = "homepage.plex";
        await StoreAsync(Section, json);
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync("homepage.plex.token", "before", Ct);
            return true;
        });
        var error = await ConfigAsync([.. new[] { (key, value), ("plexToken", token) }.Where(k => k.Item1 is not null && k.Item2 is not null).Select(k => (k.Item1!, k.Item2!))]);
        Assert.Equal(refused, error?.Status);
        Assert.Equal(refused is null, SettingsCheck.CanBeRead(Section, await JsonAsync(Section)));
        Assert.Equal(refused is null && token is not null ? token : "before",
            await _fixture.WithScopeAsync(services => services.GetRequiredService<SecretStore>().GetAsync("homepage.plex.token", Ct)));
    }

    [Theory]
    [InlineData(SigninBackgroundSettings.Section, """{"file":null,"dim":"much"}""", "/admin/signin", "hp-background-damaged")]
    [InlineData(LdapSettings.Section, """{"enabled":true,"mode":"both","useSsl":"true","groups":{"mappings":null}}""", "/admin/signin", "Not readable: groups.mappings, useSsl.")]
    [InlineData(JellyfinSsoSettings.Section, """{"url":[]}""", "/admin/sso/apps", "hp-unreadable-sso-jellyfin")]
    [InlineData(SeerrSsoSettings.Section, "{", "/admin/sso/apps", "hp-unreadable-sso-seerr")]
    [InlineData(LdapSettings.Section, """{"enabled":true,"mode":"both","groups":{"mappings":null}}""", "/admin/signin/directory-groups", "hp-dirgroups-unreadable")]
    public Task Pages_name_what_cant_be_read(string section, string json, string page, string note) => PageSaysAsync(section, json, page, note);

    private async Task<bool> SignsInAsync(string name)
    {
        using var client = _fixture.Factory.AnonymousClient();
        using var response = await SigninFixture.PostSignInPageAsync(client, SigninFixture.NewIp(), "", "signin", ("Username", name), ("Password", "Dir-pass-1"));
        return SigninFixture.FindCookie(response, AuthSetup.CookieName) is not null;
    }

    private Task<AdminError?> ConfigAsync(string key, string value) => ConfigAsync((key, value));

    private Task<AdminError?> ConfigAsync(params (string Key, string Value)[] changes) => _fixture.WithScopeAsync(async services =>
    {
        var plan = new ConfigPlan();
        foreach (var (key, value) in changes)
        {
            if (plan.Add(key, JsonValue.Create(value)) is { } invalid)
            {
                return invalid;
            }
        }

        return await plan.ApplyAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SecretStore>(), DateTime.UtcNow, Ct);
    });

    private Task<List<string>> RepairsAsync() => _fixture.WithScopeAsync(services =>
        services.GetRequiredService<HomePortDb>().AuditLog.Where(a => a.Action == SettingsRepair.Action).Select(a => a.Detail!).ToListAsync(Ct));

    private Task<T> ToRepairAsync<T>(string section)
        where T : ReadableWhenDamaged, new() =>
        _fixture.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetToRepairAsync<T>(section, Ct));

    /// <summary>A Co-Admin's save keeps the rest as stored, which can't be read. It says so, and the directory's damage doesn't matter to it.</summary>
    [Fact]
    public async Task A_Co_Admins_text_waits_for_an_Admin_to_repair_the_page()
    {
        await AdminAsync();
        var coAdmin = await SessionAsync(await _fixture.AddUserAsync("helper", "Correct-horse-1", GroupLevels.CoAdmin));
        await StoreAsync(LdapSettings.Section, "{");
        Assert.Null(await SaveTextAsync());
        Assert.Equal("Welcome", (await ReadAsync<SigninSettings>(SigninSettings.Section)).Title);

        await StoreAsync(SigninSettings.Section, "{");
        Assert.Equal(AdminWrite.Damaged, await SaveTextAsync());
        Assert.Equal("{", await JsonAsync(SigninSettings.Section));

        await StoreAsync(OidcSettings.Section, "{");
        Assert.NotNull(await OidcAdminActions.SaveGlobalAsync(Scopes, coAdmin, new OidcSettings { AutoRedirect = true }, new Confirmation(null), Ct));
        Assert.Equal("{", await JsonAsync(OidcSettings.Section));

        // The same on the other page a Co-Admin has: no look at what's left, and no save over it.
        await StoreAsync(PortalSettings.Section, """{"title":"Home","mode":[]}""");
        Assert.Equal(AdminWrite.Damaged, await AdminPage.RunAsCallerAsync(Scopes, coAdmin, TimeProvider.System, (services, current) =>
            PortalSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), new PortalSettings(), Ct)));
        Assert.Equal(AdminWrite.Damaged, await AdminPage.RunAsCallerAsync(Scopes, coAdmin, TimeProvider.System, async (services, _) =>
        {
            await PortalMode.SaveAsync(services.GetRequiredService<SettingsStore>(), PortalMode.Full, Ct);
            return null;
        }));
        Assert.Equal("""{"title":"Home","mode":[]}""", await JsonAsync(PortalSettings.Section));

        // Whatever page comes next: the entry every repair writes isn't there for anybody else.
        Assert.Equal(AdminWrite.Damaged, await AdminPage.RunAsCallerAsync(Scopes, coAdmin, TimeProvider.System, async (services, current) =>
        {
            SettingsRepair.Audit(services.GetRequiredService<HomePortDb>(), current, TimeProvider.System, "signin",
                await services.GetRequiredService<SettingsStore>().GetToRepairAsync<SigninSettings>(SigninSettings.Section, Ct));
            return null;
        }));
        Assert.Empty(await RepairsAsync());

        Task<AdminError?> SaveTextAsync() => AdminPage.RunAsCallerAsync(Scopes, coAdmin, TimeProvider.System, (services, _) =>
            SigninSettingsAdmin.SavePageTextAsync(services, new SigninSettings { Title = "Welcome" }, SecretFiles.UnknownCount, Ct));
    }

    [Theory]
    [InlineData("""{"mode":"external","enabled":null}""", "ldapBindUsername", "reader", 409)]
    [InlineData("{", "authType", "both", 409)]
    [InlineData("""{"mode":"both"}""", "authType", "", 422)]
    [InlineData("""{"mode":"","enabled":false}""", "authType", "", 422)]
    [InlineData("""{"mode":"","enabled":false}""", "authType", "internal", null)]
    [InlineData("{", "ldapBindPassword", "made-up", 409)]
    [InlineData("{", "ldapBindPassword", "", 409)]
    [InlineData("""{"mode":"both"}""", "ldapBindPassword", "made-up", null)]
    [InlineData("""{"mode":"both"}""", "authType", "everybody", 422)]
    [InlineData("""{"mode":"both"}""", "authType", "external", null)]
    [InlineData("""{"mode":"","enabled":false}""", "authBackend", "ldap", null)]
    public async Task The_config_API_never_passes_a_few_keys_off_as_all(string json, string key, string value, int? refused)
    {
        await StoreAsync(LdapSettings.Section, json);
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "before", Ct);
            return true;
        });
        var error = await _fixture.WithScopeAsync(async services =>
        {
            var plan = new ConfigPlan();
            return plan.Add(key, JsonValue.Create(value)) ?? await plan.ApplyAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SecretStore>(), DateTime.UtcNow, Ct);
        });
        Assert.Equal(refused, error?.Status);
        var secret = await _fixture.WithScopeAsync(services => services.GetRequiredService<SecretStore>().GetAsync(LdapSettings.BindPasswordSecret, Ct));
        Assert.Equal(refused is null && key == "ldapBindPassword" ? value : "before", secret);
        if (refused is null)
        {
            Assert.False((await ReadAsync<LdapSettings>(LdapSettings.Section)).Damaged);
        }
        else
        {
            Assert.Equal(json, await JsonAsync(LdapSettings.Section));
        }
    }

    /// <summary>Single sign-on doesn't need the directory, or anything else here, and its second step is still asked for.</summary>
    [Theory]
    [InlineData("none")]
    [InlineData(LdapSettings.Section)]
    [InlineData(SigninSettings.Section)]
    [InlineData(StepUpSettings.Section)]
    [InlineData(ShipDirectorySettings.Section)]
    public async Task Single_sign_on_goes_on_while_other_settings_cant_be_read(string damaged)
    {
        using var test = new OidcTestApp();
        var user = await test.AddUserAsync("alice", GroupLevels.Admin);
        await test.ConfigureAsync();
        await test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            if (damaged != "none")
            {
                await db.Settings.Where(s => s.Name == damaged).ExecuteDeleteAsync(Ct);
                db.Settings.Add(new SettingsSection { Name = damaged, Json = "{", Updated = DateTime.UtcNow.AddDays(-1) });
            }

            return await db.SaveChangesAsync(Ct);
        });

        Assert.True(await SignedInAsync());
        await test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("keycloak"), Ct);
            provider.TwoFactor = OidcProviderSettings.TwoFactorEveryone;
            await store.SaveAsync(OidcProviderSettings.SectionFor("keycloak"), provider, Ct);
            return true;
        });
        Assert.False(await SignedInAsync());

        async Task<bool> SignedInAsync()
        {
            test.Idp.Claims = FakeIdp.Person("sub-alice", "alice", "alice@example.test");
            using var client = test.Client();
            using var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct);
            var to = start.Headers.Location!;
            var (code, state) = (test.Idp.Approve(to), QueryHelpers.ParseQuery(to.Query)["state"].ToString());
            using var back = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative), Ct);
            Assert.NotEqual(HttpStatusCode.InternalServerError, back.StatusCode);
            return SigninFixture.FindCookie(back, AuthSetup.CookieName) is not null;
        }
    }

    private IServiceScopeFactory Scopes => _fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>();

    private static string Code() => Totp.Code(Secret, Totp.StepAt(DateTimeOffset.UtcNow));

    private Task ForgetCodesAsync() => _fixture.Factory.UpdateAsync(async db =>
    {
        await db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpLastStep, (long?)null), Ct);
        await db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow), Ct);
    });

    private async Task<CurrentUser> AdminAsync()
    {
        var admin = await _fixture.AddUserAsync("alex", "Correct-horse-1", GroupLevels.Admin);
        await _fixture.WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Secret, Ct);
            return true;
        });
        return await SessionAsync(admin);
    }

    private Task<CurrentUser> SessionAsync(User user) => _fixture.WithScopeAsync(async services =>
    {
        var (db, now) = (services.GetRequiredService<HomePortDb>(), DateTime.UtcNow);
        var session = new Session { Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(Ct);
        return new CurrentUser(user.Id, user.Username, user.GroupId, session.Id);
    });

    // As the page does: copies of what it loaded.
    private async Task<AdminError?> SaveSigninAsync(CurrentUser caller, string? code, Action<LdapSettings>? change = null)
    {
        var (signin, ldap) = (FormSnapshot.Copy(await ToRepairAsync<SigninSettings>(SigninSettings.Section)), FormSnapshot.Copy(await ToRepairAsync<LdapSettings>(LdapSettings.Section)));
        change?.Invoke(ldap);
        return await AdminPage.RunAsCallerAsync(Scopes, caller, TimeProvider.System, (services, current) =>
            SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), signin, ldap, SecretStore.Masked, code, "again", _ => { }, Ct));
    }

    private async Task<T> StoredAsync<T>(string section, string json)
        where T : class, new()
    {
        await StoreAsync(section, json);
        return await ReadAsync<T>(section);
    }

    private Task<T> ReadAsync<T>(string section)
        where T : class, new() =>
        _fixture.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetAsync<T>(section, Ct));

    private Task<string> JsonAsync(string section) =>
        _fixture.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Settings.Where(s => s.Name == section).Select(s => s.Json).SingleAsync(Ct));

    private Task StoreAsync(string section, string json) => _fixture.Factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync(Ct);
    });
}
