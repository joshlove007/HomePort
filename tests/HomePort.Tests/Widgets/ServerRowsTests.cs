using HomePort.Data;
using HomePort.Integrations.Arr;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.Pihole;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.CouchPotato;
using HomePort.Web.Homepage.Widgets.HealthChecks;
using HomePort.Web.Homepage.Widgets.Pihole;
using HomePort.Web.Homepage.Widgets.Upcoming;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Widgets;

/// <summary>A widget's servers one row at a time: what the rows make of the stored lists, and which stored keys a save keeps.</summary>
public sealed class ServerRowsTests
{
    private const string Mask = SecretStore.Masked;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("http://a.test", Mask, 1)]
    [InlineData("http://a.test, http://b.test/", Mask, 2)]
    [InlineData(",http://b.test", Mask, 1)]
    [InlineData("http://a.test,,http://c.test,", Mask, 2)]
    [InlineData("http://a.test,http://b.test", "", 2)]
    [InlineData("", "", 1)]
    [InlineData("", Mask, 1)]
    [InlineData(null, null, 1)]
    public void Rows_nobody_changed_give_back_what_was_stored(string? urls, string? keys, int rows)
    {
        var list = new ServerList(urls, keys);
        Assert.Equal(rows, list.Rows.Count);

        // A new empty row isn't a server yet, and a change taken back is none.
        list.Rows.Add(new ServerList.Row());
        var before = list.Rows[0].Url;
        list.SetUrl(list.Rows[0], "http://other.test");
        list.SetUrl(list.Rows[0], before);

        Assert.Equal((urls ?? string.Empty, keys ?? string.Empty), (list.Urls, list.Keys));
    }

    [Fact]
    public void Adding_changing_and_removing_a_row_keeps_the_other_keys_with_their_servers()
    {
        var list = new ServerList("http://a.test,http://b.test", Mask, "v1");
        var added = new ServerList.Row();
        list.Rows.Add(added);
        list.SetUrl(added, "http://c.test");
        added.Key = "keyc";
        Assert.Equal(("http://a.test,http://b.test,http://c.test", $"{Mask}@0.v1,{Mask}@1.v1,keyc"), (list.Urls, list.Keys));

        list.Rows.RemoveAt(0);
        Assert.Equal(("http://b.test,http://c.test", $"{Mask}@1.v1,keyc"), (list.Urls, list.Keys));

        list.Rows[0].Key = string.Empty;
        added.Key = string.Empty;
        Assert.Equal(string.Empty, list.Keys);
    }

    [Fact]
    public void A_pasted_list_becomes_a_row_each()
    {
        var list = new ServerList(null, null);
        list.SetUrl(list.Rows[0], "http://a.test, http://b.test");
        Assert.Equal(["http://a.test", "http://b.test"], list.Rows.Select(row => row.Url));
        list.SetUrl(list.Rows[1], "http://b.test,");
        Assert.Equal("http://a.test,http://b.test", list.Urls);
    }

    [Fact]
    public void A_cleared_address_alone_leaves_the_stored_key_alone()
    {
        var list = new ServerList("http://a.test", Mask);
        list.SetUrl(list.Rows[0], " ");
        Assert.Equal(Mask, list.Keys);
    }

    [Theory]
    [InlineData("sonarr")]
    [InlineData("couchpotato")]
    [InlineData("healthchecks")]
    [InlineData("pihole")]
    public async Task A_save_keeps_each_stored_key_for_its_own_server_only(string widget)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var secret = SecretOf(widget);
        const string A = "http://a.test", B = "http://b.test", C = "http://c.test";
        Assert.Null(await SaveAsync($"{A},{B}", "keya1234,keyb1234"));

        // Added at the end, then the first removed: the others' keys stay with them.
        Assert.Null(await SaveAsync($"{A},{B},{C}", $"{Mask}@0,{Mask}@1,keyc1234"));
        Assert.Equal("keya1234,keyb1234,keyc1234", await StoredAsync());
        Assert.Null(await SaveAsync($"{C}/,{B}", $"{Mask}@2,{Mask}@1"));
        Assert.Equal("keyc1234,keyb1234", await StoredAsync());

        // Another address, another server's key, a place that isn't there, a weaker check: typed again or nothing.
        Assert.NotNull(await SaveAsync($"{C},http://elsewhere.test", $"{Mask}@0,{Mask}@1"));
        Assert.NotNull(await SaveAsync($"{C},{B}", $"{Mask}@1,{Mask}@0"));
        Assert.NotNull(await SaveAsync($"{C},{B}", $"{Mask}@0,{Mask}@7"));
        Assert.NotNull(await SaveAsync($"{C},{B},{A}", $"{Mask}@0,{Mask}@1"));
        Assert.NotNull(await SaveAsync($"{C},{B},{A}", $"{Mask}@0,{Mask}@1,keya1234", noCheck: true));
        Assert.Equal("keyc1234,keyb1234", await StoredAsync());

        Assert.Null(await SaveAsync(B, $"{Mask}@1"));
        Assert.Equal("keyb1234", await StoredAsync());

        Task<string?> StoredAsync() => InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(secret, Cancel));

        // "{Mask}@1" in a call gets the version that's stored now, as on a page just opened.
        async Task<AdminError?> SaveAsync(string urls, string keys, bool noCheck = false) =>
            await SaveWidgetAsync(factory, admin, widget, urls, await WithVersionAsync(factory, secret, keys), noCheck);
    }

    [Fact]
    public async Task A_pihole_password_with_a_comma_isnt_split_over_two_servers()
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        Task<AdminError?> SaveAsync(string urls, string passwords) => InScopeAsync(factory, s =>
            PiholeAdmin.SaveAsync(s, admin, new PiholeForm(new PiholeSettings { Url = urls }, passwords), Cancel));

        Assert.Null(await SaveAsync("http://a.test", "one,two"));
        var kept = await WithVersionAsync(factory, PiholeSettings.TokenSecret, $"{Mask}@0,three");
        Assert.Equal(ServerKeys.NoComma, (await SaveAsync("http://a.test,http://b.test", kept))?.Message);
        Assert.Equal("one,two", await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, Cancel)));
    }

    [Theory]
    [InlineData("sonarr")]
    [InlineData("couchpotato")]
    [InlineData("healthchecks")]
    [InlineData("pihole")]
    public async Task Lists_that_no_longer_pair_are_refused_with_the_reason(string widget)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var secret = SecretOf(widget);
        const string A = "http://a.test", B = "http://b.test";
        Assert.Null(await SaveWidgetAsync(factory, admin, widget, $"{A},{B}", "keya1234,keyb1234"));

        // A comma in a typed key, with the other one typed or kept.
        Assert.Equal(ServerKeys.NoComma, (await SaveWidgetAsync(factory, admin, widget, $"{A},{B}", "one12345,two12345,keyb1234"))?.Message);
        var kept = await WithVersionAsync(factory, secret, $"one12345,two12345,{Mask}@1");
        Assert.Equal(ServerKeys.NoComma, (await SaveWidgetAsync(factory, admin, widget, $"{A},{B}", kept))?.Message);
        Assert.Equal((false, ServerKeys.NoComma), await TestWidgetAsync(factory, admin, widget, $"{A},{B}", kept));

        // A key typed for a server without a URL.
        var list = new ServerList($"{A},{B}", Mask, await VersionAsync(factory, secret));
        var row = new ServerList.Row();
        list.Rows.Add(row);
        Assert.Equal(Mask, list.Keys);
        row.Key = "keyc1234";
        Assert.True(list.MissesUrl(row));
        Assert.Equal(ServerKeys.MissingUrl, (await SaveWidgetAsync(factory, admin, widget, list.Urls, list.Keys))?.Message);
        Assert.Equal((false, ServerKeys.MissingUrl), await TestWidgetAsync(factory, admin, widget, list.Urls, list.Keys));

        Assert.Equal("keya1234,keyb1234", await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(secret, Cancel)));
    }

    [Theory]
    [InlineData("sonarr", "keya1234,,keyb1234,keyc1234", "keya1234,keyb1234,keyd1234")]
    [InlineData("couchpotato", "keya1234,,keyb1234,keyc1234", "keya1234,keyb1234,keyd1234")]
    [InlineData("healthchecks", "keya1234,keyb1234,keyc1234", "keya1234,keyb1234,keyd1234")]
    [InlineData("pihole", "keya1234,keyb1234,keyc1234", "keya1234,keyb1234,keyd1234")]
    public async Task A_gap_in_the_saved_urls_keeps_each_key_with_its_server(string widget, string before, string after)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var secret = SecretOf(widget);
        const string Same = "http://a.test";

        // As an import can leave it: the page itself doesn't write gaps.
        await InScopeAsync(factory, async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(SectionOf(widget), new Dictionary<string, string> { ["url"] = $"{Same},,{Same},{Same}" }, Cancel);
            await s.GetRequiredService<SecretStore>().SetAsync(secret, before, Cancel);
            return true;
        });

        var list = new ServerList($"{Same},,{Same},{Same}", Mask, await VersionAsync(factory, secret));
        list.Rows.RemoveAt(2);
        var added = new ServerList.Row { Url = Same, Key = "keyd1234" };
        list.Rows.Add(added);
        Assert.Null(await SaveWidgetAsync(factory, admin, widget, list.Urls, list.Keys));
        Assert.Equal(after, await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(secret, Cancel)));
    }

    [Theory]
    [InlineData("sonarr")]
    [InlineData("couchpotato")]
    [InlineData("healthchecks")]
    [InlineData("pihole")]
    public async Task An_old_page_doesnt_keep_the_keys_of_servers_changed_since(string widget)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        var secret = SecretOf(widget);
        const string Same = "http://a.test";
        Assert.Null(await SaveWidgetAsync(factory, admin, widget, $"{Same},{Same},{Same}", "keya1234,keyb1234,keyc1234"));
        var version = await VersionAsync(factory, secret);
        var (first, old) = (new ServerList($"{Same},{Same},{Same}", Mask, version), new ServerList($"{Same},{Same},{Same}", Mask, version));

        first.Rows.RemoveAt(0);
        Assert.Null(await SaveWidgetAsync(factory, admin, widget, first.Urls, first.Keys));
        old.Rows.RemoveAt(2);
        Assert.Equal(ServerKeys.ChangedElsewhere, (await SaveWidgetAsync(factory, admin, widget, old.Urls, old.Keys))?.Message);
        Assert.Equal((false, ServerKeys.ChangedElsewhere), await TestWidgetAsync(factory, admin, widget, old.Urls, old.Keys));
        Assert.Equal("keyb1234,keyc1234", await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(secret, Cancel)));
    }

    [Theory]
    [InlineData("a", "k", "k")]
    [InlineData("a,b", ",kb", "|kb")]
    [InlineData("a,b,c", "k1,,k3", "k1||k3")]
    [InlineData("a,,b", "k1,k2", "k1||k2")]
    [InlineData("a,,b", "k1,,k2", "k1||k2")]
    [InlineData("a,,b", "k1,k2,k3", null)]
    [InlineData("a,b", "k1", null)]
    [InlineData("a,b", "k1,k2,k3", null)]
    public void Healthchecks_keys_stay_at_their_own_place(string urls, string stored, string? expected) =>
        Assert.Equal(expected, HealthChecksAdmin.KeysAtPlaces(urls, stored) is { } keys ? string.Join('|', keys) : null);

    [Theory]
    // Removing B: A has no key, so there's none left.
    [InlineData("a,b", ",kb", 1, null, "")]
    // Removing A: B keeps its key.
    [InlineData("a,b", ",kb", 0, null, "kb")]
    // Typing the key that was missing.
    [InlineData("a,b", ",kb", null, "ka", "ka,kb")]
    [InlineData("a,b,c", "k1,,k3", 1, null, "k1,k3")]
    // One key more or less than there are servers: nobody can say whose is whose.
    [InlineData("a,b,c", "k1,k2", 2, null, null)]
    [InlineData("a,b", "k1,k2,k3", 1, null, null)]
    public async Task A_healthchecks_server_keeps_its_own_key(string servers, string stored, int? remove, string? typedForFirst, string? expected)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        // Nothing listens on these, so a test that gets as far as asking says it couldn't reach them.
        var urls = string.Join(',', servers.Split(',').Select(name => $"http://127.0.0.1:9/{name}"));
        await InScopeAsync(factory, async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(HealthChecksSettings.Section, new HealthChecksSettings { Url = urls }, Cancel);
            await s.GetRequiredService<SecretStore>().SetAsync(HealthChecksSettings.ApiKeySecret, stored, Cancel);
            return true;
        });
        var list = new ServerList(urls, Mask, await VersionAsync(factory, HealthChecksSettings.ApiKeySecret));
        if (remove is { } at)
        {
            list.Rows.RemoveAt(at);
        }

        if (typedForFirst is not null)
        {
            list.Rows[0].Key = typedForFirst;
        }

        var (ok, message) = await TestWidgetAsync(factory, admin, "healthchecks", list.Urls, list.Keys);
        Assert.False(ok);
        Assert.StartsWith(expected switch { null => HealthChecksAdmin.ReenterApiKey, "" => "Enter the checks URL and one API key", _ => "Healthchecks couldn't be reached" }, message, StringComparison.Ordinal);

        Assert.Equal(expected is null ? HealthChecksAdmin.ReenterApiKey : null, (await SaveWidgetAsync(factory, admin, "healthchecks", list.Urls, list.Keys))?.Message);
        Assert.Equal(expected ?? stored, await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(HealthChecksSettings.ApiKeySecret, Cancel)) ?? string.Empty);
    }

    [Theory]
    [InlineData("b.test", "newb")]
    [InlineData("c.test", "newc")]
    public async Task A_healthchecks_server_without_a_key_is_named_as_the_reason(string second, string key)
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        await InScopeAsync(factory, async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(HealthChecksSettings.Section, new HealthChecksSettings { Url = "http://a.test,http://b.test" }, Cancel);
            await s.GetRequiredService<SecretStore>().SetAsync(HealthChecksSettings.ApiKeySecret, ",kb", Cancel);
            return true;
        });
        var list = new ServerList("http://a.test,http://b.test", Mask, await VersionAsync(factory, HealthChecksSettings.ApiKeySecret));
        (list.Rows[1].Url, list.Rows[1].Key) = ($"http://{second}", key);

        const string Reason = "Enter an API key for each server, or remove the server.";
        Assert.Equal((false, Reason), await TestWidgetAsync(factory, admin, "healthchecks", list.Urls, list.Keys));
        Assert.Equal(Reason, (await SaveWidgetAsync(factory, admin, "healthchecks", list.Urls, list.Keys))?.Message);
        Assert.Equal(",kb", await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(HealthChecksSettings.ApiKeySecret, Cancel)));
    }

    [Fact]
    public async Task Clearing_one_of_several_healthchecks_keys_says_what_to_do()
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        Assert.Null(await SaveWidgetAsync(factory, admin, "healthchecks", "http://a.test,http://b.test", "keya1234,keyb1234"));
        var list = new ServerList("http://a.test,http://b.test", Mask, await VersionAsync(factory, HealthChecksSettings.ApiKeySecret));
        list.Rows[0].Key = string.Empty;
        Assert.Equal("Enter an API key for each server, or remove the server.", (await SaveWidgetAsync(factory, admin, "healthchecks", list.Urls, list.Keys))?.Message);
    }

    private static string SecretOf(string widget) => widget switch
    {
        "sonarr" => ArrApp.Sonarr.TokenSecret,
        "couchpotato" => CouchPotatoApp.Instance.TokenSecret,
        "healthchecks" => HealthChecksSettings.ApiKeySecret,
        _ => PiholeSettings.TokenSecret,
    };

    private static string SectionOf(string widget) => widget switch
    {
        "sonarr" => ArrApp.Sonarr.Section,
        "couchpotato" => CouchPotatoApp.Instance.Section,
        "healthchecks" => HealthChecksSettings.Section,
        _ => PiholeSettings.Section,
    };

    private static Task<string?> VersionAsync(HomePortFactory factory, string secret) =>
        InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().VersionAsync(secret, Cancel));

    private static async Task<string> WithVersionAsync(HomePortFactory factory, string secret, string keys)
    {
        var version = await VersionAsync(factory, secret);
        return string.Join(',', keys.Split(',').Select(key => key.StartsWith(Mask + "@", StringComparison.Ordinal) ? $"{key}.{version}" : key));
    }

    private static Task<AdminError?> SaveWidgetAsync(HomePortFactory factory, CurrentUser admin, string widget, string urls, string keys, bool noCheck = false) => widget switch
    {
        "sonarr" => InScopeAsync(factory, s => ArrAdmin.SaveAsync(s, admin, ArrApp.Sonarr, SonarrForm(urls, keys, noCheck), Cancel)),
        "couchpotato" => AdminPage.RunAsCallerAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), admin, TimeProvider.System,
            (s, caller) => KeyedAppAdmin.SaveAsync(s, caller, CouchPotatoApp.Instance, new KeyedAppForm(urls, keys, noCheck, false), Cancel)),
        "healthchecks" => InScopeAsync(factory, s => HealthChecksAdmin.SaveAsync(s.GetRequiredService<HomePortDb>(), s.GetRequiredService<SettingsStore>(), s.GetRequiredService<SecretStore>(),
            TimeProvider.System, admin, new HealthChecksSettings { Url = urls, DisableCertCheck = noCheck }, keys, Cancel)),
        _ => InScopeAsync(factory, s => PiholeAdmin.SaveAsync(s, admin, new PiholeForm(new PiholeSettings { Url = urls, DisableCertCheck = noCheck }, keys), Cancel)),
    };

    private static Task<(bool Ok, string Message)> TestWidgetAsync(HomePortFactory factory, CurrentUser admin, string widget, string urls, string keys) =>
        InScopeAsync(factory, s => widget switch
        {
            "sonarr" => ArrAdmin.TestAsync(s, admin, ArrApp.Sonarr, SonarrForm(urls, keys, false), Cancel),
            "couchpotato" => KeyedAppAdmin.TestAsync(s, admin, CouchPotatoApp.Instance, new KeyedAppForm(urls, keys, false, false), Cancel),
            "healthchecks" => HealthChecksAdmin.TestAsync(s, admin, new HealthChecksSettings { Url = urls }, keys, Cancel),
            _ => PiholeAdmin.TestAsync(s, admin, new PiholeForm(new PiholeSettings { Url = urls }, keys), Cancel),
        });

    private static ArrForm SonarrForm(string urls, string keys, bool noCheck) => new(urls, keys, noCheck, false, false, false, false, true, 7, 7);

    private static async Task<T> InScopeAsync<T>(HomePortFactory factory, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private static async Task<CurrentUser> CallerAsync(HomePortFactory factory, int groupId)
    {
        var user = await factory.AddUserAsync("rows-admin", groupId);
        using var client = await factory.SignedInClientAsync(user);
        var session = await factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session);
    }
}
