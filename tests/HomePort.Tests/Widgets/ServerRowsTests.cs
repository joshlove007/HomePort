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
        var list = new ServerList("http://a.test,http://b.test", Mask);
        var added = new ServerList.Row();
        list.Rows.Add(added);
        list.SetUrl(added, "http://c.test");
        added.Key = "keyc";
        Assert.Equal(("http://a.test,http://b.test,http://c.test", $"{Mask}@0,{Mask}@1,keyc"), (list.Urls, list.Keys));

        list.Rows.RemoveAt(0);
        Assert.Equal(("http://b.test,http://c.test", $"{Mask}@1,keyc"), (list.Urls, list.Keys));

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
        var secret = widget switch
        {
            "sonarr" => ArrApp.Sonarr.TokenSecret,
            "couchpotato" => CouchPotatoApp.Instance.TokenSecret,
            "healthchecks" => HealthChecksSettings.ApiKeySecret,
            _ => PiholeSettings.TokenSecret,
        };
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

        Task<AdminError?> SaveAsync(string urls, string keys, bool noCheck = false) => widget switch
        {
            "sonarr" => InScopeAsync(factory, s => ArrAdmin.SaveAsync(s, admin, ArrApp.Sonarr, new ArrForm(urls, keys, noCheck, false, false, false, false, true, 7, 7), Cancel)),
            "couchpotato" => AdminPage.RunAsCallerAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), admin, TimeProvider.System,
                (s, caller) => KeyedAppAdmin.SaveAsync(s, caller, CouchPotatoApp.Instance, new KeyedAppForm(urls, keys, noCheck, false), Cancel)),
            "healthchecks" => InScopeAsync(factory, s => HealthChecksAdmin.SaveAsync(s.GetRequiredService<HomePortDb>(), s.GetRequiredService<SettingsStore>(), s.GetRequiredService<SecretStore>(),
                TimeProvider.System, admin, new HealthChecksSettings { Url = urls, DisableCertCheck = noCheck }, keys, Cancel)),
            _ => InScopeAsync(factory, s => PiholeAdmin.SaveAsync(s, admin, new PiholeForm(new PiholeSettings { Url = urls, DisableCertCheck = noCheck }, keys), Cancel)),
        };
    }

    [Fact]
    public async Task A_pihole_password_with_a_comma_isnt_split_over_two_servers()
    {
        using var factory = new HomePortFactory();
        var admin = await CallerAsync(factory, GroupLevels.Admin);
        Task<AdminError?> SaveAsync(string urls, string passwords) => InScopeAsync(factory, s =>
            PiholeAdmin.SaveAsync(s, admin, new PiholeForm(new PiholeSettings { Url = urls }, passwords), Cancel));

        Assert.Null(await SaveAsync("http://a.test", "one,two"));
        Assert.Equal(PiholeAdmin.ReenterToken, (await SaveAsync("http://a.test,http://b.test", $"{Mask}@0,three"))?.Message);
        Assert.Equal("one,two", await InScopeAsync(factory, s => s.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, Cancel)));
    }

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
