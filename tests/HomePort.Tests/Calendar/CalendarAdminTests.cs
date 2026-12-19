using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Calendar;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MudBlazor.Services;

namespace HomePort.Tests.Calendar;

/// <summary>The calendar settings page's rules (CalendarAdmin), without a browser.</summary>
public sealed class CalendarAdminTests : IDisposable
{
    private const string Feed = "https://cal.test/family.ics?token=s3cr3t-0123456789";

    private readonly FakeCalendarServers _servers = new();
    private readonly HomePortFactory _factory;

    public CalendarAdminTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName(IcalSource.ClientName, tls)).ConfigurePrimaryHttpMessageHandler(() => _servers);
                }
            },
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _factory.Dispose();
        _servers.Dispose();
    }

    private async Task<CurrentUser> CallerAsync(int groupId)
    {
        var user = await _factory.AddUserAsync(CompatCalls.Unique("caladmin"), groupId);
        (await _factory.SignedInClientAsync(user)).Dispose();
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel));
        return new CurrentUser(user.Id, user.Username, groupId, session.Id);
    }

    private async Task<CalendarForm> FormAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var saved = await CalendarSource.ReadSavedAsync(scope.ServiceProvider, Cancel);
        return CalendarAdmin.FormOf(saved.Settings, saved.IcalAddresses);
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task<string?> StoredAddressesAsync() => InScopeAsync(s => s.GetRequiredService<SecretStore>().GetAsync(CalendarSettings.IcalSecret, Cancel));

    [Fact]
    public async Task An_admin_adds_feeds_whose_addresses_are_kept_as_a_secret_and_never_shown()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        await InScopeAsync(async s =>
        {
            // Another page's property in the shared section stays.
            await s.GetRequiredService<SettingsStore>().SaveAsync(CalendarSettings.Section, new JsonObject { ["pastDays"] = 3, ["somethingElse"] = "kept" }, Cancel);
            return 0;
        });
        var form = await FormAsync();
        Assert.Equal(3, form.PastDays);
        form.DefaultView = "week";
        form.FirstDay = 0;
        form.Feeds.Add(new CalendarFeedForm { Name = " Family ", Address = Feed, Color = CalendarColors.Teal, GroupId = GroupLevels.User });
        form.Feeds.Add(new CalendarFeedForm { Name = "Holidays", Address = "webcal://holidays.test/feed.ics", Color = CalendarColors.Red });

        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));

        Assert.Equal($"{Feed},webcal://holidays.test/feed.ics", await StoredAddressesAsync());
        var section = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<Dictionary<string, JsonNode?>>(CalendarSettings.Section, Cancel));
        Assert.Equal("kept", section["somethingElse"]!.GetValue<string>());
        Assert.DoesNotContain("token", System.Text.Json.JsonSerializer.Serialize(section), StringComparison.Ordinal);
        var window = await InScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<CalendarWindowSettings>(CalendarWindowSettings.Section, Cancel));
        Assert.Equal(3, window.PastDays);

        var again = await FormAsync();
        Assert.Equal(("week", 0), (again.DefaultView, again.FirstDay));
        Assert.Equal([("Family", SecretStore.Masked, "cal.test", GroupLevels.User), ("Holidays", SecretStore.Masked, "holidays.test", GroupLevels.Guest)],
            again.Feeds.Select(f => (f.Name, f.Address, f.Host, f.GroupId)));
        Assert.Single(await _factory.AuditAsync("homepage.update"), a => a.Detail == "Calendar settings and iCal feeds");

        // Removing the first feed and keeping the second keeps the second's stored address.
        again.Feeds.RemoveAt(0);
        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, again, Cancel)));
        Assert.Equal("webcal://holidays.test/feed.ics", await StoredAddressesAsync());
        Assert.Equal(["Holidays"], (await FormAsync()).Feeds.Select(f => f.Name));
    }

    [Fact]
    public async Task Bad_addresses_and_values_are_refused_and_a_weaker_certificate_check_needs_the_addresses_again()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        var form = await FormAsync();
        form.Feeds.Add(new CalendarFeedForm { Address = "ftp://cal.test/x.ics", Color = CalendarColors.Teal });
        Assert.StartsWith("Feed 1:", (await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)))?.Message, StringComparison.Ordinal);

        form.Feeds[0].Address = Feed;
        form.Feeds[0].Color = "red; background: url(x)";
        Assert.NotNull(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));
        form.Feeds[0].Color = CalendarColors.Teal;
        form.Limit = 0;
        Assert.NotNull(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));
        form.Limit = 1000;
        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));

        var stored = await FormAsync();
        stored.IcalDisableCertCheck = true;
        Assert.Equal(CalendarAdmin.ReenterAddresses, (await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, stored, Cancel)))?.Message);
        Assert.Equal((false, CalendarAdmin.ReenterAddresses), await InScopeAsync(s => CalendarAdmin.TestAsync(s, admin, stored, Cancel)));
        Assert.Equal(Feed, await StoredAddressesAsync());
        Assert.Empty(_servers.Requests);
    }

    [Fact]
    public async Task A_co_admin_changes_how_feeds_look_but_not_where_they_are()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        var coAdmin = await CallerAsync(GroupLevels.CoAdmin);
        var form = await FormAsync();
        form.Feeds.Add(new CalendarFeedForm { Name = "Family", Address = Feed, Color = CalendarColors.Teal });
        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));

        var theirs = await FormAsync();
        theirs.Feeds[0].Name = "Our family";
        theirs.Feeds[0].GroupId = GroupLevels.PowerUser;
        theirs.FutureDays = 30;
        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, coAdmin, theirs, Cancel)));
        var saved = await FormAsync();
        Assert.Equal(("Our family", GroupLevels.PowerUser, 30), (saved.Feeds[0].Name, saved.Feeds[0].GroupId, saved.FutureDays));

        saved.Feeds[0].Address = "https://attacker.test/collect.ics";
        Assert.Equal(CalendarAdmin.OnlyAdminsFeeds, (await InScopeAsync(s => CalendarAdmin.SaveAsync(s, coAdmin, saved, Cancel)))?.Message);
        saved.Feeds[0].Address = SecretStore.Masked;
        saved.Feeds.Add(new CalendarFeedForm { Address = "https://attacker.test/collect.ics", Color = CalendarColors.Red });
        Assert.Equal(CalendarAdmin.OnlyAdminsFeeds, (await InScopeAsync(s => CalendarAdmin.SaveAsync(s, coAdmin, saved, Cancel)))?.Message);
        Assert.Equal(Feed, await StoredAddressesAsync());
        Assert.Equal((false, CalendarAdmin.OnlyAdminsTest), await InScopeAsync(s => CalendarAdmin.TestAsync(s, coAdmin, saved, Cancel)));
        Assert.Empty(_servers.Requests);
    }

    [Fact]
    public async Task Testing_reads_each_feed_once_with_the_stored_address_for_feeds_left_as_they_are()
    {
        var admin = await CallerAsync(GroupLevels.Admin);
        _servers.Feed("cal.test/family.ics", string.Join("\r\n", "BEGIN:VCALENDAR", "BEGIN:VEVENT", "UID:a",
            $"DTSTART:{DateTime.UtcNow.AddDays(1):yyyyMMdd'T'HHmmss'Z'}", "SUMMARY:Soon", "END:VEVENT", "END:VCALENDAR"));
        var form = await FormAsync();
        form.Feeds.Add(new CalendarFeedForm { Name = "Family", Address = Feed, Color = CalendarColors.Teal });
        Assert.Null(await InScopeAsync(s => CalendarAdmin.SaveAsync(s, admin, form, Cancel)));

        var stored = await FormAsync();
        stored.Feeds.Add(new CalendarFeedForm { Name = "Missing", Address = "https://cal.test/missing.ics", Color = CalendarColors.Red });
        var (ok, message) = await InScopeAsync(s => CalendarAdmin.TestAsync(s, admin, stored, Cancel));

        Assert.False(ok);
        Assert.Equal("Family: 1 event in the calendar's days. Missing: the server answered, but not with an iCal calendar of at most 2 MB.", message);
        Assert.Contains(_servers.Requests, r => r.Url == "cal.test/family.ics?token=s3cr3t-0123456789");
    }

    [Fact]
    public async Task Every_source_colour_counts_as_an_unsaved_change()
    {
        var form = await FormAsync();
        var saved = new HomePort.Web.Components.Admin.FormSnapshot();
        saved.Take(form);

        foreach (var change in new Action<CalendarForm>[] { f => f.CouchpotatoColor = CalendarColors.Pink, f => f.SickrageColor = CalendarColors.Pink, f => f.TraktColor = CalendarColors.Pink })
        {
            var copy = HomePort.Web.Components.Admin.FormSnapshot.Copy(form);
            change(copy);
            Assert.True(saved.IsDirty(copy));
        }

        Assert.False(saved.IsDirty(HomePort.Web.Components.Admin.FormSnapshot.Copy(form)));
    }
    [Fact]
    public async Task The_colour_picker_shows_the_colour_it_was_given()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMudServices();
        services.AddSingleton<NavigationManager, StaticNavigation>();
        services.AddSingleton<Microsoft.JSInterop.IJSRuntime, NoScripts>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<ColorSelect>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(ColorSelect.Label)] = "Colour", [nameof(ColorSelect.Value)] = CalendarColors.Teal }))).ToHtmlString());

        Assert.Contains(CalendarColors.Teal, html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"Value\"", html, StringComparison.Ordinal);
    }

    private sealed class StaticNavigation : NavigationManager
    {
        public StaticNavigation() => Initialize("http://homeport.test/", "http://homeport.test/admin/homepage/calendar");
    }

    private sealed class NoScripts : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }
}