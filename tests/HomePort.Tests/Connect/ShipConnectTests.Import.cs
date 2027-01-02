using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Ship;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;
using HomePort.Web.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Connect;

/// <summary>An import from Organizr after a connect, and how a connect is undone by hand.</summary>
public sealed partial class ShipConnectTests
{
    /// <summary>Organizr's config with one more key.</summary>
    private static OrganizrFixture OrganizrWith(string key, string mappings)
    {
        var organizr = new OrganizrFixture();
        File.WriteAllText(organizr.ConfigPath, File.ReadAllText(organizr.ConfigPath).Replace("return [", $"return [\n'{key}' => '{mappings}',", StringComparison.Ordinal));
        return organizr;
    }

    private async Task SingleSignOnAsync(bool on)
    {
        await using var scope = _app.App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var shared = await store.GetAsync<OidcSettings>(OidcSettings.Section, Ct);
        shared.Enabled = on;
        await store.SaveAsync(OidcSettings.Section, shared, Ct);
    }

    /// <summary>The import as the page or the command line does it, and everything it said.</summary>
    private async Task<(bool Applied, string Text)> ImportAsync(Admin admin, OrganizrFixture organizr, string from, bool apply = true)
    {
        var dataPath = _app.App.Services.GetRequiredService<HomePortOptions>().ResolvedDataPath;
        if (from == "command")
        {
            using var output = new StringWriter();
            var code = await ImportCli.RunAsync(new(organizr.DatabasePath, organizr.ConfigPath, apply, new ImportOptions()), _app.App.Services, dataPath, output);
            return (apply && code == 0, output.ToString());
        }

        Confirmed.Again(_app.App.Services, admin.User);
        var options = new ImportOptions { ActorUserId = admin.User.Id, ActorUsername = admin.User.Username };
        var (report, error, refused) = await ImportRunner.ApplyAsync(_app.Scopes, admin.User, TimeProvider.System, null, organizr.DatabasePath, organizr.ConfigPath, dataPath, options, Ct);
        Assert.Null(refused);
        return (report?.Applied == true && error is null, error ?? report!.ToText());
    }

