using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Tests;

/// <summary>Admin &gt; Address and network: the saved values over Compose, trying a change for two minutes, and the ways back.</summary>
public sealed class AddressSettingsTests : IDisposable
{
    private const string Old = "https://old.example.com";
    private const string New = "https://new.example.com";
    private static readonly DateTimeOffset Start = new(2027, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly (string, string)[] Compose =
        [("HomePort:PublicUrl", Old), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"), ("HomePort:CookieDomain", ".example.com")];

    private readonly TempDirectory _data = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _data.Dispose();

    private HomePortFactory Factory(DateTimeOffset? at = null) => new()
    {
        DataFolder = _data.Path,
        Settings = Compose,
        TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = at ?? Start }),
    };

    private static AddressEdit Set(AddressValues values, bool accept = true, bool keepOldHost = false) =>
        new(values, new HashSet<string>(), keepOldHost, accept);

    private static async Task<CurrentUser> AdminAsync(HomePortFactory factory, bool stepUp = false, int group = GroupLevels.Admin)
    {
        var user = await factory.AddUserAsync("address-admin-" + Guid.NewGuid().ToString("N")[..6], group);
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = stepUp }, Ct));
        return stepUp ? new CurrentUser(user.Id, user.Username, group, "address-page") : Confirmed.Caller(factory.Services, user, group);
    }

    private static async Task<(AdminError? Error, AddressCheck? Check)> SaveAsync(HomePortFactory factory, CurrentUser admin, AddressEdit edit, string host = "old.example.com")
    {
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        await using var scope = factory.Services.CreateAsyncScope();
        AddressCheck? check = null;
        var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), async () =>
        {
            (var refusal, check) = await changes.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, admin), edit, host, null, Ct);
            return refusal;
        }, Ct);
        await changes.RefreshAsync(Ct);
        return (error, check);
    }

    private static async Task<AdminError?> ConfirmAsync(HomePortFactory factory, CurrentUser admin, string? id)
    {
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        await using var scope = factory.Services.CreateAsyncScope();
        var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
            () => changes.ConfirmAsync(AdminCall.ForPage(scope.ServiceProvider, admin), id, Ct), Ct);
        await changes.RefreshAsync(Ct);
        return error;
    }

    private static async Task<AddressSettings> RowAsync(HomePortFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await AddressSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), Ct)).Settings;
    }

    private static HomePortOptions Options(HomePortFactory factory) => factory.Services.GetRequiredService<HomePortOptions>();

    private static ManualTimers Clock(HomePortFactory factory) => (ManualTimers)factory.Services.GetRequiredService<TimeProvider>();

    private static Task TickAsync(HomePortFactory factory) => factory.Services.GetRequiredService<AddressChanges>().TickAsync(read: true, Ct);

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string host, string path = "/signin", string? from = null, string? proto = null, string? client2 = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        if (from is not null)
        {
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
            request.Headers.Add("X-Forwarded-Proto", proto ?? "https");
            request.Headers.Add("X-Forwarded-For", client2 ?? "203.0.113.7");
        }

        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task A_change_is_live_at_once_everywhere_and_undoes_itself()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        using var client = factory.AnonymousClient();
        using (var before = await GetAsync(client, "new.example.com"))
        {
            Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);
        }

        var (error, _) = await SaveAsync(factory, admin, Set(new AddressValues
        {
            PublicUrl = New + "/",
            TrustedProxyNetworks = ["10.8.0.1"],
            FrameAncestors = ["https://dash.example.com"],
            AdditionalHosts = ["test.example.com"],
        }));

        Assert.Null(error);
        Assert.Equal(New, Options(factory).PublicUrl);
        Assert.Equal("new.example.com", factory.Services.GetRequiredService<GateConfig>().PortalHost);
        using (var page = await GetAsync(client, "new.example.com", from: "10.8.0.1"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("frame-ancestors https://dash.example.com", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }

        // The new proxy is believed and the old one isn't; both names answer while it waits.
        using (var viaNew = await GetAsync(client, "new.example.com", "/admin", "10.8.0.1"))
        using (var viaOld = await GetAsync(client, "old.example.com", "/admin", "10.9.0.1"))
        using (var extra = await GetAsync(client, "test.example.com"))
        {
            Assert.StartsWith("https://new.example.com/signin", viaNew.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.StartsWith("http://old.example.com/signin", viaOld.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, extra.StatusCode);
        }

        Clock(factory).Advance(AddressSettings.ConfirmWithin - TimeSpan.FromSeconds(1));
        await TickAsync(factory);
        Assert.Equal(New, Options(factory).PublicUrl);
        Clock(factory).Advance(TimeSpan.FromSeconds(1));
        await TickAsync(factory);

        Assert.Equal(Old, Options(factory).PublicUrl);
        Assert.Equal(["10.9.0.1/32"], Options(factory).TrustedProxyNetworks);
        Assert.Equal("old.example.com", factory.Services.GetRequiredService<GateConfig>().PortalHost);
        using (var after = await GetAsync(client, "new.example.com"))
        using (var viaOld = await GetAsync(client, "old.example.com", "/admin", "10.9.0.1"))
        {
            Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
            Assert.StartsWith("https://old.example.com/signin", viaOld.Headers.Location!.ToString(), StringComparison.Ordinal);
        }

        var row = await RowAsync(factory);
        Assert.Null(row.Pending);
        Assert.True(row.Saved.IsEmpty);
        Assert.Single(await factory.AuditAsync(AddressChanges.UpdateAction));
        Assert.Single(await factory.AuditAsync(AddressChanges.UndoAction));
    }

    [Fact]
    public async Task A_confirmed_change_stays_and_a_late_or_wrong_confirmation_is_refused()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New }, keepOldHost: true));
        var id = (await RowAsync(factory)).Pending!.Id;

        // One change at a time.
        Assert.Equal("address.pending", (await SaveAsync(factory, admin, Set(new AddressValues { CookieDomain = "" }))).Error!.Code);
        Assert.Equal("address.expired", (await ConfirmAsync(factory, admin, "other"))!.Code);
        Assert.Null(await ConfirmAsync(factory, admin, id));
        Clock(factory).Advance(TimeSpan.FromMinutes(5));
        await TickAsync(factory);
        Assert.Equal(New, Options(factory).PublicUrl);
        Assert.Equal(["old.example.com"], Options(factory).AdditionalHosts);
        Assert.Empty(Options(factory).Address.PendingHosts);

        // The time decides, even before the timer has run.
        Confirmed.Again(factory.Services, admin);
        await SaveAsync(factory, admin, Set(new AddressValues { AdditionalHosts = [] }));
        id = (await RowAsync(factory)).Pending!.Id;
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        Assert.Equal("address.expired", (await ConfirmAsync(factory, admin, id))!.Code);
        await TickAsync(factory);
        Assert.Equal(["old.example.com"], Options(factory).AdditionalHosts);
    }

    [Fact]
    public async Task An_undo_reaches_the_gate_even_when_the_database_could_not_be_read_then()
    {
        using var factory = Factory();
        var gate = factory.Services.GetRequiredService<GateConfig>();
        await gate.ReloadAsync(Ct);
        await SaveAsync(factory, await AdminAsync(factory), Set(new AddressValues { CookieDomain = "" }));
        Assert.Null(gate.SharedCookieDomain);

        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE Settings RENAME TO Away", Ct));
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
        Assert.Equal(".example.com", Options(factory).CookieDomain);
        Assert.Null(gate.SharedCookieDomain);

        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE Away RENAME TO Settings", Ct));
        await TickAsync(factory);
        Assert.Null((await RowAsync(factory)).Pending);
        Assert.Equal(".example.com", gate.SharedCookieDomain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pages_at_the_old_address_and_port_stay_connected_only_while_the_change_waits(bool confirm)
    {
        using var factory = new HomePortFactory
        {
            DataFolder = _data.Path,
            Settings = [("HomePort:PublicUrl", Old + ":8443"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32")],
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start }),
        };
        var admin = await AdminAsync(factory);
        using var client = factory.AnonymousClient();
        await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New + ":9443" }, keepOldHost: true));

        // The proxy passes the host on without its port.
        Assert.True(await ConnectsAsync("old.example.com", Old + ":8443"));
        Assert.True(await ConnectsAsync("new.example.com", New + ":9443"));
        Assert.False(await ConnectsAsync("old.example.com", Old + ":7443"));

        if (confirm)
        {
            Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));
        }
        else
        {
            Clock(factory).Advance(AddressSettings.ConfirmWithin);
            await TickAsync(factory);
        }

        Assert.Equal(!confirm, await ConnectsAsync("old.example.com", Old + ":8443"));
        Assert.Equal(confirm, await ConnectsAsync("new.example.com", New + ":9443"));

        async Task<bool> ConnectsAsync(string host, string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/_blazor/negotiate?negotiateVersion=1", UriKind.Relative));
            request.Headers.Host = host;
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.9.0.1");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", "203.0.113.7");
            request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode == HttpStatusCode.OK;
        }
    }

    [Theory]
    [InlineData("http://localhost:4443")]
    [InlineData("https://localhost")]
    public async Task A_wrong_port_or_scheme_cannot_be_confirmed_from_the_old_page(string wrong)
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "http://localhost")] };
        var user = await factory.AddUserAsync("address-old-page", GroupLevels.Admin);
        await AdminAsync(factory);
        using var client = await factory.SignedInClientAsync(user);
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        client.DefaultRequestHeaders.Add("Accept", "text/html");
        var token = System.Text.RegularExpressions.Regex.Match(await client.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct),
            """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        Assert.Null((await SaveAsync(factory, Confirmed.Caller(factory.Services, user), Set(new AddressValues { PublicUrl = wrong }), "localhost")).Error);
        var pending = (await RowAsync(factory)).Pending!;

        using var page = await client.GetAsync(new Uri("/admin/address", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain("Keep the new settings", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        using var form = new FormUrlEncodedContent([new("__RequestVerificationToken", token), new(AddressEndpoints.IdField, pending.Id)]);
        using var confirmed = await client.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), form, Ct);

        Assert.DoesNotContain("confirmed=yes", confirmed.Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
        // Nor does opening the old page count as reaching the new address.
        Assert.Equal((pending.Id, pending.Until), ((await RowAsync(factory)).Pending!.Id, (await RowAsync(factory)).Pending!.Until));
    }

    [Theory]
    [InlineData(60, New)]
    [InlineData(120, Old)]
    public async Task A_restart_keeps_the_time_left_or_starts_with_the_old_values(int secondsLater, string expected)
    {
        using (var first = Factory())
        {
            await SaveAsync(first, await AdminAsync(first), Set(new AddressValues { PublicUrl = New }));
        }

        SqliteConnection.ClearAllPools();
        using var second = Factory(Start.AddSeconds(secondsLater));

        // Before any request, and without waiting for the timer.
        Assert.Equal(expected, Options(second).PublicUrl);
        await TickAsync(second);
        await TickAsync(second);
        Assert.Equal(expected, Options(second).PublicUrl);
        Assert.Equal(expected == New, (await RowAsync(second)).Pending is not null);
        Clock(second).Advance(TimeSpan.FromMinutes(2));
        await TickAsync(second);
        Assert.Equal(Old, Options(second).PublicUrl);
        Assert.True((await RowAsync(second)).Saved.IsEmpty);
    }

    [Fact]
    public async Task The_undo_happens_even_when_the_database_cannot_be_written()
    {
        using var factory = Factory();
        await SaveAsync(factory, await AdminAsync(factory), Set(new AddressValues { PublicUrl = New }));
        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse BEFORE UPDATE ON Settings BEGIN SELECT RAISE(ABORT, 'no'); END", Ct));
        Clock(factory).Advance(AddressSettings.ConfirmWithin);

        await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
        Assert.Equal(Old, Options(factory).PublicUrl);
        // Reading the row again doesn't bring the bad value back.
        await factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        Assert.Equal(Old, Options(factory).PublicUrl);

        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse", Ct));
        await TickAsync(factory);
        Assert.Null((await RowAsync(factory)).Pending);
        Assert.Equal(Old, Options(factory).PublicUrl);
    }

    [Fact]
    public async Task Reaching_the_new_address_gives_five_minutes_once_and_only_a_real_page_there_counts()
    {
        using var factory = Factory();
        await SaveAsync(factory, await AdminAsync(factory), Set(new AddressValues { PublicUrl = New }));
        using var client = factory.AnonymousClient();
        client.DefaultRequestHeaders.Add("Accept", "text/html");

        // The old address, plain http, a proxy that isn't trusted, and something that isn't a page.
        (await GetAsync(client, "old.example.com", from: "10.9.0.1")).Dispose();
        (await GetAsync(client, "new.example.com")).Dispose();
        (await GetAsync(client, "new.example.com", from: "10.9.0.1", proto: "http")).Dispose();
        (await GetAsync(client, "new.example.com", from: "10.77.0.1")).Dispose();
        using (var other = factory.AnonymousClient())
        {
            (await GetAsync(other, "new.example.com", from: "10.9.0.1")).Dispose();
        }

        Assert.Equal(Start.UtcDateTime.AddMinutes(2), (await RowAsync(factory)).Pending!.Until);

        Clock(factory).Advance(TimeSpan.FromSeconds(100));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ => (await GetAsync(client, "new.example.com", from: "10.9.0.1")).Dispose()));
        Assert.Equal(Start.UtcDateTime.AddMinutes(5), (await RowAsync(factory)).Pending!.Until);

        // However often it's asked for afterwards.
        Clock(factory).Advance(TimeSpan.FromSeconds(190));
        (await GetAsync(client, "new.example.com", from: "10.9.0.1")).Dispose();
        await TickAsync(factory);
        Assert.Equal(Start.UtcDateTime.AddMinutes(5), (await RowAsync(factory)).Pending!.Until);
        Assert.Equal(New, Options(factory).PublicUrl);
        Clock(factory).Advance(TimeSpan.FromSeconds(10));
        await TickAsync(factory);
        Assert.Equal(Old, Options(factory).PublicUrl);
    }

    [Theory]
    [InlineData(299, New)]
    [InlineData(300, Old)]
    public async Task A_restart_respects_the_longer_time_and_gives_no_more(int secondsLater, string expected)
    {
        using (var first = Factory())
        {
            await SaveAsync(first, await AdminAsync(first), Set(new AddressValues { PublicUrl = New }));
            await ReachAsync(first);
        }

        SqliteConnection.ClearAllPools();
        using var second = Factory(Start.AddSeconds(secondsLater));
        await ReachAsync(second);
        Assert.Equal(expected, Options(second).PublicUrl);
        Clock(second).Advance(TimeSpan.FromSeconds(1));
        await TickAsync(second);
        Assert.Equal(Old, Options(second).PublicUrl);

        static async Task ReachAsync(HomePortFactory factory)
        {
            using var client = factory.AnonymousClient();
            client.DefaultRequestHeaders.Add("Accept", "text/html");
            (await GetAsync(client, "new.example.com", from: "10.9.0.1")).Dispose();
        }
    }

    [Fact]
    public async Task Someone_not_signed_in_can_neither_confirm_nor_undo()
    {
        using var factory = new HomePortFactory();
        await SaveAsync(factory, await AdminAsync(factory), Set(new AddressValues { PublicUrl = "http://localhost" }), "localhost");
        var id = (await RowAsync(factory)).Pending!.Id;
        using var client = factory.AnonymousClient();
        var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        var token = System.Text.RegularExpressions.Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""");
        Assert.True(token.Success);
        using var form = new FormUrlEncodedContent([new("__RequestVerificationToken", token.Groups[1].Value), new(AddressEndpoints.IdField, id)]);
        using var confirm = await client.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), form, Ct);
        Assert.NotEqual("/admin/address?confirmed=yes", confirm.Headers.Location?.ToString());
        Assert.Equal(id, (await RowAsync(factory)).Pending!.Id);

        // The page that undoes is closed to them, and so is the change behind it.
        using var page = await client.GetAsync(new Uri("/admin/address", UriKind.Relative), Ct);
        Assert.StartsWith("/signin", (page.Headers.Location!.IsAbsoluteUri ? page.Headers.Location.PathAndQuery : page.Headers.Location.ToString()), StringComparison.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        var guest = AdminCall.ForPage(scope.ServiceProvider, CurrentUser.Guest);
        Assert.Equal(403, (await AddressChanges.UndoAsync(guest, id, Ct))!.Status);
        Assert.Equal(403, (await ConfirmAsync(factory, CurrentUser.Guest, id))!.Status);
        Assert.Equal(id, (await RowAsync(factory)).Pending!.Id);
    }

    private sealed class Sample
    {
        public string? Text { get; set; }
    }

    private sealed class SampleSetting : ITriedSetting
    {
        public string Section => "sample";

        public string? Json { get; private set; } = "not asked yet";

        public bool Fails { get; set; }

        public Task ApplyAsync(string? json, CancellationToken cancellationToken)
        {
            Json = Fails ? throw new InvalidOperationException("no") : json;
            return Task.CompletedTask;
        }
    }

    private HomePortFactory SampleFactory(SampleSetting sample, DateTimeOffset? at = null) => new()
    {
        DataFolder = _data.Path,
        Settings = Compose,
        TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = at ?? Start }).AddSingleton<ITriedSetting>(sample),
    };

    private static async Task<AdminError?> TrySampleAsync(HomePortFactory factory, CurrentUser admin, string text)
    {
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        await using var scope = factory.Services.CreateAsyncScope();
        var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => changes.TryAsync(
            AdminCall.ForPage(scope.ServiceProvider, admin), "sample", new Sample { Text = text }, "sample.update", text, "old.example.com", null, checksConnection: true, Ct), Ct);
        await changes.RefreshAsync(Ct);
        return error;
    }

    private static async Task<string?> SampleRowAsync(HomePortFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<HomePortDb>().Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Name == "sample", Ct))?.Json;
    }

    public static TheoryData<string> Damages =>
    [
        "not json", "7", "null", "[]", "{}", """{"saved":7}""", """{"pending":7}""", """{"pending":{}}""",
        """{"formerCookieDomains":[]}""", """{"other":1}""",
        """{"saved":{"publicUrl":"https://bad.example.com","frameAncestors":[null]},"pending":{"previous":null}}""",
    ];

    // Something was saved before, so going back isn't the same as going to Compose. Another setting is tried on top.
    private static async Task<string> TryOnTopAsync(HomePortFactory factory, CurrentUser admin)
    {
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = AddressSettings.Section, Json = """{"saved":{"frameAncestors":["https://dash.example.com"]}}""", Updated = Start.UtcDateTime });
            db.Settings.Add(new SettingsSection { Name = "sample", Json = """{"text":"one"}""", Updated = Start.UtcDateTime });
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        Assert.Null(await TrySampleAsync(factory, admin, "two"));
        return (await RowAsync(factory)).Pending!.Id;
    }

    private static Task DamageAsync(HomePortFactory factory, string json) => factory.UpdateAsync(db =>
        db.Settings.Where(s => s.Name == AddressSettings.Section).ExecuteUpdateAsync(s => s.SetProperty(row => row.Json, json), Ct));

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task A_change_is_still_undone_in_time_when_its_row_can_t_be_read_any_more(string damaged)
    {
        var sample = new SampleSetting();
        using var factory = SampleFactory(sample);
        var admin = await AdminAsync(factory);
        var id = await TryOnTopAsync(factory, admin);
        await DamageAsync(factory, damaged);

        // It goes on waiting: nothing changes, nothing else starts, and it can't be kept.
        await TickAsync(factory);
        Assert.Contains("two", sample.Json, StringComparison.Ordinal);
        Assert.Equal(["https://dash.example.com"], Options(factory).FrameAncestors);
        Assert.Equal("address.pending", (await TrySampleAsync(factory, admin, "three"))!.Code);
        Assert.Equal("settings.unreadable", (await ConfirmAsync(factory, admin, id))!.Code);

        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        await TickAsync(factory);
        Assert.Contains("one", sample.Json, StringComparison.Ordinal);
        Assert.Contains("one", await SampleRowAsync(factory), StringComparison.Ordinal);
        Assert.Equal(["https://dash.example.com"], Options(factory).FrameAncestors);
        var row = await RowAsync(factory);
        Assert.Null(row.Pending);
        Assert.Equal(["https://dash.example.com"], row.Saved.FrameAncestors);
        Assert.Null(row.Saved.PublicUrl);
        Assert.Contains("couldn't be read", await factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == AddressChanges.UndoAction).Select(a => a.Detail).SingleAsync(Ct)), StringComparison.Ordinal);
        Assert.NotEqual("address.pending", (await TrySampleAsync(factory, admin, "four"))?.Code);
    }

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task A_change_can_be_undone_by_hand_when_its_row_can_t_be_read_any_more(string damaged)
    {
        var sample = new SampleSetting();
        using var factory = SampleFactory(sample);
        var admin = await AdminAsync(factory);
        var id = await TryOnTopAsync(factory, admin);
        await DamageAsync(factory, damaged);
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        await changes.RefreshAsync(Ct);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => AddressChanges.UndoAsync(AdminCall.ForPage(scope.ServiceProvider, admin), id, Ct), Ct));
        }

        await changes.RefreshAsync(Ct);
        Assert.Contains("one", sample.Json, StringComparison.Ordinal);
        Assert.Contains("one", await SampleRowAsync(factory), StringComparison.Ordinal);
        Assert.Equal(["https://dash.example.com"], Options(factory).FrameAncestors);
        Assert.Null((await RowAsync(factory)).Pending);
    }

    /// <summary>It's the way in for somebody who is locked out, so nothing that waited may undo it.</summary>
    [Theory]
    [InlineData("Off")]
    [InlineData("Testing")]
    public async Task Reset_https_holds_when_the_row_of_a_waiting_change_can_t_be_read(string tried)
    {
        const string Before = """{"state":"On","port":5862,"address":"127.0.0.1"}""";
        using var factory = SampleFactory(new SampleSetting());
        await TryOnTopAsync(factory, await AdminAsync(factory));
        var row = (await RowAsync(factory))!;
        row.Pending!.Sections.Add(new SectionBefore { Section = HttpsSettings.Section, Json = Before });
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = HttpsSettings.Section, Json = $$"""{"state":"{{tried}}","port":5862,"address":{{(tried == "Off" ? "null" : "\"127.0.0.1\"")}}}""", Updated = Start.UtcDateTime });
            await db.SaveChangesAsync(Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, row, Ct);
        });
        await TickAsync(factory);
        await DamageAsync(factory, "not json");
        await TickAsync(factory);
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-https"])!, factory.Services, TextReader.Null, TextWriter.Null));

        await TickAsync(factory);
        Assert.False(await IsOnAsync());
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        await TickAsync(factory);
        Assert.False(await IsOnAsync());
        var saved = HttpsSettings.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleAsync(Ct)));
        Assert.Equal((HttpsState.Off, null), (saved!.State, saved.Address));
        // What the command didn't touch does go back.
        Assert.Contains("one", await SampleRowAsync(factory), StringComparison.Ordinal);
        Assert.Equal(["https://dash.example.com"], (await RowAsync(factory)).Saved.FrameAncestors);

        async Task<bool> IsOnAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await HttpsSettings.IsOnAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), factory.Services.GetRequiredService<AddressChanges>(), Ct);
        }
    }

    // What HomePort's own https took over, in order.
    private sealed class RecordedHttps(EdgeListeners edge) : ITriedSetting
    {
        public List<HttpsState> Taken { get; } = [];

        public string Section => HttpsSettings.Section;

        public Task ApplyAsync(string? json, CancellationToken cancellationToken)
        {
            Taken.Add(HttpsSettings.Parse(json)!.State);
            return edge.ApplyAsync(json, cancellationToken);
        }
    }

    public static MatrixTheoryData<string, string, string> NextChanges => new(
        ["reset-address", "repaired"], ["address", "https", "address elsewhere", "https elsewhere"], ["kept", "time"]);

    private static readonly string[] ResetOrders =
        ["DTRTE", "DTRE", "DRTE", "DRE", "TRDTE", "RDTE", "RTDTE", "DTER", "DTFRTE", "DTRTFETTWT", "DRTFETTWT", "DRFETTWT", "DTFETRTWT", "DTFEWRT", "DTRTTE", "RTE", "RE", "ER"];

    public static MatrixTheoryData<string, string> ResetsOverDamage => new(
        ["reset-https, On, Testing", "reset-https, On, Off", "reset-https, Off, On", "reset-address, On, Off", "reset-address, Off, On"],
        ["not json", "{}", """{"other":1}""", """{"formerCookieDomains":[]}""", """{"saved":{}}""", """{"saved":null}""", """{"pending":{}}"""]);

    /// <summary>
    /// Every order of a damaged row (D), the command (R), a look (T), the end of the time and a look (E), writes that fail from
    /// here (F) and work again (W). From the command on, https is as the command leaves it: off after <c>reset-https</c>, and
    /// as it was before the change, which nobody kept, from the first look after <c>reset-address</c>. A row that says nothing
    /// about the change, or only half of it, reads like one with nothing to reset.
    /// </summary>
    [Theory]
    [MemberData(nameof(ResetsOverDamage))]
    public async Task A_reset_holds_in_every_order_of_damage_looks_failing_writes_and_the_end(string what, string damaged)
    {
        var (command, stateBefore, tried) = what.Split(", ") is [var one, var two, var three] ? (one, two, three) : default;
        var (was, trying) = (Enum.Parse<HttpsState>(stateBefore), Enum.Parse<HttpsState>(tried));
        var wrong = new List<string>();
        foreach (var order in ResetOrders.Where(order => damaged == "not json" || order.Contains('D')))
        {
            using var data = new TempDirectory();
            using var factory = new HomePortFactory
            {
                DataFolder = data.Path,
                Settings = Compose,
                TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start })
                    .RemoveAll<ITriedSetting>().AddSingleton<RecordedHttps>().AddSingleton<ITriedSetting>(provider => provider.GetRequiredService<RecordedHttps>()),
            };
            var admin = await AdminAsync(factory);
            var https = factory.Services.GetRequiredService<RecordedHttps>();
            await factory.UpdateAsync(async db =>
            {
                await new SettingsStore(db, TimeProvider.System).SaveAsync(HttpsSettings.Section, new HttpsSettings { State = was, Port = 5862 }, Ct);
                await new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings { Saved = new AddressValues { FrameAncestors = ["https://dash.example.com"] } }, Ct);
            });
            await TickAsync(factory);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => factory.Services.GetRequiredService<AddressChanges>().TryAsync(
                    AdminCall.ForPage(scope.ServiceProvider, admin), HttpsSettings.Section, new HttpsSettings { State = trying, Port = 5862 }, "https.update", "try", "old.example.com", null, checksConnection: false, Ct), Ct));
            }

            await TickAsync(factory);
            var (reset, fails, before) = (false, false, command == "reset-https" ? HttpsState.Off : was);
            foreach (var step in order + (order.Contains('F') && !order.Contains('W') ? "WTT" : "TT"))
            {
                https.Taken.Clear();
                switch (step)
                {
                    case 'D':
                        await DamageAsync(factory, damaged);
                        break;
                    case 'R':
                        try
                        {
                            reset = await AdminCommands.RunAsync(AdminCommands.Parse([command])!, factory.Services, TextReader.Null, TextWriter.Null) == 0;
                        }
                        catch (DbUpdateException) when (fails)
                        {
                        }

                        break;
                    case 'F':
                        fails = true;
                        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse BEFORE UPDATE ON Settings WHEN NEW.Name = 'address' BEGIN SELECT RAISE(ABORT, 'no'); END", Ct));
                        break;
                    case 'W':
                        fails = false;
                        await factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse", Ct));
                        break;
                    default:
                        if (step == 'E')
                        {
                            Clock(factory).Advance(AddressSettings.ConfirmWithin);
                        }

                        try
                        {
                            await TickAsync(factory);
                        }
                        catch (DbUpdateException) when (fails)
                        {
                        }

                        break;
                }

                if (reset && https.Taken.Exists(taken => taken != before))
                {
                    wrong.Add($"{order} at {step}: {string.Join(", ", https.Taken)}");
                }
            }

            var saved = HttpsSettings.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleAsync(Ct)))!.State;
            var inUse = factory.Services.GetRequiredService<EdgeListeners>().Settings.State;
            // A command that couldn't be written did nothing, and then the change was undone as always.
            var end = reset ? before : was;
            if ((saved, inUse) != (end, end) || (await RowAsync(factory)).Pending is not null)
            {
                wrong.Add($"{order}: in use {inUse}, saved {saved}");
            }

            // The addresses: gone after their reset (unless the row was damaged again before HomePort saw it), and what they were
            // before the change after the other one.
            var frames = string.Join(" ", (await RowAsync(factory)).Saved.FrameAncestors ?? []);
            if (reset && (command == "reset-address" ? frames.Length > 0 && !order.Contains("RD", StringComparison.Ordinal) : order[0] == 'D' && !damaged.Contains("saved", StringComparison.Ordinal) && frames != "https://dash.example.com"))
            {
                wrong.Add($"{order}: frame sites {frames}");
            }
        }

        Assert.Empty(wrong);
    }

    /// <summary>
    /// The row of a waiting https change is damaged, and made whole again by the command or from outside. Before HomePort looks,
    /// the next change starts: in this process, or in another one on the same data that knows nothing of the first.
    /// </summary>
    [Theory]
    [MemberData(nameof(NextChanges))]
    public async Task The_next_change_doesnt_take_over_what_nobody_kept_of_the_last(string repair, string next, string end)
    {
        HomePortFactory Create() => new()
        {
            DataFolder = _data.Path,
            Settings = Compose,
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start })
                .RemoveAll<ITriedSetting>().AddSingleton<RecordedHttps>().AddSingleton<ITriedSetting>(provider => provider.GetRequiredService<RecordedHttps>()),
        };
        async Task<AdminError?> TryHttpsAsync(HomePortFactory at, CurrentUser by, HttpsState state)
        {
            await using var scope = at.Services.CreateAsyncScope();
            var error = await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => at.Services.GetRequiredService<AddressChanges>().TryAsync(
                AdminCall.ForPage(scope.ServiceProvider, by), HttpsSettings.Section, new HttpsSettings { State = state, Port = 5862 }, "https.update", "try", "old.example.com", null, checksConnection: false, Ct), Ct);
            await at.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
            return error;
        }

        using var factory = Create();
        var admin = await AdminAsync(factory);
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(HttpsSettings.Section, new HttpsSettings { State = HttpsState.On, Port = 5862 }, Ct));
        await TickAsync(factory);
        Assert.Null(await TryHttpsAsync(factory, admin, HttpsState.Off));
        await DamageAsync(factory, "not json");
        await TickAsync(factory);
        if (repair == "reset-address")
        {
            Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse([repair])!, factory.Services, TextReader.Null, TextWriter.Null));
        }
        else
        {
            await DamageAsync(factory, """{"saved":{"frameAncestors":["https://dash.example.com"]}}""");
        }

        using var other = next.EndsWith("elsewhere", StringComparison.Ordinal) ? Create() : null;
        var at = other ?? factory;
        var by = other is null ? admin : await AdminAsync(other);
        Confirmed.Again(at.Services, by);
        Assert.Null(next.StartsWith("https", StringComparison.Ordinal) ? await TryHttpsAsync(at, by, HttpsState.Testing)
            : (await SaveAsync(at, by, Set(new AddressValues { FrameAncestors = ["https://next.example.com"] }))).Error);
        await TickAsync(factory);

        var id = (await RowAsync(factory)).Pending?.Id;
        Assert.NotNull(id);
        var https = factory.Services.GetRequiredService<EdgeListeners>();
        Assert.Equal(next.StartsWith("https", StringComparison.Ordinal) ? HttpsState.Testing : HttpsState.On, https.Settings.State);
        if (end == "kept")
        {
            Confirmed.Again(factory.Services, admin);
            Assert.Null(await ConfirmAsync(factory, admin, id));
        }
        else
        {
            Clock(factory).Advance(AddressSettings.ConfirmWithin);
        }

        await TickAsync(factory);
        await TickAsync(factory);

        var expected = end == "kept" && next.StartsWith("https", StringComparison.Ordinal) ? HttpsState.Testing : HttpsState.On;
        var saved = HttpsSettings.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleAsync(Ct)))!.State;
        Assert.Equal((expected, expected), (https.Settings.State, saved));
        Assert.Null((await RowAsync(factory)).Pending);
    }

    /// <summary>Both commands write even then, and that shows nowhere: not in the audit log, and not in a change that waits.</summary>
    [Fact]
    public async Task A_reset_with_nothing_to_reset_says_so_and_leaves_a_waiting_change_alone()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        foreach (var command in new[] { "reset-address", "reset-https", "reset-https", "reset-address" })
        {
            using var output = new StringWriter();
            Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse([command])!, factory.Services, TextReader.Null, output));
            Assert.Contains("already", output.ToString(), StringComparison.Ordinal);
            await TickAsync(factory);
        }

        Assert.Equal(Old, Options(factory).PublicUrl);
        Assert.Null((await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New }))).Error);
        var id = (await RowAsync(factory)).Pending!.Id;
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-https"])!, factory.Services, TextReader.Null, TextWriter.Null));
        await TickAsync(factory);
        Assert.Equal((id, New), ((await RowAsync(factory)).Pending?.Id, Options(factory).PublicUrl));
        Assert.Null(await ConfirmAsync(factory, admin, id));
        await TickAsync(factory);

        Assert.Equal(New, Options(factory).PublicUrl);
        Assert.Empty(await factory.AuditAsync(AddressChanges.ResetAction));
        Assert.Empty(await factory.AuditAsync(HttpsAdmin.ResetAction));
    }

    /// <summary>A second HomePort on the same data (an update that overlaps) last saw the first change waiting.</summary>
    [Fact]
    public async Task A_kept_change_stays_when_another_homeport_missed_that_one_and_the_next()
    {
        HomePortFactory Create() => new()
        {
            DataFolder = _data.Path,
            Settings = Compose,
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start })
                .RemoveAll<ITriedSetting>().AddSingleton<RecordedHttps>().AddSingleton<ITriedSetting>(provider => provider.GetRequiredService<RecordedHttps>()),
        };
        using var factory = Create();
        var admin = await AdminAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => factory.Services.GetRequiredService<AddressChanges>().TryAsync(
                AdminCall.ForPage(scope.ServiceProvider, admin), HttpsSettings.Section, new HttpsSettings { State = HttpsState.Testing, Port = 5862 }, "https.update", "try", "old.example.com", null, checksConnection: false, Ct), Ct));
        }

        await TickAsync(factory);
        using var other = Create();
        await TickAsync(other);
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));
        Confirmed.Again(factory.Services, admin);
        Assert.Null((await SaveAsync(factory, admin, Set(new AddressValues { FrameAncestors = ["https://dash.example.com"] }))).Error);
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));

        Clock(other).Advance(AddressSettings.ConfirmWithin);
        for (var look = 0; look < 3; look++)
        {
            await TickAsync(other);
        }

        Assert.DoesNotContain(HttpsState.Off, other.Services.GetRequiredService<RecordedHttps>().Taken.SkipWhile(state => state == HttpsState.Off));
        Assert.Equal(HttpsState.Testing, HttpsSettings.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleAsync(Ct)))!.State);
    }

    /// <summary>What's in use all along, not only what's saved in the end: https mustn't come back for a moment either.</summary>
    /// <param name="seen">HomePort read the rows again after the command.</param>
    [Theory]
    [InlineData("time", true, true)]
    [InlineData("time", false, true)]
    [InlineData("time", false, false)]
    [InlineData("by hand", true, true)]
    [InlineData("by hand", false, true)]
    [InlineData("failing write", true, true)]
    [InlineData("failing write", false, true)]
    [InlineData("failing read", true, true)]
    [InlineData("failing read", false, true)]
    public async Task Https_stays_off_after_its_reset_however_a_waiting_change_ends(string end, bool seen, bool damaged)
    {
        using var factory = new HomePortFactory
        {
            DataFolder = _data.Path,
            Settings = Compose,
            TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start })
                .RemoveAll<ITriedSetting>().AddSingleton<RecordedHttps>().AddSingleton<ITriedSetting>(provider => provider.GetRequiredService<RecordedHttps>()),
        };
        var admin = await AdminAsync(factory);
        var changes = factory.Services.GetRequiredService<AddressChanges>();
        var https = factory.Services.GetRequiredService<RecordedHttps>();
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = HttpsSettings.Section, Json = """{"state":"On","port":5862,"address":"127.0.0.1"}""", Updated = Start.UtcDateTime });
            await db.SaveChangesAsync(Ct);
        });
        await TickAsync(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => changes.TryAsync(AdminCall.ForPage(scope.ServiceProvider, admin),
                HttpsSettings.Section, new HttpsSettings { State = HttpsState.Testing, Port = 5862, Address = "127.0.0.1" }, "https.update", "testing", "old.example.com", null, checksConnection: false, Ct), Ct));
        }

        await TickAsync(factory);
        var id = (await RowAsync(factory)).Pending!.Id;
        if (damaged)
        {
            await DamageAsync(factory, "not json");
            await TickAsync(factory);
        }

        Assert.Equal(HttpsState.Testing, https.Taken[^1]);
        https.Taken.Clear();
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-https"])!, factory.Services, TextReader.Null, TextWriter.Null));
        if (seen)
        {
            await TickAsync(factory);
            Assert.Equal([HttpsState.Off], https.Taken);
        }

        const string Refuse = "CREATE TRIGGER refuse BEFORE UPDATE ON Settings BEGIN SELECT RAISE(ABORT, 'no'); END";
        if (end == "by hand")
        {
            await using var scope = factory.Services.CreateAsyncScope();
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), () => AddressChanges.UndoAsync(AdminCall.ForPage(scope.ServiceProvider, admin), id, Ct), Ct));
            await changes.RefreshAsync(Ct);
        }
        else
        {
            Clock(factory).Advance(AddressSettings.ConfirmWithin);
        }

        if (end == "failing read")
        {
            await SqlAsync("ALTER TABLE Settings RENAME TO Away");
            await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
            await SqlAsync("ALTER TABLE Away RENAME TO Settings");
            if (!seen)
            {
                // Nobody could know of the reset then. It wins as soon as the row can be read, whether or not it can be written.
                https.Taken.Clear();
                await SqlAsync(Refuse);
                await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
                Assert.Equal([HttpsState.Off], https.Taken);
                await SqlAsync("DROP TRIGGER refuse");
            }
        }
        else if (end == "failing write")
        {
            await SqlAsync(Refuse);
            await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
            await Assert.ThrowsAnyAsync<Exception>(() => TickAsync(factory));
            Assert.Equal([HttpsState.Off], https.Taken);
            await SqlAsync("DROP TRIGGER refuse");
        }

        await TickAsync(factory);
        await TickAsync(factory);
        Assert.Equal([HttpsState.Off], https.Taken.Distinct());
        Assert.Equal(HttpsState.Off, factory.Services.GetRequiredService<EdgeListeners>().Settings.State);
        Assert.Null((await RowAsync(factory)).Pending);
        Assert.Equal(HttpsState.Off, HttpsSettings.Parse(await factory.QueryAsync(db => db.Settings.Where(s => s.Name == HttpsSettings.Section).Select(s => s.Json).SingleAsync(Ct)))!.State);

        Task SqlAsync(string sql) => factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync(sql, Ct));
    }

    [Fact]
    public async Task Reset_address_holds_when_the_row_of_a_waiting_change_can_t_be_read()
    {
        using var factory = SampleFactory(new SampleSetting());
        await TryOnTopAsync(factory, await AdminAsync(factory));
        await DamageAsync(factory, "not json");
        await TickAsync(factory);
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-address"])!, factory.Services, TextReader.Null, TextWriter.Null));
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        await TickAsync(factory);
        await TickAsync(factory);

        Assert.Empty(Options(factory).FrameAncestors);
        var row = await RowAsync(factory);
        Assert.Null(row.Pending);
        Assert.True(row.Saved.IsEmpty);
    }

    [Fact]
    public async Task Undoing_keeps_what_can_still_be_read_of_a_damaged_row()
    {
        var sample = new SampleSetting();
        using var factory = SampleFactory(sample);
        await TryOnTopAsync(factory, await AdminAsync(factory));
        await DamageAsync(factory, """{"saved":7,"formerCookieDomains":[".kept.example.com"],"formerHttp":7,"later":{"a":1}}""");
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        await TickAsync(factory);

        var row = await RowAsync(factory);
        Assert.Equal(["https://dash.example.com"], row.Saved.FrameAncestors);
        Assert.Equal([".kept.example.com"], row.FormerCookieDomains);
        Assert.True(row.Other!.ContainsKey("later"));
    }

    [Fact]
    public async Task A_row_that_was_readable_all_along_says_what_waits()
    {
        var sample = new SampleSetting();
        using var factory = SampleFactory(sample);
        var admin = await AdminAsync(factory);
        await TryOnTopAsync(factory, admin);
        // A whole row without a change, as another way to undo writes it, ends the wait.
        await DamageAsync(factory, """{"saved":{"frameAncestors":["https://other.example.com"]}}""");
        await TickAsync(factory);
        Assert.Equal(["https://other.example.com"], Options(factory).FrameAncestors);
        Assert.NotEqual("address.pending", (await TrySampleAsync(factory, admin, "three"))?.Code);
    }

    [Fact]
    public async Task Another_features_setting_is_tried_confirmed_and_undone_the_same_way()
    {
        var sample = new SampleSetting();
        using var factory = SampleFactory(sample);
        var admin = await AdminAsync(factory);
        await TickAsync(factory);
        Assert.Null(sample.Json);

        Assert.Null(await TrySampleAsync(factory, admin, "one"));
        Assert.Contains("one", sample.Json, StringComparison.Ordinal);
        Assert.Equal("address.pending", (await TrySampleAsync(factory, admin, "two"))!.Code);
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));

        Confirmed.Again(factory.Services, admin);
        Assert.Null(await TrySampleAsync(factory, admin, "two"));
        Assert.Contains("two", sample.Json, StringComparison.Ordinal);
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        sample.Fails = true;
        await TickAsync(factory);
        // The rest is undone even when the feature can't take its part back yet; it's asked again.
        Assert.Null((await RowAsync(factory)).Pending);
        Assert.Contains("one", await SampleRowAsync(factory), StringComparison.Ordinal);
        sample.Fails = false;
        await TickAsync(factory);
        Assert.Contains("one", sample.Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_features_setting_is_undone_before_a_late_start_reads_it()
    {
        using (var first = SampleFactory(new SampleSetting()))
        {
            Assert.Null(await TrySampleAsync(first, await AdminAsync(first), "bad"));
            Assert.NotNull(await SampleRowAsync(first));
        }

        SqliteConnection.ClearAllPools();
        var sample = new SampleSetting();
        using var second = SampleFactory(sample, Start.AddMinutes(2));
        Assert.Null(await SampleRowAsync(second));
        await TickAsync(second);
        Assert.Null(sample.Json);
        Assert.Single(await second.AuditAsync(AddressChanges.UndoAction));
    }

    [Fact]
    public async Task Fields_a_later_version_added_survive_changes_and_the_reset()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = AddressSettings.Section, Json = """{"localAddress":"https://192.0.2.1:8443"}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        });
        await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New }));
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-address"])!, factory.Services, TextReader.Null, TextWriter.Null));

        var row = await RowAsync(factory);
        Assert.True(row.Saved.IsEmpty);
        Assert.Equal("https://192.0.2.1:8443", row.Other!["localAddress"].GetString());
    }

    [Fact]
    public async Task A_request_is_judged_by_one_set_of_trusted_networks_throughout()
    {
        using var factory = Factory();
        // The service's own first look would otherwise replace the values set below.
        await TickAsync(factory);
        var options = Options(factory);
        var app = new Microsoft.AspNetCore.Builder.ApplicationBuilder(factory.Services);
        app.UseTrustedProxyMarker(options);
        app.UseTrustedProxies();
        app.Use(_ => http =>
        {
            options.Apply(AddressSnapshot.From(options.Compose, new AddressSettings { Saved = new AddressValues { TrustedProxyNetworks = ["10.8.0.1"] } }).Snapshot);
            Assert.Equal("10.9.0.1/32", TrustedProxy.Networks(http, options).Single().ToString());
            Assert.Equal("10.8.0.1/32", options.GetTrustedProxyNetworks().Single().ToString());
            return Task.CompletedTask;
        });
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = factory.Services };
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.9.0.1");
        await app.Build()(context);
    }

    [Theory]
    [InlineData("new.example.com", "10.9.0.1", "https", New, "yes")]
    [InlineData("old.example.com", "10.9.0.1", "https", Old, "host")]
    [InlineData("new.example.com", "10.9.0.1", "http", New, "https")]
    [InlineData("new.example.com", "10.77.0.1", "https", New, "proxy")]
    // A page elsewhere, though the proxy names the right host: another port, another scheme, or not saying.
    [InlineData("new.example.com", "10.9.0.1", "https", "https://new.example.com:4443", "host")]
    [InlineData("new.example.com", "10.9.0.1", "https", "http://new.example.com", "host")]
    [InlineData("new.example.com", "10.9.0.1", "https", "null", "host")]
    [InlineData("new.example.com", "10.9.0.1", "https", null, "host")]
    public async Task Confirming_takes_a_real_request_that_arrives_as_it_should(string host, string proxy, string proto, string? origin, string result)
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New }));
        var pending = (await RowAsync(factory)).Pending!;
        string? found = null;
        await using var scope = factory.Services.CreateAsyncScope();

        // The app's own pipeline for the headers, then the check the endpoint makes.
        var app = new Microsoft.AspNetCore.Builder.ApplicationBuilder(factory.Services);
        app.UseTrustedProxyMarker(Options(factory));
        app.UseTrustedProxies();
        app.Use(_ => http =>
        {
            found = AddressEndpoints.Problem(http, Options(factory), pending) ?? "yes";
            return Task.CompletedTask;
        });
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = "POST";
        context.Request.Headers.Origin = origin;
        context.Request.Scheme = "http";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);
        context.Connection.RemoteIpAddress = IPAddress.Parse(proxy);
        context.Request.Headers["X-Forwarded-Proto"] = proto;
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        await app.Build()(context);

        Assert.Equal(result, found);
    }

    [Fact]
    public async Task The_confirm_form_works_for_an_admin_at_the_new_address_only()
    {
        using var factory = new HomePortFactory();
        var user = await factory.AddUserAsync("address-form", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("address-co", GroupLevels.CoAdmin);
        await AdminAsync(factory);
        using var client = await factory.SignedInClientAsync(user);
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        await SaveAsync(factory, Confirmed.Caller(factory.Services, user), Set(new AddressValues { PublicUrl = "http://localhost" }), "localhost");
        var id = (await RowAsync(factory)).Pending!.Id;

        var page = await client.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct);
        Assert.Contains("Keep the new settings", page, StringComparison.Ordinal);
        var token = TokenIn(page);
        using (var forged = await client.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), Form(id, "x"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }

        using (var other = await factory.SignedInClientAsync(coAdmin))
        {
            other.DefaultRequestHeaders.Add("Origin", "http://localhost");
            // With a form token of their own, so only their group can stop them.
            var theirs = TokenIn(await other.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Ct));
            using var refused = await other.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), Form(id, theirs), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.NotNull((await RowAsync(factory)).Pending);
        }

        using var confirmed = await client.PostAsync(new Uri(AddressEndpoints.ConfirmPath, UriKind.Relative), Form(id, token), Ct);
        Assert.Equal("/admin/address?confirmed=yes", confirmed.Headers.Location!.ToString());
        Assert.Null((await RowAsync(factory)).Pending);
        Assert.Equal("http://localhost", Options(factory).PublicUrl);

        static string TokenIn(string html)
        {
            var match = System.Text.RegularExpressions.Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""");
            Assert.True(match.Success);
            return match.Groups[1].Value;
        }

        static FormUrlEncodedContent Form(string id, string token) => new([new("__RequestVerificationToken", token), new(AddressEndpoints.IdField, id)]);
    }

    [Theory]
    [InlineData("duckdns.org", true, false)]
    [InlineData("duckdns.org", false, true)]
    [InlineData("example.duckdns.org", false, false)]
    [InlineData("co.uk", true, true)]
    public void A_shared_cookie_domain_already_in_use_does_not_break_the_other_settings(string domain, bool inUse, bool refused) =>
        Assert.Equal(refused, AddressRules.CookieDomain(domain, inUse).Error is not null);

    [Fact]
    public void A_saved_shared_cookie_domain_stays_as_it_was()
    {
        var (snapshot, unusable) = AddressSnapshot.From(new AddressValues(), new AddressSettings { Saved = new AddressValues { CookieDomain = ".duckdns.org" } });

        Assert.Empty(unusable);
        Assert.Equal(".duckdns.org", snapshot.CookieDomain);
    }

    private HomePortFactory SharedFromCompose() => new()
    {
        DataFolder = _data.Path,
        Settings = [("HomePort:PublicUrl", "https://portal.duckdns.org"), ("HomePort:CookieDomain", ".duckdns.org")],
        TestServices = services => services.AddSingleton<TimeProvider>(new ManualTimers { StoppedAt = Start }),
    };

    [Fact]
    public async Task A_shared_cookie_domain_from_compose_goes_on_and_the_page_says_so()
    {
        using var factory = SharedFromCompose();
        var admin = await AdminAsync(factory);
        var user = await factory.AddUserAsync("shared-domain", GroupLevels.Admin);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://portal.duckdns.org"), AllowAutoRedirect = false });
        using (var signIn = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct))
        {
            signIn.EnsureSuccessStatusCode();
        }

        Assert.Equal(".duckdns.org", Options(factory).CookieDomain);
        Assert.Contains("The cookie domain .duckdns.org is shared with other people", await client.GetStringAsync(new Uri("/admin/address", UriKind.Relative), Ct), StringComparison.Ordinal);

        // Something else can still be changed, without accepting anything.
        var (error, check) = await SaveAsync(factory, admin, Set(new AddressValues { FrameAncestors = ["https://dash.example.com"] }, accept: false), "portal.duckdns.org");
        Assert.Null(error);
        Assert.Contains(check!.Notes, note => note.Contains(".duckdns.org is shared", StringComparison.Ordinal));
        Assert.Equal(".duckdns.org", Options(factory).CookieDomain);
    }

    [Fact]
    public async Task Going_back_to_a_shared_cookie_domain_from_compose_is_refused()
    {
        using var factory = SharedFromCompose();
        var admin = await AdminAsync(factory);
        // What an Admin saved over Compose's.
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings { Saved = new AddressValues { CookieDomain = string.Empty } }, Ct));
        await factory.Services.GetRequiredService<AddressChanges>().RefreshAsync(Ct);
        Assert.True(string.IsNullOrEmpty(Options(factory).CookieDomain));

        var (error, check) = await SaveAsync(factory, admin, new AddressEdit(new AddressValues(), new HashSet<string> { AddressRules.CookieDomainField }, false, true), "portal.duckdns.org");

        Assert.Equal(422, error?.Status);
        Assert.Contains("shared with other people", check!.Errors[AddressRules.CookieDomainField], StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(Options(factory).CookieDomain));
    }

    [Theory]
    [InlineData("publicUrl", "new.example.com")]
    [InlineData("publicUrl", "https://new.example.com/?a=1")]
    [InlineData("publicUrl", "https://old.example.com/typo")]
    [InlineData("publicUrl", "https://sonarr.example.com")]
    [InlineData("trustedProxyNetworks", "0.0.0.0/0")]
    [InlineData("trustedProxyNetworks", "::/0")]
    [InlineData("trustedProxyNetworks", "8.0.0.0/8")]
    [InlineData("trustedProxyNetworks", "0.0.0.0/1")]
    [InlineData("trustedProxyNetworks", "::ffff:0:0/96")]
    [InlineData("trustedProxyNetworks", "::ffff:0:0/97")]
    [InlineData("trustedProxyNetworks", "::fffe:0:0/95")]
    [InlineData("trustedProxyNetworks", "::ff00:0:0/88")]
    [InlineData("trustedProxyNetworks", "::/80")]
    [InlineData("trustedProxyNetworks", "::/64")]
    [InlineData("trustedProxyNetworks", "::/33")]
    [InlineData("trustedProxyNetworks", "proxy")]
    [InlineData("frameAncestors", "https://dash.example.com/path")]
    [InlineData("frameAncestors", "*")]
    [InlineData("cookieDomain", "com")]
    [InlineData("cookieDomain", "10.0.0.1")]
    [InlineData("cookieDomain", "ddns.net")]
    [InlineData("cookieDomain", "co.uk")]
    [InlineData("cookieDomain", "duckdns.org")]
    [InlineData("cookieDomain", ".other.com")]
    [InlineData("additionalHosts", "*.example.com")]
    [InlineData("additionalHosts", "https://a.example.com")]
    [InlineData("additionalHosts", "sonarr.example.com")]
    public async Task Values_that_cannot_work_or_trust_too_much_are_refused(string field, string value)
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "sonarr.example.com", BackendUrl = "http://10.0.0.5:8989" });
            await db.SaveChangesAsync(Ct);
        });

        var (error, check) = await SaveAsync(factory, admin, Set(new AddressValues
        {
            PublicUrl = field == "publicUrl" ? value : null,
            TrustedProxyNetworks = field == "trustedProxyNetworks" ? [value] : null,
            FrameAncestors = field == "frameAncestors" ? [value] : null,
            CookieDomain = field == "cookieDomain" ? value : null,
            AdditionalHosts = field == "additionalHosts" ? [value] : null,
        }));

        Assert.Equal(422, error!.Status);
        Assert.Equal([field], check!.Errors.Keys);
        Assert.Null((await RowAsync(factory)).Pending);
    }

    [Fact]
    public async Task A_wide_private_network_and_going_to_http_have_to_be_accepted()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        var values = new AddressValues { TrustedProxyNetworks = ["172.16.0.0/12"], PublicUrl = "http://old.example.com" };

        var (error, check) = await SaveAsync(factory, admin, Set(values, accept: false));
        Assert.Equal("address.warnings", error!.Code);
        Assert.Equal(2, check!.Warnings.Count);
        Assert.Null((await SaveAsync(factory, admin, Set(values))).Error);
    }

    [Fact]
    public async Task Moving_away_from_the_cookie_domain_needs_a_new_one()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);

        var (error, check) = await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = "https://home.other.org" }));
        Assert.Equal(422, error!.Status);
        Assert.Equal(["cookieDomain"], check!.Errors.Keys);
        Assert.Null((await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = "https://home.other.org", CookieDomain = "other.org" }))).Error);
        Assert.Equal(".other.org", Options(factory).CookieDomain);
    }

    [Fact]
    public async Task Only_an_admin_who_confirms_it_is_them_changes_anything()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory, stepUp: true);
        var edit = Set(new AddressValues { PublicUrl = New });

        Assert.Equal("stepup.needs-2fa", (await SaveAsync(factory, admin, edit)).Error!.Code);
        // A password alone doesn't do while a second factor is asked for.
        Confirmed.Again(factory.Services, admin);
        Assert.Equal("stepup.needs-2fa", (await SaveAsync(factory, admin, edit)).Error!.Code);
        Assert.Equal(403, (await SaveAsync(factory, await AdminAsync(factory, group: GroupLevels.CoAdmin), edit)).Error!.Status);

        // Without one it's needed.
        var confirmed = await AdminAsync(factory);
        Assert.Equal("stepup.needs-2fa", (await SaveAsync(factory, confirmed with { SessionId = "another-session" }, edit)).Error!.Code);
        Assert.Equal(Old, Options(factory).PublicUrl);
        Assert.Null((await SaveAsync(factory, confirmed, edit)).Error);
    }

    [Fact]
    public async Task Cookies_on_a_former_domain_are_expired()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await SaveAsync(factory, admin, Set(new AddressValues { CookieDomain = "" }));
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));

        await using var scope = factory.Services.CreateAsyncScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Host = new Microsoft.AspNetCore.Http.HostString("old.example.com");
        CompatCookies.Append(http, "shared", "value", Start.AddDays(1));

        var cookies = http.Response.Headers.SetCookie.ToArray();
        Assert.Equal(2, cookies.Length);
        Assert.Contains("domain=.example.com", cookies[0], StringComparison.Ordinal);
        Assert.Contains("1970", cookies[0], StringComparison.Ordinal);
        Assert.StartsWith("shared=value", cookies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", cookies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_command_goes_back_to_compose_and_a_running_homeport_notices()
    {
        using var factory = Factory();
        var admin = await AdminAsync(factory);
        await SaveAsync(factory, admin, Set(new AddressValues { PublicUrl = New }));
        Assert.Null(await ConfirmAsync(factory, admin, (await RowAsync(factory)).Pending!.Id));

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(AdminCommands.Parse(["reset-address"])!, factory.Services, TextReader.Null, output));
        Assert.Contains(Old, output.ToString(), StringComparison.Ordinal);
        await TickAsync(factory);

        Assert.Equal(Old, Options(factory).PublicUrl);
        Assert.Equal("command line", Assert.Single(await factory.AuditAsync(AddressChanges.ResetAction)).Username);
    }

    [Theory]
    [InlineData("not json", Old, "10.9.0.1/32")]
    [InlineData("""{"saved":{"publicUrl":"nonsense","trustedProxyNetworks":["10.8.0.1"]}}""", Old, "10.8.0.1/32")]
    [InlineData("""{"saved":{"publicUrl":"https://new.example.com","trustedProxyNetworks":["0.0.0.0/0"]}}""", New, "10.9.0.1/32")]
    [InlineData("""{"saved":null,"pending":null,"formerCookieDomains":null}""", Old, "10.9.0.1/32")]
    public async Task A_damaged_row_never_stops_startup(string json, string publicUrl, string network)
    {
        using (var first = Factory())
        {
            await first.UpdateAsync(async db =>
            {
                db.Settings.Add(new SettingsSection { Name = AddressSettings.Section, Json = json, Updated = DateTime.UtcNow });
                await db.SaveChangesAsync(Ct);
            });
        }

        SqliteConnection.ClearAllPools();
        using var second = Factory();
        Assert.Equal(publicUrl, Options(second).PublicUrl);
        Assert.Equal([network], Options(second).TrustedProxyNetworks);
    }

    [Theory]
    [InlineData("HomePort:AdditionalHosts:0", "https://wrong.example.com")]
    [InlineData("HomePort:FrameAncestors:0", "wrong value")]
    [InlineData("HomePort:TrustedProxyNetworks:0", "wrong")]
    public async Task A_bad_compose_value_stops_startup_even_behind_a_saved_one(string key, string value)
    {
        using (var first = Factory())
        {
            await first.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings
            {
                Saved = new AddressValues { AdditionalHosts = [], FrameAncestors = [], TrustedProxyNetworks = ["10.9.0.1"] },
            }, Ct));
        }

        SqliteConnection.ClearAllPools();
        using var second = new HomePortFactory { DataFolder = _data.Path, Settings = [("HomePort:PublicUrl", Old), (key, value)] };

        // Otherwise going back to Compose would break every request.
        var error = Record.Exception(() => second.Services.GetRequiredService<UnknownHosts>());
        Assert.Contains(key.Split(':')[1], error?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_never_makes_homeport_ask_less_often()
    {
        var staged = Path.Combine(_data.Path, "staged.db");
        using (var archive = new HomePortFactory())
        {
            await archive.UpdateAsync(db => db.Database.ExecuteSqlAsync($"VACUUM INTO {staged}", Ct));
        }

        var live = Path.Combine(_data.Path, "live.db");
        File.Copy(staged, live);
        await SaveAsync(staged, new StepUpSettings { Ask = false });
        var strict = new StepUpSettings { Hours = 2 };
        strict.Choose(ConfirmGroup.People, ConfirmChoice.EveryTime);
        await SaveAsync(live, strict);

        Assert.Contains("kept the stronger choices", PendingRestore.KeepConfirming(staged, live), StringComparison.Ordinal);
        var kept = await SettingsAsync();
        Assert.Equal((2, ConfirmChoice.EveryTime, ConfirmChoice.Follow), (kept.Hours, kept.ChoiceFor(ConfirmGroup.People), kept.ChoiceFor(ConfirmGroup.Apps)));
        Assert.Null(PendingRestore.KeepConfirming(staged, live));

        // The archive's stay where they're the stronger, and on a new install the defaults count.
        await SaveAsync(live, new StepUpSettings { Ask = false });
        Assert.Null(PendingRestore.KeepConfirming(staged, live));
        await SaveAsync(staged, new StepUpSettings { Ask = false });
        Assert.NotNull(PendingRestore.KeepConfirming(staged, null));
        Assert.True((await SettingsAsync()).Ask);

        static async Task SaveAsync(string path, StepUpSettings settings)
        {
            await using var db = Open(path);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, settings, Ct);
        }

        static HomePortDb Open(string path) => new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options);

        async Task<StepUpSettings> SettingsAsync()
        {
            await using var db = Open(staged);
            return await new SettingsStore(db, TimeProvider.System).GetAsync<StepUpSettings>(StepUpSettings.Section, Ct);
        }
    }

    [Fact]
    public async Task A_restore_keeps_this_installs_address_and_drops_the_archives()
    {
        var staged = Path.Combine(_data.Path, "staged.db");
        using (var archive = new HomePortFactory())
        {
            await archive.UpdateAsync(async db =>
            {
                await new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings { Saved = new AddressValues { PublicUrl = "https://archive.example.net" } }, Ct);
                await db.Database.ExecuteSqlAsync($"VACUUM INTO {staged}", Ct);
            });
        }

        var live = Path.Combine(_data.Path, "live.db");
        File.Copy(staged, live);
        await WriteAsync(live, new AddressSettings
        {
            Saved = new AddressValues { PublicUrl = "https://untried.example.com" },
            Pending = new PendingAddress { Id = "p", Previous = new AddressValues { PublicUrl = New } },
        });
        Assert.Contains("public address https://archive.example.net", PendingRestore.KeepAddress(staged, live), StringComparison.Ordinal);
        Assert.Equal((New, true), await ReadAsync(staged));

        Assert.Null(PendingRestore.KeepAddress(staged, live));
        PendingRestore.KeepAddress(staged, null);
        Assert.Equal((null, true), await ReadAsync(staged));

        // HomePort's own https goes with the server too: what it had, without a change nobody confirmed, or nothing.
        await WriteHttpsAsync(staged, "10.0.0.5");
        await WriteHttpsAsync(live, "192.168.1.10");
        PendingRestore.KeepAddress(staged, live);
        Assert.Equal("192.168.1.10", await HttpsAddressAsync(staged));
        await WriteAsync(live, new AddressSettings { Pending = new PendingAddress { Id = "p", Previous = new AddressValues(), Sections = [new SectionBefore { Section = HttpsSettings.Section, Json = "{}" }] } });
        PendingRestore.KeepAddress(staged, live);
        Assert.Null(await HttpsAddressAsync(staged));
        await WriteHttpsAsync(staged, "10.0.0.5");
        PendingRestore.KeepAddress(staged, null);
        Assert.Null(await HttpsAddressAsync(staged));

        static async Task WriteHttpsAsync(string path, string address)
        {
            await using var db = Open(path);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(HttpsSettings.Section, new HttpsSettings { State = HttpsState.Testing, Address = address }, Ct);
        }

        static async Task<string?> HttpsAddressAsync(string path)
        {
            await using var db = Open(path);
            return HttpsSettings.Parse((await db.Settings.FindAsync([HttpsSettings.Section], Ct))?.Json)!.Address;
        }

        static HomePortDb Open(string path) => new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={path};Pooling=False").Options);
        static async Task WriteAsync(string path, AddressSettings settings)
        {
            await using var db = Open(path);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, settings, Ct);
        }

        static async Task<(string?, bool)> ReadAsync(string path)
        {
            await using var db = Open(path);
            var (settings, _, _) = await AddressSettings.ReadAsync(db, Ct);
            _ = await db.Settings.AsNoTracking().ToListAsync(Ct);
            return (settings.Saved.PublicUrl, settings.Pending is null);
        }
    }
}
