using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
        return new CurrentUser(user.Id, user.Username, group, null);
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
        await SaveAsync(factory, admin, Set(new AddressValues { AdditionalHosts = [] }));
        id = (await RowAsync(factory)).Pending!.Id;
        Clock(factory).Advance(AddressSettings.ConfirmWithin);
        Assert.Equal("address.expired", (await ConfirmAsync(factory, admin, id))!.Code);
        await TickAsync(factory);
        Assert.Equal(["old.example.com"], Options(factory).AdditionalHosts);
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

    [Theory]
    [InlineData("new.example.com", "10.9.0.1", "https", "yes")]
    [InlineData("old.example.com", "10.9.0.1", "https", "host")]
    [InlineData("new.example.com", "10.9.0.1", "http", "https")]
    [InlineData("new.example.com", "10.77.0.1", "https", "proxy")]
    public async Task Confirming_takes_a_real_request_that_arrives_as_it_should(string host, string proxy, string proto, string result)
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
        await SaveAsync(factory, new CurrentUser(user.Id, user.Username, GroupLevels.Admin, null), Set(new AddressValues { PublicUrl = "http://localhost" }), "localhost");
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
    [InlineData("publicUrl", "new.example.com")]
    [InlineData("publicUrl", "https://new.example.com/?a=1")]
    [InlineData("publicUrl", "https://sonarr.example.com")]
    [InlineData("trustedProxyNetworks", "0.0.0.0/0")]
    [InlineData("trustedProxyNetworks", "::/0")]
    [InlineData("trustedProxyNetworks", "8.0.0.0/8")]
    [InlineData("trustedProxyNetworks", "0.0.0.0/1")]
    [InlineData("trustedProxyNetworks", "::ffff:0:0/96")]
    [InlineData("trustedProxyNetworks", "::ffff:0:0/97")]
    [InlineData("trustedProxyNetworks", "proxy")]
    [InlineData("frameAncestors", "https://dash.example.com/path")]
    [InlineData("frameAncestors", "*")]
    [InlineData("cookieDomain", "com")]
    [InlineData("cookieDomain", "10.0.0.1")]
    [InlineData("cookieDomain", "ddns.net")]
    [InlineData("cookieDomain", "co.uk")]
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
        Assert.Equal(403, (await SaveAsync(factory, await AdminAsync(factory, group: GroupLevels.CoAdmin), edit)).Error!.Status);
        Assert.Equal(Old, Options(factory).PublicUrl);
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
        PendingRestore.KeepAddress(staged, live);
        Assert.Equal((New, true), await ReadAsync(staged));

        PendingRestore.KeepAddress(staged, null);
        Assert.Equal((null, true), await ReadAsync(staged));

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

    [Fact]
    public async Task The_api_needs_high_risk_and_leaves_confirming_to_a_person()
    {
        using var factory = new HomePortFactory();
        var owner = await factory.AddUserAsync("address-api", GroupLevels.Admin);
        var normal = await TokenAsync(factory, owner, AgentScopes.Read, AgentScopes.ConfigApply);
        var high = await TokenAsync(factory, owner, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        using var client = factory.AnonymousClient();

        using var read = await SendAsync(client, HttpMethod.Get, normal);
        var etag = read.Headers.ETag!.ToString();
        Assert.Equal("compose", (await JsonAsync(read)).GetProperty("publicUrl").GetProperty("source").GetString());
        using var refused = await SendAsync(client, HttpMethod.Patch, normal, """{"frameAncestors":["https://a.example.com"]}""");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var stale = await SendAsync(client, HttpMethod.Patch, high, """{"frameAncestors":["https://a.example.com"]}""", "\"stale\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var invalid = await SendAsync(client, HttpMethod.Patch, high, """{"useCompose":["everything"]}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var changed = await SendAsync(client, HttpMethod.Patch, high, """{"frameAncestors":["https://a.example.com"]}""", etag);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var view = await JsonAsync(changed);
        Assert.Equal("saved", view.GetProperty("frameAncestors").GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Object, view.GetProperty("pending").ValueKind);
        Assert.Equal(["https://a.example.com"], Options(factory).FrameAncestors);
        using var second = await SendAsync(client, HttpMethod.Patch, high, """{"useCompose":["frameAncestors"]}""");
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> TokenAsync(HomePortFactory factory, User owner, params string[] scopes)
    {
        var token = ApiTokenRules.Generate();
        await factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "address", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        });
        return token;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string token, string? body = null, string? etag = null)
    {
        var request = AdminApi.AdminApiTests.Request(method, "/api/admin/v1/address", token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return client.SendAsync(request, Ct);
    }
}