    private async Task<int> HeldBackNotedAsync() =>
        await _app.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == OidcAdminActions.AdminGroupsAction && a.Detail!.Contains("/Crew"), Ct));

    [Theory]
    [InlineData("page")]
    [InlineData("command")]
    public async Task An_import_with_single_sign_on_off_holds_another_way_to_write_what_waits(string from)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await ChangeAsync(p => p.GroupMappings = null);
        await SingleSignOnAsync(false);
        using var organizr = OrganizrWith("oidcGroupMappings", """{"/Crew":0,"family":3}""");

        var (applied, text) = await ImportAsync(admin, organizr, from);

        Assert.True(applied, text);
        Assert.Contains("held back for SHIP: \"/Crew\"", text, StringComparison.Ordinal);
        Assert.Contains("Admin > Single sign-on > SHIP", text, StringComparison.Ordinal);
        await SingleSignOnAsync(true);
        var (provider, shared) = (await ProviderAsync(), (await ConfigAsync()).Global);
        Assert.Equal(GroupLevels.Admin, provider.MappingTable(shared)["/Crew"]);
        Assert.True(provider.Holds("/Crew"));
        Assert.True(provider.Holds("Crew"));
        Assert.False(provider.Holds("family"));
        Assert.Equal(1, await HeldBackNotedAsync());

        // Once more changes nothing about it.
        await SingleSignOnAsync(false);
        (applied, text) = await ImportAsync(admin, organizr, from);
        Assert.True(applied, text);
        Assert.Equal(["Crew", "/Crew"], (await ProviderAsync()).HeldGroups);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("command")]
    public async Task An_import_holds_a_providers_own_mappings_too(string from)
    {
        var admin = await ConnectedWithLeftoversAsync();
        await StoreAsync("oidc.entra", """{"enabled":false,"name":"Example","groupMappings":{"Crew":0},"heldGroups":["Crew"]}""");
        await ChangeAsync(p => p.GroupMappings = new() { ["Crew"] = GroupLevels.Admin });
        await SingleSignOnAsync(false);
        using var organizr = OrganizrWith("oidcEntraGroupMappings", """{"/Crew":0}""");

        var (applied, text) = await ImportAsync(admin, organizr, from);

        Assert.True(applied, text);
        Assert.Contains("held back for Microsoft: \"/Crew\"", text, StringComparison.Ordinal);
        Assert.Equal(["Crew", "/Crew"], (await ConfigAsync()).GetProvider("entra").HeldGroups);
        // SHIP has its own, and they didn't change.
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups);
    }

    [Fact]
    public async Task A_dry_run_says_what_it_would_hold_back_and_holds_nothing()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await SingleSignOnAsync(false);
        using var organizr = OrganizrWith("oidcGroupMappings", """{"/Crew":0}""");

        var (_, text) = await ImportAsync(admin, organizr, "command", apply: false);

        Assert.Contains("held back for SHIP: \"/Crew\"", text, StringComparison.Ordinal);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups);
        Assert.Equal(0, await HeldBackNotedAsync());
    }

    [Fact]
    public async Task An_import_stops_when_what_would_have_to_wait_cant_be_saved()
    {
        var admin = await ConnectedWithLeftoversAsync();
        await SingleSignOnAsync(false);
        await DamageProviderAsync("scopes", "5");
        var before = await RowAsync(OidcSettings.Section);
        using var organizr = OrganizrWith("oidcGroupMappings", """{"/Crew":0}""");

        var (applied, text) = await ImportAsync(admin, organizr, "page");

        Assert.False(applied);
        Assert.Contains("can't read the sign-in settings of SHIP", text, StringComparison.Ordinal);
        Assert.Equal(before, await RowAsync(OidcSettings.Section));
    }

    [Theory]
    [InlineData(ShipSettings.Section, "{", "SHIP's homepage card")]
    [InlineData(DockApps.Section, "{", "which apps are docked")]
    [InlineData(DockApps.Section, "[[[]]]", "which apps are docked")]
    public async Task Letting_a_mapping_count_says_what_it_cant_read(string section, string json, string says)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var seen = await HeldAsync(admin);
        Assert.NotNull(seen.People);
        var good = await RowAsync(section);
        await StoreAsync(section, json);

        var held = await HeldAsync(admin);
        Assert.Null(held.People);
        Assert.Contains(says, held.Unknown, StringComparison.Ordinal);
        Assert.Contains(says, (await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct))?.Message, StringComparison.Ordinal);
        Assert.Equal(["Crew"], (await ProviderAsync()).HeldGroups);

        await StoreAsync(section, good);
        Assert.Null(await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct));
        Assert.Empty((await ProviderAsync()).HeldGroups);
    }

    [Theory]
    [InlineData(DockApps.Section)]
    [InlineData(ShipSettings.Section)]
    public async Task What_gets_unreadable_right_before_the_save_lets_nothing_go(string section)
    {
        var admin = await ConnectedWithLeftoversAsync();
        var seen = await HeldAsync(admin);
        _app.Writes.Before = async () =>
        {
            _app.Writes.Before = null;
            await StoreAsync(section, "{");
        };

        // The list was read just before, so it still stands; whatever comes of it is said, not thrown.
        var error = await HeldMappings.AllowAsync(_app.Scopes, admin.User, seen, Confirmed.Passed, Ct);

        Assert.Equal(error is not null, (await ProviderAsync()).Holds("Crew"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Taking_away_what_waits_asks_on_the_shared_page_and_the_providers(bool own)
    {
        var admin = await ConnectedWithLeftoversAsync();
        Dictionary<string, int> both = new() { ["Crew"] = GroupLevels.Admin, ["Owners"] = GroupLevels.Admin }, one = new() { ["Owners"] = GroupLevels.Admin };
        var shared = FormSnapshot.Copy((await ConfigAsync()).Global);
        shared.GroupMappings = both;
        await StoreAsync(OidcSettings.Section, System.Text.Json.JsonSerializer.Serialize(shared, System.Text.Json.JsonSerializerOptions.Web));
        await ChangeAsync(p => p.GroupMappings = own ? both : null);

        string? error;
        if (own)
        {
            var form = FormSnapshot.Copy(await ProviderAsync());
            form.GroupMappings = one;
            Assert.NotNull(await AskAsync(form));
            error = await SaveFormAsync(admin, form, null);
        }
        else
        {
            shared.GroupMappings = one;
            Assert.NotNull(await OidcAdminRights.QuestionAsync(_app.Scopes, now => OidcAdminRights.WithShared(now, shared), Ct));
            error = await OidcAdminActions.SaveGlobalAsync(_app.Scopes, admin.User, shared, null, Confirmed.Passed, Ct);
        }

        Assert.Equal(OidcAdminActions.HeldChanged, error);
        var config = await ConfigAsync();
        Assert.True(config.GetProvider(OidcPresets.Ship).MappingTable(config.Global).ContainsKey("Crew"));
        Assert.True(config.GetProvider(OidcPresets.Ship).Holds("Crew"));
    }

    [Fact]
    public async Task The_page_says_how_to_undo_what_there_is()
    {
        var admin = await SignInAsync();
        var attempt = await FinishAsync(admin, _ship.Allow(await StartAsync(admin)));

        Assert.Equal(new ConnectUndo(false, "SHIP", attempt.TabName), await Connect.UndoAsync(attempt));
        var html = await PageAsync(admin, attempt, (_, _) => Task.CompletedTask);
        Assert.Contains("data-hp-connect-undo", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/oidc/ship/local-account\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/oidc/ship\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/tabs\"", html, StringComparison.Ordinal);
        Assert.Contains("SHIP keeps its side", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Stop following SHIP", html, StringComparison.Ordinal);

        await using (var scope = _app.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(ShipDirectorySettings.Section, new ShipDirectorySettings { On = true, Issuer = FakeShip.Origin }, Ct);
        }

        Assert.Contains("Stop following SHIP", await PageAsync(admin, attempt, (_, _) => Task.CompletedTask), StringComparison.Ordinal);

        // What's undone isn't listed any more, and what can't be read isn't either.
        await ChangeAsync(p => p.Enabled = false);
        await StoreAsync(DockApps.Section, "{");
        await StoreAsync(ShipDirectorySettings.Section, "{");
        Assert.False((await Connect.UndoAsync(attempt)).Any);
    }

    [Fact]
    public async Task With_only_the_tab_there_is_only_the_tab_to_undo()
    {
        var admin = await SignInAsync();
        var attempt = await HalfDoneAsync(admin);

        var html = await PageAsync(admin, attempt, (_, _) => Task.CompletedTask);

        Assert.Equal(new ConnectUndo(false, null, attempt.TabName), await Connect.UndoAsync(attempt));
        Assert.Contains("Remove SHIP's tab", System.Net.WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotContain("local-account", html, StringComparison.Ordinal);
    }
}
