using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Tests.Oidc;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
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
    };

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

    /// <summary>The provider with a field of somebody's that can't be read, and its held-back mapping still there.</summary>
    private async Task<string> DamageProviderAsync(string field = "scopes")
    {
        var row = JsonNode.Parse((await RowAsync(ShipSection))!)!.AsObject();
        row[field] = 5;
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
        await _app.WithDbAsync(db => db.Users.Where(u => u.Id == admin.User.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, LocalPasswords.Hash(new User { Username = "x" }, "Correct-horse-1")), Ct));
        var address = (await ProviderAsync()).DiscoveryUrl;
        await DamageProviderAsync(lost);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups!);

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
        Assert.Equal(yes ? [] : ["Crew"], saved.HeldGroups!);
        Assert.Contains(await _app.WithDbAsync(db => db.AuditLog.AsNoTracking().ToListAsync(Ct)), a => a.Action == SettingsRepair.Action);
    }

    [Fact]
    public async Task When_what_waits_cant_be_read_the_provider_is_off_and_turning_it_on_asks()
    {
        await ConnectedWithLeftoversAsync();
        await DamageProviderAsync("heldGroups");

        var (loaded, _) = await OidcAdminActions.SavedProviderAsync(_app.Scopes, OidcPresets.Ship, Ct);
        Assert.False((await ProviderAsync()).Enabled);
        Assert.False(loaded.Enabled);

        var form = FormSnapshot.Copy(loaded);
        form.Enabled = true;
        var question = await OidcAdminRights.QuestionAsync(_app.Scopes,
            now => now.With(OidcPresets.Ship, OidcAdminRights.AsSaved(OidcPresets.Find(OidcPresets.Ship)!, loaded, form, now.Global, loaded)), Ct);

        Assert.Contains("\"Crew\"", question?.Text, StringComparison.Ordinal);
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
        var json = await DamageProviderAsync();
        var shared = (await ConfigAsync()).Global;
        shared.GroupMappings = new(shared.GroupMappings!) { ["/Crew"] = GroupLevels.User };

        var refused = await OidcAdminActions.SaveGlobalAsync(_app.Scopes, admin.User, shared, Confirmed.Passed, Ct);

        // Its own mappings may be used instead of these, and then nothing of it changes.
        Assert.Equal(json, await RowAsync(ShipSection));
        Assert.True(refused is null || refused == AdminWrite.Damaged.Message, refused);
    }
}
