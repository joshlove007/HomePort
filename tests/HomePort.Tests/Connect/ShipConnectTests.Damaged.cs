using System.Net.Http.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.SelfService;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Connect;

/// <summary>Stored settings that can't be read: connecting stops before it writes, says so, and never writes over them.</summary>
public sealed partial class ShipConnectTests
{
    private static readonly string ShipSection = OidcProviderSettings.SectionFor(OidcPresets.Ship);

    private async Task<string?> RowAsync(string section) => await _app.WithDbAsync(db => db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => s.Json).SingleOrDefaultAsync(Ct));

    private Task<int> StoreAsync(string section, string? json) => _app.WithDbAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        if (json is not null)
        {
            db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow.AddDays(-1) });
        }

        return await db.SaveChangesAsync(Ct);
    });

    public static TheoryData<string, string, string> Unreadable => new()
    {
        { OidcSettings.Section, "{", "the single sign-on settings right now" },
        { "oidc.ship", "{\"discoveryUrl\":5}", "the single sign-on settings for" },
        { "oidc.entra", "{", "the single sign-on settings for" },
        { ShipDirectorySettings.Section, "{", "following SHIP" },
        { ShipDirectorySettings.Section, "{\"on\":true}", "following SHIP" },
        { DockApps.Section, "{", "which apps are docked" },
        { DockApps.Section, "{\"apps\":null}", "which apps are docked" },
        { DockApps.Section, "{\"apps\":{\"1\":null}}", "which apps are docked" },
        { ShipSettings.Section, "{", "where SHIP is" },
        { SelfServiceSettings.Section, "{\"passwordPortal\":{\"url\":5}}", "recovery and sign-up" },
        { GateSettings.Section, "{", "the gate" },
        { TabFrameHints.Section, "{", "which tabs can't be shown" },
        { TabFrameHints.Section, "{\"blocked\":null}", "which tabs can't be shown" },
    };

    public static TheoryData<string> EverySection => [.. SettingsCheck.KnownSections.Select(s => s.Key).Append(TabFrameHints.Section).Append(OidcProviderSettings.SectionFor("generic")).Distinct()];

    /// <summary>For every section there is, so a new one that connecting reads is noticed: either it stops before it starts and the code goes out, or it doesn't matter.</summary>
    [Theory]
    [MemberData(nameof(EverySection))]
    public async Task Any_section_that_cant_be_read_stops_it_in_time_or_doesnt_matter(string section)
    {
        const string Json = "[[[]]]";
        var admin = await SignInAsync();
        var good = await RowAsync(section);
        await StoreAsync(section, Json);
        var problem = (await Connect.LookAsync(FakeShip.Origin, Current, Ct)).Problem;
        var refused = await TryStartAsync(admin);
        Assert.Equal(problem, refused.Error?.Message);

        await StoreAsync(section, good);
        var back = _ship.Allow(await StartAsync(admin));
        await StoreAsync(section, Json);
        var attempt = await FinishAsync(admin, back);

        Assert.Equal(problem is null ? 1 : 0, _ship.Exchanges.Count);
        Assert.Equal(problem is null, attempt[ConnectPart.Docking].State == ConnectState.Done);
        Assert.Equal(problem is null, attempt[ConnectPart.SignIn].State == ConnectState.Done);
        Assert.Equal(problem is null, attempt[ConnectPart.People].State == ConnectState.Done);
        if (problem is not null)
        {
            Assert.Equal(problem, attempt[ConnectPart.Docking].Message);
        }

        Assert.Equal(Json, await RowAsync(section));
    }

    /// <summary>Only the password portal says that the other provider is a SHIP.</summary>
    [Theory]
    [InlineData("\"https://old.example.test\"", "5")]
    [InlineData("5", "\"SHIP\"")]
    public async Task Another_ship_that_only_the_password_portal_knows_isnt_missed(string url, string name)
    {
        var admin = await SignInAsync();
        await StoreAsync(OidcProviderSettings.SectionFor("generic"), """{"enabled":true,"name":"Login","clientId":"homeport","discoveryUrl":"https://old.example.test/.well-known/openid-configuration"}""");
        await StoreAsync(SelfServiceSettings.Section, $$$"""{"passwordPortal":{"url":{{{url}}},"name":{{{name}}}}}""");

        var start = await TryStartAsync(admin);

        Assert.Null(start.Url);
        Assert.Contains("recovery and sign-up", start.Error?.Message, StringComparison.Ordinal);
        Assert.Empty(_ship.Exchanges);
    }

    [Theory]
    [InlineData(DockApps.Section, "{", "which apps are docked")]
    [InlineData(TabFrameHints.Section, "{", "which tabs can't be shown")]
    [InlineData(TabFrameHints.Section, "{\"blocked\":null}", "which tabs can't be shown")]
    public async Task Removing_the_tab_says_what_it_cant_read(string section, string json, string says)
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);
        var good = await RowAsync(section);
        await StoreAsync(section, json);

        Assert.False(await Connect.CanRemoveTabAsync(attempt));
        Assert.Contains(says, (await Connect.RemoveTabAsync(admin.User, attempt.Id))?.Message, StringComparison.Ordinal);
        Assert.Equal(json, await RowAsync(section));
        Assert.Equal(0, await DeletedAsync());

        await StoreAsync(section, good);
        Assert.Null(await Connect.RemoveTabAsync(admin.User, attempt.Id));
        Assert.Equal(1, await DeletedAsync());
    }

    /// <summary>The tab is gone then, and the gate only reads its settings again.</summary>
    [Fact]
    public async Task The_tab_can_go_while_the_gates_settings_cant_be_read()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);
        await StoreAsync(GateSettings.Section, "{");

        Assert.Null(await Connect.RemoveTabAsync(admin.User, attempt.Id));
        Assert.Equal(1, await DeletedAsync());
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task With_settings_it_cant_read_it_doesnt_start(string section, string json, string says)
    {
        var admin = await SignInAsync();
        await StoreAsync(section, json);

        Assert.Contains(says, (await Connect.LookAsync(FakeShip.Origin, Current, Ct)).Problem, StringComparison.Ordinal);
        var start = await TryStartAsync(admin);

        Assert.Null(start.Url);
        Assert.Contains(says, start.Error?.Message, StringComparison.Ordinal);
        Assert.Equal(json, await RowAsync(section));
        Assert.Empty(await AuditAsync());
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Settings_damaged_before_the_return_cost_no_secret_and_stay_as_they_are(string section, string json, string says)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        var good = await RowAsync(section);
        await StoreAsync(section, json);

        var attempt = await FinishAsync(admin, back);

        Assert.Empty(_ship.Exchanges);
        Assert.Contains(says, attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Contains(says, attempt[ConnectPart.Docking].Message, StringComparison.Ordinal);
        Assert.Equal(json, await RowAsync(section));
        Assert.Equal(0, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct)));

        await StoreAsync(section, good);
        await RunAsync(attempt);
        Assert.Equal(ConnectState.Done, attempt[ConnectPart.Docking].State);
        Assert.True(await DockedAsync());
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Settings_damaged_during_the_exchange_stay_and_try_again_finishes(string section, string json, string says)
    {
        var admin = await SignInAsync();
        var back = _ship.Allow(await StartAsync(admin));
        var good = await RowAsync(section);
        _ship.During = () => StoreAsync(section, json);

        var attempt = await FinishAsync(admin, back);

        Assert.Equal((ConnectState.Problem, ConnectNext.TryAgain), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.SignIn].Next));
        Assert.Contains(says, attempt[ConnectPart.SignIn].Message, StringComparison.Ordinal);
        Assert.Equal((ConnectState.Problem, ConnectNext.TryAgain), (attempt[ConnectPart.Docking].State, attempt[ConnectPart.Docking].Next));
        Assert.Equal(json, await RowAsync(section));
        Assert.Equal(0, await _app.WithDbAsync(db => db.Tabs.CountAsync(t => t.Url!.StartsWith(FakeShip.Origin), Ct)));

        _ship.During = null;
        await StoreAsync(section, good);
        await RunAsync(attempt);
        Assert.Equal((ConnectState.Done, ConnectState.Done), (attempt[ConnectPart.SignIn].State, attempt[ConnectPart.Docking].State));
        Assert.Equal(_ship.Secrets.Single(), await SecretAsync());
        Assert.Single(_ship.Exchanges);
    }

    [Fact]
    public async Task The_tab_isnt_removed_while_nobody_can_tell_what_it_is()
    {
        var admin = await SignInAsync();
        var attempt = await KeptAsync(admin);
        await StoreAsync(DockApps.Section, "{");

        Assert.False(await Connect.CanRemoveTabAsync(attempt));
        Assert.NotNull(await Connect.RemoveTabAsync(admin.User, attempt.Id));
        Assert.Equal("{", await RowAsync(DockApps.Section));
        Assert.Equal(0, await DeletedAsync());
    }

    private Task<int> CanSignInAsync(Admin admin) =>
        _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, LocalPasswords.Hash(new User { Username = "x" }, "Correct-horse-1")), Ct));

    /// <summary>The provider with a field of somebody's that can't be read, and its held-back mapping still there.</summary>
    private async Task<string> DamageProviderAsync(string field = "scopes", string value = "5")
    {
        var row = JsonNode.Parse((await RowAsync(ShipSection))!)!.AsObject();
        row[field] = JsonNode.Parse(value);
        await StoreAsync(ShipSection, row.ToJsonString());
        return row.ToJsonString();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_held_mapping_isnt_let_go_over_settings_that_cant_be_read(bool shared)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var held = await HeldAsync(admin);
        var (section, json) = shared ? (OidcSettings.Section, "{") : (ShipSection, await DamageProviderAsync());
        await StoreAsync(section, json);

        Assert.NotNull(await HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));
        Assert.NotNull(await HeldMappings.LetGoAsync(_app.Scopes, admin.User, OidcPresets.Ship, new RightsQuestion("", [new(OidcPresets.Ship, "Crew", GroupLevels.Admin)], ""), Confirmed.Passed, Ct));

        Assert.Equal(json, await RowAsync(section));
    }

    [Theory]
    [InlineData("scopes", false)]
    [InlineData("discoveryUrl", false)]
    [InlineData("discoveryUrl", true)]
    [InlineData("discoveryUrl", true, true)]
    public async Task Repairing_the_provider_keeps_what_waits_unless_the_question_said_so(string lost, bool elsewhere, bool yes = false)
    {
        var admin = await ConnectedWithLeftoversAsync();
        // Somebody has to be able to sign in after a repair.
        await CanSignInAsync(admin);
        var address = (await ProviderAsync()).DiscoveryUrl;
        await DamageProviderAsync(lost);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups);

        // As the provider's page does it.
        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_app.Scopes, OidcPresets.Ship, Ct);
        var form = FormSnapshot.Copy(loaded);
        (form.Enabled, form.Scopes) = (true, ["openid", "profile", "email", "groups"]);
        form.DiscoveryUrl = elsewhere ? "https://new.example.test/.well-known/openid-configuration" : address;
        var question = await OidcAdminRights.QuestionAsync(_app.Scopes,
            now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(OidcPresets.Find(OidcPresets.Ship)!, loaded, form, now.Global, loaded)), Ct);
        Assert.Equal(elsewhere, question?.LetGo.Any(m => m.Group == "Crew") == true);
        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "a-new-secret", Confirmed.Passed, Ct, loaded: loaded, agreed: yes ? question : null));

        var saved = await ProviderAsync();
        Assert.False(saved.Damaged);
        Assert.Equal(yes ? [] : ["Crew"], saved.HeldGroups);
        Assert.Contains(await _app.WithDbAsync(db => db.AuditLog.AsNoTracking().ToListAsync(Ct)), a => a.Action == SettingsRepair.Action);
    }

    /// <summary>From before anything could wait: nothing waits, and sign-in goes on.</summary>
    [Fact]
    public async Task A_provider_that_never_had_anything_waiting_is_read_as_before()
    {
        await ConnectedWithLeftoversAsync();
        var row = JsonNode.Parse((await RowAsync(ShipSection))!)!.AsObject();
        Assert.True(row.Remove("heldGroups") & row.Remove("heldFor") & row.Remove("connectedShip"));
        await StoreAsync(ShipSection, row.ToJsonString());

        var provider = await ProviderAsync();

        Assert.Equal((false, true), (provider.Damaged, provider.Enabled));
        Assert.Empty(provider.HeldGroups);
    }

    /// <summary>Without the address it was held for, nobody can tell that it's another one now, so it goes on waiting.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_waits_without_an_address_waits_everywhere(bool missing)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await CanSignInAsync(admin);
        var row = JsonNode.Parse((await RowAsync(ShipSection))!)!.AsObject();
        row.Remove("heldFor");
        if (!missing)
        {
            row["heldFor"] = null;
        }

        await StoreAsync(ShipSection, row.ToJsonString());
        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_app.Scopes, OidcPresets.Ship, Ct);
        Assert.False(loaded.Damaged);
        Assert.True(loaded.Holds("Crew"));
        var form = FormSnapshot.Copy(loaded);
        form.DiscoveryUrl = "https://new.example.test/.well-known/openid-configuration";

        Assert.Null(await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, form, "a-new-secret", Confirmed.Passed, Ct, loaded: loaded));

        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[\"Crew\",null]")]
    public async Task When_what_waits_cant_be_read_the_provider_is_off_and_turning_it_on_asks(string value)
    {
        await ConnectedWithLeftoversAsync();
        await DamageProviderAsync("heldGroups", value);

        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_app.Scopes, OidcPresets.Ship, Ct);
        Assert.True(loaded.Damaged);
        Assert.False((await ProviderAsync()).Enabled);
        Assert.False(loaded.Enabled);

        var form = FormSnapshot.Copy(loaded);
        form.Enabled = true;
        var question = await OidcAdminRights.QuestionAsync(_app.Scopes,
            now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(OidcPresets.Find(OidcPresets.Ship)!, loaded, form, now.Global, loaded)), Ct);

        Assert.Contains("\"Crew\"", question?.Text, StringComparison.Ordinal);
    }

    /// <summary>The config route: shared mappings that wait for a provider too are saved there, but not over one that can't be read.</summary>
    [Theory]
    [InlineData("scopes")]
    [InlineData("pinnedKeys")]
    public async Task The_config_route_doesnt_write_a_stand_in_over_the_provider(string field)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await CanSignInAsync(admin);
        Assert.Empty((await ProviderAsync()).GroupMappings!);
        var shared = (await ConfigAsync()).Global.GroupMappings!;
        var json = await DamageProviderAsync(field);
        var before = await RowAsync(OidcSettings.Section);
        var root = await _app.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == admin.User.Id, Ct));
        using var client = await Confirmed.ClientAsync(_app.App, root);
        var mappings = new Dictionary<string, int>(shared) { ["/Crew"] = GroupLevels.Admin };

        using var response = await client.PutAsJsonAsync(new Uri("/api/v2/config", UriKind.Relative), new { oidcGroupMappings = System.Text.Json.JsonSerializer.Serialize(mappings), giveAdminRights = true }, Ct);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(AdminWrite.Damaged.Message, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), StringComparison.Ordinal);
        Assert.Equal((json, before), (await RowAsync(ShipSection), await RowAsync(OidcSettings.Section)));
    }

    /// <summary>That page doesn't show everything a repair decides.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Setting_ship_up_by_hand_doesnt_write_over_settings_that_cant_be_read(bool shared)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await CanSignInAsync(admin);
        var (section, json) = shared ? (OidcSettings.Section, "{") : (ShipSection, await DamageProviderAsync());
        await StoreAsync(section, json);

        var refused = await ShipSignIn.SaveAsync(_app.Scopes, admin.User, new(FakeShip.Origin, "homeport", "secret", true, false, true), Ct, Confirmed.Passed);

        Assert.Contains("can't be read", refused, StringComparison.Ordinal);
        Assert.Equal(json, await RowAsync(section));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"on\":true}")]
    public async Task Letting_a_mapping_go_and_stopping_to_follow_leave_ships_damaged_settings_alone(string json)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var held = await HeldAsync(admin);
        await StoreAsync(ShipDirectorySettings.Section, json);

        // Whether that's allowed or refused: these settings stay, for the backup.
        await Record.ExceptionAsync(() => HeldMappings.AllowAsync(_app.Scopes, admin.User, held, Confirmed.Passed, Ct));
        await using var scope = _app.App.Services.CreateAsyncScope();
        await Record.ExceptionAsync(() => AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => ShipSwitch.TurnOffAsync(
            scope.ServiceProvider, admin.User, _app.Time, null, new HashSet<int>(), null, Ct), Ct));

        Assert.Equal(json, await RowAsync(ShipDirectorySettings.Section));
    }

    [Fact]
    public async Task Turning_single_sign_on_on_with_a_provider_doesnt_write_over_shared_settings_that_cant_be_read()
    {
        var admin = await SignInAsync();
        await StoreAsync(OidcSettings.Section, "{");

        var refused = await OidcAdminActions.SaveProviderAsync(_app.Scopes, admin.User, OidcPresets.Ship, new() { DiscoveryUrl = FakeShip.Origin + "/.well-known/openid-configuration", ClientId = "homeport" },
            "secret", Confirmed.Passed, Ct, turnOn: true);

        Assert.Equal(AdminWrite.Damaged.Message, refused);
        Assert.Equal("{", await RowAsync(OidcSettings.Section));
        Assert.Null(await RowAsync(ShipSection));
    }

    [Fact]
    public async Task Shared_mappings_that_would_wait_too_dont_write_over_a_provider_that_cant_be_read()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await CanSignInAsync(admin);
        var json = await DamageProviderAsync();
        var shared = (await ConfigAsync()).Global;
        shared.GroupMappings = new(shared.GroupMappings!) { ["/Crew"] = GroupLevels.User };

        var refused = await OidcAdminActions.SaveGlobalAsync(_app.Scopes, admin.User, shared, Confirmed.Passed, Ct);

        Assert.Equal(AdminWrite.Damaged.Message, refused);
        Assert.Equal(json, await RowAsync(ShipSection));
    }
}
