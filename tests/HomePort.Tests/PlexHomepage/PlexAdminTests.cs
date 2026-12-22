using HomePort.Data;
using HomePort.Integrations.Plex;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Plex;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PlexHomepage;

public sealed class PlexAdminTests : IDisposable
{
    private readonly PlexTestApp _app = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _app.Dispose();

    /// <summary>A signed-in caller as an open admin page knows them (with their session).</summary>
    private async Task<CurrentUser> CallerAsync(string name, int groupId)
    {
        var user = await _app.Factory.AddUserAsync(name, groupId);
        (await _app.Factory.SignedInClientAsync(user)).Dispose();
        var session = await _app.Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task<PlexSettings> StoredAsync() => InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<PlexSettings>(PlexSettings.Section, Cancel));

    private Task<string?> SecretAsync(string name) => InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(name, Cancel));

    private static PlexForm Form(PlexSettings settings, string? token = SecretStore.Masked, string? machineId = FakePlex.MachineId) => new(settings, token, machineId);

    [Fact]
    public async Task Co_admins_change_the_blocks_but_not_where_the_token_goes_or_whose_names_show()
    {
        await _app.SetUpAsync();
        var coAdmin = await CallerAsync("plex-admin-co", GroupLevels.CoAdmin);
        var form = await StoredAsync();
        form.Url = "http://attacker.example";
        form.TabUrl = "https://phish.example";
        form.DisableCertCheck = true;
        form.ShowStreamNames = true;
        form.Recent = false;
        form.StreamsExclude = " 4, 5 ,4";

        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, coAdmin, Form(form, token: "stolen", machineId: "other"), Cancel)));

        var stored = await StoredAsync();
        Assert.Equal("http://plex.test:32400", stored.Url);
        Assert.Equal(string.Empty, stored.TabUrl);
        Assert.False(stored.DisableCertCheck);
        Assert.False(stored.ShowStreamNames);
        Assert.False(stored.Recent);
        Assert.Equal("4,5", stored.StreamsExclude);
        Assert.Equal(FakePlex.Token, await SecretAsync(PlexSettings.TokenSecret));
        Assert.Equal(FakePlex.MachineId, await SecretAsync(PlexSettings.MachineIdSecret));
        var audit = Assert.Single(await _app.Factory.AuditAsync("homepage.plex.update"));
        Assert.Equal("Plex settings: streamsExclude, recent", audit.Detail);
    }

    [Fact]
    public async Task Admins_change_the_server_and_secrets_and_a_masked_token_is_kept()
    {
        await _app.SetUpAsync(settings => settings.SearchExclude = "3");
        var admin = await CallerAsync("plex-admin", GroupLevels.Admin);
        var form = await StoredAsync();
        form.Url = "https://plex.example:32400/";
        form.TabUrl = "https://plex.example";
        form.TabName = "Plex";

        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form), Cancel)));
        var stored = await StoredAsync();
        Assert.Equal("https://plex.example:32400/", stored.Url);
        Assert.Equal("Plex", stored.TabName);
        Assert.Equal("3", stored.SearchExclude);
        Assert.Equal(FakePlex.Token, await SecretAsync(PlexSettings.TokenSecret));

        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form, token: "new-synthetic-token"), Cancel)));
        Assert.Equal("new-synthetic-token", await SecretAsync(PlexSettings.TokenSecret));
        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form, token: string.Empty, machineId: string.Empty), Cancel)));
        Assert.Null(await SecretAsync(PlexSettings.TokenSecret));
        Assert.Null(await SecretAsync(PlexSettings.MachineIdSecret));

        var audits = await _app.Factory.AuditAsync("homepage.plex.update");
        Assert.Contains(audits, a => a.Detail == "Plex settings: url, tabUrl, tabName");
        Assert.Contains(audits, a => a.Detail == "Plex settings: token");
        Assert.DoesNotContain(audits, a => a.Detail?.Contains("synthetic", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Saving_what_was_read_changes_nothing_and_bad_values_are_refused()
    {
        await _app.SetUpAsync();
        var admin = await CallerAsync("plex-admin-roundtrip", GroupLevels.Admin);
        var before = await _app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == PlexSettings.Section).Select(s => s.Json).SingleAsync(Cancel));

        Assert.Null(await InScopeAsync(async s => await PlexAdmin.SaveAsync(s, admin, Form(await StoredAsync()), Cancel)));
        Assert.Equal(before, await _app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == PlexSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
        Assert.Equal("Plex settings: no changes", Assert.Single(await _app.Factory.AuditAsync("homepage.plex.update")).Detail);

        async Task<string?> RefusedAsync(Action<PlexSettings> change, string? machineId = FakePlex.MachineId)
        {
            var form = await StoredAsync();
            change(form);
            return (await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form, machineId: machineId), Cancel)))?.Message;
        }

        Assert.Equal("homepagePlexStreamsExclude is invalid", await RefusedAsync(s => s.StreamsExclude = "1,movies"));
        Assert.Equal("plexURL is invalid", await RefusedAsync(s => s.Url = "ftp://plex.lan"));
        Assert.Equal("plexTabURL is invalid", await RefusedAsync(s => s.TabUrl = "javascript:alert(1)"));
        Assert.Equal("homepageStreamRefresh is invalid", await RefusedAsync(s => s.StreamRefreshMs = 100));
        Assert.Equal("Group is invalid", await RefusedAsync(s => s.RecentGroupId = 77));
        Assert.Equal("plexID is invalid", await RefusedAsync(_ => { }, machineId: "a/b"));
        Assert.Equal("http://plex.test:32400", (await StoredAsync()).Url);
    }

    [Fact]
    public async Task Admins_switch_the_search_box_on_for_a_group_and_co_admins_cant()
    {
        await _app.SetUpAsync();
        var admin = await CallerAsync("plex-search-admin", GroupLevels.Admin);
        var coAdmin = await CallerAsync("plex-search-co", GroupLevels.CoAdmin);
        var form = await StoredAsync();

        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, coAdmin, Form(form) with { Search = new PlexSearch(true, GroupLevels.User) }, Cancel)));
        Assert.Equal((false, 1), await InScopeAsync(s => PlexEndpoints.ReadMediaSearchAsync(s.GetRequiredService<HomePortDb>(), Cancel)));

        // Organizr's keys, where the search route and /api/v2/launch read them; Plex becomes the search server.
        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form) with { Search = new PlexSearch(true, GroupLevels.User) }, Cancel)));
        Assert.Equal((true, GroupLevels.User), await InScopeAsync(s => PlexEndpoints.ReadMediaSearchAsync(s.GetRequiredService<HomePortDb>(), Cancel)));
        var bag = await _app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == HomePort.Import.SettingsMap.UnmappedSection).Select(s => s.Json).SingleAsync(Cancel));
        Assert.Contains("\"mediaSearchType\":\"plex\"", bag, StringComparison.Ordinal);
        Assert.Contains(await _app.Factory.AuditAsync("homepage.plex.update"), a => a.Detail == "Plex settings: search");

        Assert.Equal("Group is invalid", (await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form) with { Search = new PlexSearch(true, 77) }, Cancel)))?.Message);
        Assert.Null(await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form) with { Search = new PlexSearch(false, GroupLevels.User) }, Cancel)));
        Assert.False((await InScopeAsync(s => PlexEndpoints.ReadMediaSearchAsync(s.GetRequiredService<HomePortDb>(), Cancel))).On);
    }

    [Fact]
    public async Task A_caller_whose_session_ended_cant_save()
    {
        await _app.SetUpAsync();
        var admin = await CallerAsync("plex-admin-gone", GroupLevels.Admin);
        await _app.Factory.UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        var form = await StoredAsync();
        form.Url = "http://other.lan";

        Assert.Equal(401, (await InScopeAsync(s => PlexAdmin.SaveAsync(s, admin, Form(form), Cancel)))?.Status);
        Assert.Equal("http://plex.test:32400", (await StoredAsync()).Url);
    }

    [Fact]
    public async Task Only_admins_test_the_connection_which_fetches_the_machine_id_and_libraries()
    {
        await _app.SetUpAsync();
        var admin = await CallerAsync("plex-test-admin", GroupLevels.Admin);
        var coAdmin = await CallerAsync("plex-test-co", GroupLevels.CoAdmin);
        var typed = await StoredAsync();

        var (refused, refusal) = await InScopeAsync(s => PlexAdmin.TestAsync(s, coAdmin, typed, SecretStore.Masked, Cancel));
        Assert.Null(refused);
        Assert.Equal("Only admins can test the connection.", refusal);
        Assert.Empty(_app.Fake.Requests);

        var (result, error) = await InScopeAsync(s => PlexAdmin.TestAsync(s, admin, typed, SecretStore.Masked, Cancel));
        Assert.Null(error);
        Assert.Equal(FakePlex.MachineId, result!.MachineId);
        Assert.Equal(["Films", "Series", "Home videos"], result.Sections.Select(section => section.Title));

        var (_, wrongToken) = await InScopeAsync(s => PlexAdmin.TestAsync(s, admin, typed, "not-the-token", Cancel));
        Assert.Equal("Plex refused the token.", wrongToken);

        var (sections, _) = await InScopeAsync(s => PlexAdmin.LoadSectionsAsync(s, coAdmin, Cancel));
        Assert.Equal(3, sections!.Sections.Count);

        _app.Fake.Junk = true;
        var (_, unreadable) = await InScopeAsync(s => PlexAdmin.TestAsync(s, admin, typed, SecretStore.Masked, Cancel));
        Assert.Equal("Couldn't connect to Plex. Check the URL and the certificate options.", unreadable);
    }

    [Fact]
    public async Task The_compat_test_route_runs_the_pages_test_with_the_saved_server_for_co_admins()
    {
        using var coAdmin = await _app.ClientAsync("plex-compat-co", GroupLevels.CoAdmin);
        using var user = await _app.ClientAsync("plex-compat-user", GroupLevels.User);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/plex", new { })).AssertError(System.Net.HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup");

        await _app.SetUpAsync();
        (await CompatCalls.PostAsync(user, "/api/v2/test/plex", new { })).AssertError(System.Net.HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Empty(_app.Fake.Requests);

        // A URL in the body changes nothing: only the saved server gets the token.
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/plex", new { plexURL = "http://attacker.example" })).AssertSuccess("API Connection succeeded");
        Assert.Contains(_app.Fake.Requests, r => r.PathAndQuery == "/identity" && r.Token == FakePlex.Token);

        await using (var scope = _app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().ApplyAsync(PlexSettings.TokenSecret, "rotated-synthetic-token", Cancel);
        }

        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/plex", new { })).AssertError(System.Net.HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup correctly");

        _app.Fake.Unreachable = true;
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/plex", new { })).AssertError(System.Net.HttpStatusCode.InternalServerError, "Plex connection error");
    }

    [Fact]
    public async Task The_settings_page_is_for_co_admins_in_the_homepage_menu_and_never_shows_the_token()
    {
        await _app.SetUpAsync();
        using var coAdmin = await _app.ClientAsync("plex-page-co", GroupLevels.CoAdmin);
        using var user = await _app.ClientAsync("plex-page-user", GroupLevels.User);

        using var allowed = await coAdmin.GetAsync(new Uri(PlexWidget.SettingsPagePath, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(PlexWidget.SettingsPagePath, UriKind.Relative), Cancel);

        Assert.Equal(System.Net.HttpStatusCode.OK, allowed.StatusCode);
        Assert.DoesNotContain(FakePlex.Token, await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == PlexWidget.SettingsPagePath).Group);
    }
}
