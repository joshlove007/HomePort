using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Emby;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.MediaServer;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Emby;
using HomePort.Web.Homepage.Widgets.Jellyfin;
using HomePort.Web.Homepage.Widgets.MediaServer;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.MediaServer;

public sealed class MediaServerAdminTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A signed-in caller as an open admin page knows them (with their session).</summary>
    private static async Task<CurrentUser> CallerAsync(MediaTestApp app, string name, int groupId)
    {
        var user = await app.Factory.AddUserAsync(name, groupId);
        (await app.Factory.SignedInClientAsync(user)).Dispose();
        var session = await app.Factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private static async Task<T> InScopeAsync<T>(MediaTestApp app, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private static Task<EmbySettings> EmbyAsync(MediaTestApp app) =>
        InScopeAsync(app, s => s.GetRequiredService<SettingsStore>().GetAsync<EmbySettings>(EmbySettings.Section, Cancel));

    private static Task<string?> KeyAsync(MediaTestApp app) => InScopeAsync(app, s => s.GetRequiredService<SecretStore>().GetAsync(EmbySettings.ApiKeySecret, Cancel));

    private static Task<string?> SaveAsync(MediaTestApp app, CurrentUser caller, MediaServerWidgetSettings form, string? key = SecretStore.Masked) =>
        InScopeAsync(app, async s => (await MediaServerAdmin.SaveAsync(s, caller, MediaServerApps.Find(app.Type), form, key, Cancel))?.Message);

    [Fact]
    public async Task Co_admins_change_the_blocks_but_not_where_the_key_goes_or_whose_libraries_show()
    {
        using var app = new MediaTestApp(EmbyWidget.Type);
        await app.SetUpAsync();
        var coAdmin = await CallerAsync(app, "emby-co", GroupLevels.CoAdmin);
        var form = await EmbyAsync(app);
        form.Url = "http://attacker.example";
        form.DisableCertCheck = true;
        form.LibraryUser = "synthetic-admin";
        form.Link = "https://phish.example/{id}";
        form.Recent = false;
        form.StreamsGroupId = GroupLevels.PowerUser;

        Assert.Null(await SaveAsync(app, coAdmin, form, "stolen"));

        var stored = await EmbyAsync(app);
        Assert.Equal((MediaTestApp.EmbyUrl, false, "kid", string.Empty), (stored.Url, stored.DisableCertCheck, stored.LibraryUser, stored.Link));
        Assert.Equal((false, GroupLevels.PowerUser), (stored.Recent, stored.StreamsGroupId));
        Assert.Equal(FakeMediaServer.ApiKey, await KeyAsync(app));
        Assert.Equal("Emby settings: streamsGroupId, recent", Assert.Single(await app.Factory.AuditAsync("homepage.emby.update")).Detail);
    }

    [Fact]
    public async Task The_stored_key_only_follows_a_new_url_or_a_weaker_check_when_typed_again()
    {
        using var app = new MediaTestApp(EmbyWidget.Type);
        await app.SetUpAsync();
        var admin = await CallerAsync(app, "emby-admin", GroupLevels.Admin);

        var moved = await EmbyAsync(app);
        moved.Url = "https://elsewhere.example.test";
        Assert.Equal(MediaServerAdmin.ReenterKey, await SaveAsync(app, admin, moved));
        var weaker = await EmbyAsync(app);
        weaker.DisableCertCheck = true;
        Assert.Equal(MediaServerAdmin.ReenterKey, await SaveAsync(app, admin, weaker));
        Assert.Equal(MediaTestApp.EmbyUrl, (await EmbyAsync(app)).Url);

        // The same address written another way keeps it.
        var same = await EmbyAsync(app);
        same.Url = " http://emby.test:8096/ ";
        same.TabUrl = "https://emby.example.test";
        Assert.Null(await SaveAsync(app, admin, same));
        Assert.Equal(FakeMediaServer.ApiKey, await KeyAsync(app));

        moved = await EmbyAsync(app);
        moved.Url = "https://elsewhere.example.test";
        Assert.Null(await SaveAsync(app, admin, moved, "synthetic-retyped"));
        Assert.Equal(("https://elsewhere.example.test", "synthetic-retyped"), ((await EmbyAsync(app)).Url, await KeyAsync(app)));
        Assert.Null(await SaveAsync(app, admin, await EmbyAsync(app), string.Empty));
        Assert.Null(await KeyAsync(app));

        var audits = await app.Factory.AuditAsync("homepage.emby.update");
        Assert.Contains(audits, a => a.Detail == "Emby settings: url, apiKey");
        Assert.DoesNotContain(audits, a => a.Detail?.Contains("synthetic", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Saving_what_was_read_changes_nothing_and_bad_values_are_refused()
    {
        using var app = new MediaTestApp(EmbyWidget.Type);
        await app.SetUpAsync(settings => settings.Link = "http://hostname:port/emby/{id}");
        var admin = await CallerAsync(app, "emby-roundtrip", GroupLevels.Admin);
        var before = await app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == EmbySettings.Section).Select(s => s.Json).SingleAsync(Cancel));

        // An imported template that never worked doesn't block saving the page.
        Assert.Null(await SaveAsync(app, admin, await EmbyAsync(app)));
        Assert.Equal(before, await app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == EmbySettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
        Assert.Equal("Emby settings: no changes", Assert.Single(await app.Factory.AuditAsync("homepage.emby.update")).Detail);

        async Task<string?> RefusedAsync(Action<EmbySettings> change)
        {
            var form = await EmbyAsync(app);
            change(form);
            return await SaveAsync(app, admin, form);
        }

        Assert.Equal("embyURL is invalid", await RefusedAsync(s => s.Url = "ftp://emby.lan"));
        Assert.Equal("embyTabURL is invalid", await RefusedAsync(s => s.TabUrl = "javascript:alert(1)"));
        Assert.Equal("homepageEmbyLink is invalid", await RefusedAsync(s => s.Link = "javascript:alert({id})"));
        Assert.Equal("Group is invalid", await RefusedAsync(s => s.RecentGroupId = 77));
        Assert.Equal(MediaTestApp.EmbyUrl, (await EmbyAsync(app)).Url);
    }

    [Fact]
    public async Task Only_admins_test_emby_with_the_typed_connection_and_failures_are_fixed_messages()
    {
        using var app = new MediaTestApp(EmbyWidget.Type);
        await app.SetUpAsync();
        var admin = await CallerAsync(app, "emby-test-admin", GroupLevels.Admin);
        var coAdmin = await CallerAsync(app, "emby-test-co", GroupLevels.CoAdmin);
        var embyApp = MediaServerApps.Find(EmbyWidget.Type);
        Task<(bool Ok, string Message)> TestAsync(CurrentUser caller, MediaServerWidgetSettings typed, string? key = SecretStore.Masked) =>
            InScopeAsync(app, s => MediaServerAdmin.TestAsync(s, caller, embyApp, typed, key, Cancel));

        Assert.Equal((false, "Only admins can test the connection."), await TestAsync(coAdmin, await EmbyAsync(app)));
        Assert.Empty(app.Fake.Requests);

        Assert.Equal((true, "Connected to Synthetic Server (Emby 10.10.0). The homepage shows what Kid can see."), await TestAsync(admin, await EmbyAsync(app)));
        Assert.Equal((false, "Emby refused the API key."), await TestAsync(admin, await EmbyAsync(app), "not-the-key"));

        var unknown = await EmbyAsync(app);
        unknown.LibraryUser = "nobody";
        Assert.Equal((false, "Connected to Synthetic Server (Emby 10.10.0), but it has no enabled account with that name."), await TestAsync(admin, unknown));

        var moved = await EmbyAsync(app);
        moved.Url = "http://elsewhere.example.test";
        var requests = app.Fake.Requests.Count;
        Assert.Equal((false, MediaServerAdmin.ReenterKey), await TestAsync(admin, moved));
        Assert.Equal(requests, app.Fake.Requests.Count);

        app.Fake.Junk = true;
        Assert.Equal((false, "Couldn't connect to Emby. Check the URL and the certificate options."), await TestAsync(admin, await EmbyAsync(app)));
    }

    [Theory]
    [InlineData("jellyfin")]
    [InlineData("emby")]
    public async Task The_compat_test_route_runs_the_pages_test_with_the_saved_connection_for_co_admins(string type)
    {
        using var app = new MediaTestApp(type);
        var path = $"/api/v2/test/{type}";
        using var coAdmin = await app.ClientAsync("compat-co", GroupLevels.CoAdmin);
        using var user = await app.ClientAsync("compat-user", GroupLevels.User);
        await app.SetUpAsync(key: false);
        (await CompatCalls.PostAsync(coAdmin, path, new { })).AssertError(HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup");

        await app.SetKeyAsync(FakeMediaServer.ApiKey);
        (await CompatCalls.PostAsync(user, path, new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        Assert.Empty(app.Fake.Requests);
        (await CompatCalls.PostAsync(coAdmin, path, new { embyURL = "http://attacker.example", jellyfinURL = "http://attacker.example" }))
            .AssertSuccess("API Connection succeeded");
        Assert.All(app.Fake.Requests, r => Assert.Equal(FakeMediaServer.ApiKey, r.Key));

        await app.SetUpAsync(settings => settings.LibraryUser = "nobody");
        (await CompatCalls.PostAsync(coAdmin, path, new { }))
            .AssertError(HttpStatusCode.Conflict, $"Connected to Synthetic Server ({app.Title} 10.10.0), but it has no enabled account with that name.");

        await app.SetKeyAsync("not-the-key");
        (await CompatCalls.PostAsync(coAdmin, path, new { })).AssertError(HttpStatusCode.UnprocessableEntity, "URL and/or Token not setup correctly");

        app.Fake.Unreachable = true;
        (await CompatCalls.PostAsync(coAdmin, path, new { })).AssertError(HttpStatusCode.InternalServerError, $"{app.Title} connection error");
    }

    [Fact]
    public async Task Jellyfin_settings_use_the_single_sign_on_connection_and_never_touch_it()
    {
        using var app = new MediaTestApp(JellyfinWidget.Type);
        await app.SetUpAsync();
        var admin = await CallerAsync(app, "jf-admin", GroupLevels.Admin);
        var coAdmin = await CallerAsync(app, "jf-co", GroupLevels.CoAdmin);
        var jellyfin = MediaServerApps.Find(JellyfinWidget.Type);
        var sso = await app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == JellyfinSsoSettings.Section).Select(s => s.Json).SingleAsync(Cancel));
        var form = await InScopeAsync(app, s => s.GetRequiredService<SettingsStore>().GetAsync<JellyfinHomepageSettings>(JellyfinHomepageSettings.Section, Cancel));
        form.LibraryUser = string.Empty;
        form.TabUrl = "https://jellyfin.example.test";

        // Co-admins may test it: it only uses the saved connection.
        Assert.Equal((true, "Connected to Synthetic Server (Jellyfin 10.10.0). The homepage shows what synthetic-admin can see."),
            await InScopeAsync(app, s => MediaServerAdmin.TestAsync(s, coAdmin, jellyfin, form, "typed-key-is-ignored", Cancel)));
        Assert.All(app.Fake.Requests, request => Assert.Equal(FakeMediaServer.ApiKey, request.Key));
        Assert.Null(await SaveAsync(app, admin, form, "typed-key-is-ignored"));

        var stored = await InScopeAsync(app, s => s.GetRequiredService<SettingsStore>().GetAsync<JellyfinHomepageSettings>(JellyfinHomepageSettings.Section, Cancel));
        Assert.Equal((string.Empty, "https://jellyfin.example.test"), (stored.LibraryUser, stored.TabUrl));
        Assert.Equal(sso, await app.Factory.QueryAsync(db => db.Settings.Where(s => s.Name == JellyfinSsoSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
        Assert.Equal(FakeMediaServer.ApiKey, await InScopeAsync(app, s => s.GetRequiredService<SecretStore>().GetAsync(JellyfinSsoSettings.ApiKeySecret, Cancel)));
        Assert.False(await app.Factory.QueryAsync(db => db.Secrets.AnyAsync(secret => secret.Name.StartsWith("homepage.jellyfin"), Cancel)));
    }

    [Fact]
    public async Task A_padded_mask_still_counts_as_keeping_the_stored_key()
    {
        using var app = new MediaTestApp(EmbyWidget.Type);
        await app.SetUpAsync();
        var admin = await CallerAsync(app, "emby-padded", GroupLevels.Admin);
        var moved = await EmbyAsync(app);
        moved.Url = "https://elsewhere.example.test";

        Assert.Equal(MediaServerAdmin.ReenterKey, await SaveAsync(app, admin, moved, $" {SecretStore.Masked} "));
        Assert.Equal((false, MediaServerAdmin.ReenterKey),
            await InScopeAsync(app, s => MediaServerAdmin.TestAsync(s, admin, MediaServerApps.Find(EmbyWidget.Type), moved, $" {SecretStore.Masked} ", Cancel)));
        Assert.Equal(MediaTestApp.EmbyUrl, (await EmbyAsync(app)).Url);
        Assert.Empty(app.Fake.Requests);

        // Where nothing moves, it keeps the key.
        var same = await EmbyAsync(app);
        same.Recent = false;
        Assert.Null(await SaveAsync(app, admin, same, $" {SecretStore.Masked} "));
        Assert.Equal(FakeMediaServer.ApiKey, await KeyAsync(app));
        Assert.Equal("Emby settings: recent", Assert.Single(await app.Factory.AuditAsync("homepage.emby.update")).Detail);
    }

    [Fact]
    public async Task The_jellyfin_test_reads_the_single_sign_on_url_and_key_as_one_snapshot()
    {
        MediaTestApp? app = null;
        // An admin saves another Jellyfin server and its key between the test's two reads.
        var hook = new SaveBetweenReads(async () =>
        {
            await using var scope = app!.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(
                JellyfinSsoSettings.Section, new JellyfinSsoSettings { Url = "http://moved.example.test/jellyfin" }, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().ApplyAsync(JellyfinSsoSettings.ApiKeySecret, "synthetic-moved-key", CancellationToken.None);
        });
        using var owned = app = new MediaTestApp(JellyfinWidget.Type, services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(hook)));
        await app.SetUpAsync();
        var admin = await CallerAsync(app, "jf-snapshot", GroupLevels.Admin);
        var form = await InScopeAsync(app, s => s.GetRequiredService<SettingsStore>().GetAsync<JellyfinHomepageSettings>(JellyfinHomepageSettings.Section, Cancel));

        hook.Armed = true;
        var result = await InScopeAsync(app, s => MediaServerAdmin.TestAsync(s, admin, MediaServerApps.Find(JellyfinWidget.Type), form, null, Cancel));
        await hook.Save!;

        Assert.True(result.Ok, result.Message);
        Assert.NotEmpty(app.Fake.Requests);
        Assert.All(app.Fake.Requests, request => Assert.Equal(FakeMediaServer.ApiKey, request.Key));
        Assert.Equal("synthetic-moved-key", await InScopeAsync(app, s => s.GetRequiredService<SecretStore>().GetAsync(JellyfinSsoSettings.ApiKeySecret, Cancel)));
    }

    /// <summary>Once armed, runs <paramref name="save"/> right after the <c>sso.jellyfin</c> settings were read, before the next read.</summary>
    private sealed class SaveBetweenReads(Func<Task> save) : DbCommandInterceptor
    {
        private bool _settingsRead;

        public bool Armed { get; set; }

        public Task? Save { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value as string == JellyfinSsoSettings.Section))
            {
                Armed = false;
                _settingsRead = true;
            }

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_settingsRead && Save is null)
            {
                _settingsRead = false;
                Save = Task.Run(save, CancellationToken.None);
                // Without a snapshot the save lands now; within one it has to wait for the read to finish.
                await Task.WhenAny(Save, Task.Delay(1000, cancellationToken));
            }

            return result;
        }
    }

    [Theory]
    [InlineData("jellyfin")]
    [InlineData("emby")]
    public async Task The_settings_page_is_for_co_admins_in_the_homepage_menu_and_never_shows_the_key(string type)
    {
        using var app = new MediaTestApp(type);
        await app.SetUpAsync();
        using var coAdmin = await app.ClientAsync("page-co", GroupLevels.CoAdmin);
        using var user = await app.ClientAsync("page-user", GroupLevels.User);
        var path = MediaServerApps.Find(type).SettingsPage;

        using var allowed = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(path, UriKind.Relative), Cancel);

        Assert.Equal(System.Net.HttpStatusCode.OK, allowed.StatusCode);
        Assert.DoesNotContain(FakeMediaServer.ApiKey, await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.NotEqual(System.Net.HttpStatusCode.OK, denied.StatusCode);
        Assert.Equal("Homepage", Assert.Single(HomePort.Web.Components.Admin.AdminNav.Items, i => i.Href == path).Group);
    }

    [Fact]
    public async Task An_organizr_import_fills_both_widgets_and_jellyfin_shares_the_single_sign_on_key()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("'uuid' =>", """
            'embyURL' => 'http://emby.example.test:8096',
            'embyToken' => 'fake-emby-key',
            'homepageEmbyEnabled' => true,
            'homepageEmbyAuth' => '3',
            'homepageEmbyStreams' => true,
            'homepageEmbyStreamsAuth' => '2',
            'homepageOrderembyrecent' => '5',
            'jellyfinURL' => 'http://jellyfin.example.test:8096',
            'jellyfinToken' => 'fake-jellyfin-key',
            'homepageJellyfinEnabled' => 'true',
            'homepageJellyfinRecent' => true,
            'homepageJellyStreamsAuth' => '3',
            'homepageJellyfinLink' => 'https://jellyfin.example.test/web/index.html#!/details?id={id}',
            'uuid' =>
            """);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var importer = HomePort.Web.Import.ImportRunner.Create(scope.ServiceProvider);
            await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, null, Cancel);
        }

        var emby = await SectionAsync(factory, EmbySettings.Section);
        Assert.Equal(("http://emby.example.test:8096", true, 2, false, 1), ((string?)emby["url"], (bool?)emby["streams"], (int?)emby["streamsGroupId"], (bool?)emby["recent"], (int?)emby["recentGroupId"]));
        var jellyfin = await SectionAsync(factory, JellyfinHomepageSettings.Section);
        Assert.Equal((true, 3, "https://jellyfin.example.test/web/index.html#!/details?id={id}"), ((bool?)jellyfin["recent"], (int?)jellyfin["streamsGroupId"], (string?)jellyfin["link"]));
        Assert.False(jellyfin.ContainsKey("url"));
        Assert.Equal("http://jellyfin.example.test:8096", (string?)(await SectionAsync(factory, JellyfinSsoSettings.Section))["url"]);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
            Assert.Equal("fake-emby-key", await secrets.GetAsync(EmbySettings.ApiKeySecret, Cancel));
            Assert.Equal("fake-jellyfin-key", await secrets.GetAsync(JellyfinSsoSettings.ApiKeySecret, Cancel));
        }

        var items = await factory.QueryAsync(db => db.HomepageItems.Where(i => i.Type == "emby" || i.Type == "jellyfin").OrderBy(i => i.Type).ToListAsync(Cancel));
        Assert.Equal([("emby", true, 3, 5), ("jellyfin", true, GroupLevels.CoAdmin, 29)], items.Select(i => (i.Type, i.Enabled, i.RequiredGroupId, i.Order)));

        // The config API reads the same keys back, the key masked.
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("media-config-admin", GroupLevels.Admin));
        var config = (await CompatCalls.GetAsync(admin, "/api/v2/config")).Data;
        Assert.Equal(("http://emby.example.test:8096", SecretStore.Masked, 2, 5), (config.GetProperty("embyURL").GetString(), config.GetProperty("embyToken").GetString(),
            config.GetProperty("homepageEmbyStreamsAuth").GetInt32(), config.GetProperty("homepageOrderembyrecent").GetInt32()));
        Assert.Equal(3, config.GetProperty("homepageJellyStreamsAuth").GetInt32());
    }

    private static async Task<JsonObject> SectionAsync(HomePortFactory factory, string name) =>
        JsonNode.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == name).Select(s => s.Json).SingleAsync(Cancel)))!.AsObject();
}
