using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.Gate;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Https;

/// <summary>HomePort's own https as the way in: what has to work first, the redirect, HSTS, the ways back and the alerts.</summary>
public sealed partial class EdgeTests
{
    private const string Home = "192.168.1.10";
    private const string AtHome = "192.168.1.50";
    private const string Hsts = "Strict-Transport-Security";

    [Fact]
    public async Task It_only_turns_on_once_everything_works_and_is_confirmed_over_itself()
    {
        await StartAsync();
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        var testing = await SavedAsync();
        var on = new HttpsEdit(HttpsState.On, _https, _redirect, testing.Address, testing.LocalAddress, testing.Version(), HasTunnel: false, OverIt: true);

        // Nothing is skipped: the question about tunnels, a certificate, the sign-in at home, or being there over https.
        Assert.Equal("validation", (await SaveAsync(admin, on with { HasTunnel = null }))?.Code);
        Assert.Equal("validation", (await SaveAsync(admin, on with { HasTunnel = true, Tunnels = " " }))?.Code);
        Assert.Equal("validation", (await SaveAsync(admin, on with { LocalAddress = null }))?.Code);
        Assert.Equal("https.not-tested", (await SaveAsync(admin, on with { RedirectPort = FreePort() }))?.Code);
        Assert.Contains("valid certificate", (await SaveAsync(admin, on))!.Message, StringComparison.Ordinal);
        await AddCertificateAsync("wildcard", "*.example.com");
        var noSignIn = await SaveAsync(admin, on);
        Assert.Equal("https.not-ready", noSignIn?.Code);
        Assert.Contains($"https://{Home}:{_https}", noSignIn!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("valid certificate", noSignIn.Message, StringComparison.Ordinal);
        await SignInAtHomeAsync();
        Assert.Equal("https.not-ready", (await SaveAsync(admin, on with { OverIt = false }))?.Code);
        Assert.Equal(HttpsState.Testing, (await SavedAsync()).State);

        foreach (var secondStep in new[] { true, false })
        {
            await AskAsync(secondStep);
            Assert.StartsWith("stepup.", (await SaveAsync(admin, on, confirmed: false))?.Code, StringComparison.Ordinal);
        }

        Assert.Equal(HttpsState.Testing, (await SavedAsync()).State);
        Assert.Null(await SaveAsync(admin, on));
        Assert.Equal(HttpsState.On, Listeners.Settings.State);
        await PublicTrustAsync();

        // Still being tried: people are sent there, but no browser is told to remember it.
        Assert.Equal((HttpStatusCode.TemporaryRedirect, $"https://{Portal}/a%20b?c=%2Fd"), await PlainAsync(Portal, "/a%20b?c=%2Fd"));
        Assert.False(await SendsHstsAsync(Portal));

        // Through the old proxy it proves nothing; over itself it does, without asking a new session for anything more.
        await AskAsync(secondStep: true);
        using var client = Client(out _);
        var (cookies, token) = await SignedInAsync(client, admin);
        Assert.Equal("not-own-https", await ConfirmAsync(null, cookies, token));
        Assert.Equal("yes", await ConfirmAsync(client, cookies, token));
        Assert.Equal(HttpsState.On, (await SavedAsync()).State);
        Assert.True(await SendsHstsAsync(Portal));

        // Going back is tried too, and shows nothing over the https that stops being the way in.
        var saved = await SavedAsync();
        var back = on with { State = HttpsState.Testing, Seen = saved.Version() };
        Assert.StartsWith("stepup.", (await SaveAsync(admin, back, confirmed: false))?.Code, StringComparison.Ordinal);
        await AskAsync(secondStep: false);
        Assert.Null(await SaveAsync(admin, back));
        await AskAsync(secondStep: true);
        Assert.False(await SendsHstsAsync(Portal));
        using var again = Client(out _);
        Assert.Equal("own-https", await ConfirmAsync(again, cookies, token));
        Assert.Equal("yes", await ConfirmAsync(null, cookies, token));
        Assert.Equal((HttpsState.Testing, HttpStatusCode.ServiceUnavailable), ((await SavedAsync()).State, (await PlainAsync(Portal, "/")).Status));
    }

    [Fact]
    public async Task Not_confirmed_it_goes_back_to_testing()
    {
        await StartAsync();
        await AddCertificateAsync("wildcard", "*.example.com");
        await SignInAtHomeAsync();
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        var testing = await SavedAsync();
        Assert.Null(await SaveAsync(admin, new HttpsEdit(HttpsState.On, _https, _redirect, testing.Address, testing.LocalAddress, testing.Version(), HasTunnel: true, Tunnels: "192.168.1.20", OverIt: true)));
        await _factory.UpdateAsync(async db =>
        {
            var (settings, _, _) = await AddressSettings.ReadAsync(db, Ct);
            settings.Pending!.Until = DateTime.UtcNow.AddMinutes(-1);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, settings, Ct);
        });
        var changes = _factory.Services.GetRequiredService<AddressChanges>();
        await changes.RefreshAsync(Ct);
        await changes.TickAsync(read: true, Ct);
        Assert.Equal((HttpsState.Testing, HttpsState.Testing), (Listeners.Settings.State, (await SavedAsync()).State));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PlainAsync(Portal, "/")).Status);
    }

    [Fact]
    public async Task A_sign_in_at_home_only_counts_for_an_admin_who_needs_nothing_else_at_that_address_and_not_for_long()
    {
        await StartAsync();
        await SignInAtHomeAsync();
        await _factory.UpdateAsync(db => db.Settings.Where(s => s.Name == HomeSignInProofs.Section).ExecuteDeleteAsync(Ct));
        Assert.True(await CountsAsync());
        var entry = await _factory.QueryAsync(db => db.AuditLog.AsNoTracking().SingleAsync(e => e.Action == LocalAccount.UsedAction, Ct));
        Assert.EndsWith(" at=" + Home, entry.Detail, StringComparison.Ordinal);

        async Task ChangeAsync(Action<AuditEntry> change) => await _factory.UpdateAsync(async db =>
        {
            var row = await db.AuditLog.SingleAsync(e => e.Id == entry.Id, Ct);
            (row.Time, row.Detail, row.Action) = (entry.Time, entry.Detail, entry.Action);
            change(row);
            await db.SaveChangesAsync(Ct);
        });
        foreach (var change in new Action<AuditEntry>[]
        {
            row => row.Time -= TimeSpan.FromDays(8), row => row.Detail = "method=local-account ip=192.168.1.50", row => row.Detail = "method=local ip=192.168.1.50 at=192.168.1.100",
            row => (row.Action, row.Detail) = ("signin.ok", $"method=ldap ip=192.168.1.50 at={Home}"), row => row.Action = "signin.failed",
        })
        {
            await ChangeAsync(change);
            Assert.False(await CountsAsync());
        }

        await ChangeAsync(_ => { });
        Assert.True(await CountsAsync());
        await _factory.UpdateAsync(db => db.Users.Where(u => u.IsLocalAccount).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true), Ct));
        Assert.False(await CountsAsync());
        await _factory.UpdateAsync(db => db.Users.Where(u => u.IsLocalAccount).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, false).SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));
        Assert.False(await CountsAsync());

        async Task<bool> CountsAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return (await HttpsReadiness.ReadAsync(scope.ServiceProvider, await SavedAsync(), true, Ct)).Single(step => step.Title.Contains("at home", StringComparison.Ordinal)).Done;
        }
    }

    [Fact]
    public async Task On_plain_http_sends_known_names_to_https_and_only_trusted_certificates_make_browsers_insist()
    {
        await using var backend = await GateBackend.StartAsync();
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = App, BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await AddCertificateAsync("wildcard", "*.example.com");
        await SetAsync(HttpsState.On);
        await UntilAsync(status => status is { Https: true, Redirect: true });

        Assert.Equal((HttpStatusCode.TemporaryRedirect, $"https://{App}/x?y=1"), await PlainAsync(App, "/x?y=1"));
        Assert.Equal((HttpStatusCode.TemporaryRedirect, $"https://{Portal}//other.example.net/x"), await PlainAsync(Portal, "//other.example.net/x"));
        Assert.Equal((HttpStatusCode.NotFound, null), await PlainAsync("other.example.net", "/"));
        Assert.Equal((HttpStatusCode.NotFound, null), await PlainAsync(Home, "/"));

        const string Wants = "/?h=Strict-Transport-Security:max-age%3D31536000";
        Assert.False(await SendsHstsAsync(Portal));
        Assert.False(await SendsHstsAsync(App, Wants));
        await PublicTrustAsync();
        Assert.True(await SendsHstsAsync(Portal));
        // An app's own wish counts; HomePort's isn't put on apps.
        Assert.True(await SendsHstsAsync(App, Wants));
        Assert.False(await SendsHstsAsync(App));
        Assert.False(await SendsHstsAsync(Portal, "/signin", Home, AtHome));
    }

    [Fact]
    public async Task On_with_its_certificate_gone_there_are_still_two_ways_in()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        await SetAsync(HttpsState.On);
        await UntilAsync(status => status is { Https: true, Redirect: true });

        // As after restoring a backup on another server: the database knows the certificate, the key isn't there.
        foreach (var file in Directory.GetFiles(_factory.Services.GetRequiredService<CertificateFiles>().Folder))
        {
            File.Delete(file);
        }

        await SetAsync(HttpsState.Off);
        await UntilAsync(status => status == EdgeStatus.Closed);
        await SetAsync(HttpsState.On);
        await UntilAsync(status => status is { Https: true, Redirect: true });
        await SignInAtHomeAsync();
        await HttpWorksAsync();
        Assert.False(await SendsHstsAsync(Portal));
    }

    [Fact]
    public async Task Whoever_comes_from_a_tunnel_an_admin_named_is_unknown()
    {
        await SetAsync(HttpsState.Testing);
        await UntilAsync(status => status.Https);
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        var before = await SavedAsync();
        var edit = new HttpsEdit(HttpsState.Testing, _https, _redirect, before.Address, before.LocalAddress, before.Version(), HasTunnel: true, Tunnels: "192.168.1.60, ::ffff:192.168.1.61");
        Assert.Equal("validation", (await SaveAsync(admin, edit with { Tunnels = "tunnel.example.com" }))?.Code);
        Assert.Equal("validation", (await SaveAsync(admin, edit with { Tunnels = string.Join(' ', Enumerable.Range(1, 21).Select(i => $"192.168.1.{i}")) }))?.Code);
        Assert.StartsWith("stepup.", (await SaveAsync(admin, edit, confirmed: false))?.Code, StringComparison.Ordinal);
        Assert.StartsWith("stepup.", (await SaveAsync(admin, edit with { RedirectPort = FreePort() }, confirmed: false))?.Code, StringComparison.Ordinal);
        Assert.Null(await SaveAsync(admin, edit));
        Assert.Equal(["192.168.1.60", "192.168.1.61"], (await SavedAsync()).Tunnels!);

        using var client = Client(out _);
        foreach (var (peer, why) in new (string, UnknownPeer?)[] { ("192.168.1.60", UnknownPeer.Tunnel), ("192.168.1.61", UnknownPeer.Tunnel), (AtHome, null) })
        {
            using var response = await client.SendAsync(Get(Portal, "/signin", peer: peer), Ct);
            var seen = _factory.Services.GetRequiredService<SeenVisitors>().Latest().Select(one => one.Visitor).First(one => one.Peer == peer);
            Assert.Equal((why, why is null), (seen.Why, seen.AtHome));
            using var home = await client.SendAsync(Get(Portal, "/signin", host: Home, peer: peer), Ct);
            Assert.Equal(why is null ? HttpStatusCode.OK : HttpStatusCode.NotFound, home.StatusCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_address_an_admin_gets_in_from_cant_become_a_tunnel(bool on)
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        await StartAsync();
        await SignInAtHomeAsync();
        await SetAsync(on ? HttpsState.On : HttpsState.Testing);
        await UntilAsync(status => status is { Https: true, Redirect: true });
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct));
        var before = await SavedAsync();
        var edit = new HttpsEdit(HttpsState.On, _https, _redirect, before.Address, before.LocalAddress, before.Version(), HasTunnel: true, Tunnels: "192.168.1.20 " + AtHome, OverIt: true);

        // Turned on together with it, or added later. The mapped spelling is the same address.
        Assert.Equal("https.tunnel-is-home", (await SaveAsync(admin, edit))?.Code);
        Assert.Equal("https.tunnel-is-home", (await SaveAsync(admin, edit with { Tunnels = "::ffff:" + AtHome }))?.Code);
        Assert.Equal("https.tunnel-is-you", (await SaveAsync(admin, edit with { Tunnels = "192.168.1.20", You = "192.168.1.20" }))?.Code);

        // The router, only once that's ticked, and not for another address than the one that was ticked.
        foreach (var router in new[] { "192.168.1.1", "192.168.1.254" })
        {
            Assert.Equal("https.tunnel-is-router", (await SaveAsync(admin, edit with { Tunnels = router }))?.Code);
            Assert.Equal("https.tunnel-is-router", (await SaveAsync(admin, edit with { Tunnels = router, RouterAccepted = "192.168.1.2" }))?.Code);
        }

        Assert.Equal(before.Version(), (await SavedAsync()).Version());
        Assert.Null(await SaveAsync(admin, edit with { Tunnels = "192.168.1.20 192.168.1.1", RouterAccepted = "192.168.1.1", You = "192.168.1.30" }));
        Assert.Equal(["192.168.1.20", "192.168.1.1"], (await SavedAsync()).Tunnels!);

        // The way in is still there.
        using var client = Client(out _);
        using var home = await client.SendAsync(Get(Portal, "/signin", host: Home, peer: AtHome), Ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
    }

    [Fact]
    public async Task It_says_so_when_the_way_in_at_home_is_gone()
    {
        await StartAsync();
        await SignInAtHomeAsync();
        await _factory.UpdateAsync(db => db.AuditLog.Where(e => e.Action == LocalAccount.UsedAction).ExecuteUpdateAsync(e => e.SetProperty(x => x.Time, DateTime.UtcNow.AddDays(-60)), Ct));
        Assert.Null(await LostAsync(_ => { }));

        // Before anything was kept, the audit log is what shows it. And once that's cleaned up, what was kept.
        var kept = await _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<HomeSignInProofs>(HomeSignInProofs.Section, Ct));
        Assert.Equal((Home, AtHome), (Assert.Single(kept.Latest).At, kept.Latest[0].From));
        await KeepAsync(new HomeSignInProofs());
        Assert.Null(await LostAsync(_ => { }));
        await _factory.UpdateAsync(db => db.AuditLog.ExecuteDeleteAsync(Ct));
        Assert.NotNull(await LostAsync(_ => { }));
        kept.Latest[0] = kept.Latest[0] with { Time = DateTime.UtcNow.AddYears(-3) };
        await KeepAsync(kept);
        Assert.Null(await LostAsync(_ => { }));
        foreach (var (disabled, group) in new[] { (true, GroupLevels.Admin), (false, GroupLevels.CoAdmin), (false, GroupLevels.Admin) })
        {
            await _factory.UpdateAsync(db => db.Users.Where(u => u.IsLocalAccount).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, disabled).SetProperty(x => x.GroupId, group), Ct));
            Assert.Equal(disabled || group != GroupLevels.Admin, await LostAsync(_ => { }) is not null);
        }

        Assert.Contains("192.168.1.77", await LostAsync(settings => settings.LocalAddress = "192.168.1.77"), StringComparison.Ordinal);
        Assert.NotNull(await LostAsync(settings => settings.Tunnels = [AtHome]));

        // The last one that's known, however long ago.
        var admin = await _factory.AddUserAsync("https-admin", GroupLevels.Admin);
        await SetAsync(HttpsState.On);
        var saved = await SavedAsync();
        Assert.Equal("https.tunnel-is-home", (await SaveAsync(admin, new HttpsEdit(HttpsState.On, saved.Port, saved.RedirectPort, saved.Address, saved.LocalAddress, saved.Version(), HasTunnel: true, Tunnels: AtHome)))?.Code);

        async Task KeepAsync(HomeSignInProofs proofs) =>
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(HomeSignInProofs.Section, proofs, Ct));

        async Task<string?> LostAsync(Action<HttpsSettings> change)
        {
            var settings = await SavedAsync();
            settings.State = HttpsState.On;
            change(settings);
            await using var scope = _factory.Services.CreateAsyncScope();
            return (await HttpsReadiness.WayInAsync(scope.ServiceProvider, settings, Ct)).Lost;
        }
    }

    [Fact]
    public async Task The_public_address_stays_an_https_one_while_https_is_on()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        async Task<bool> RefusedAsync(string url)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var check = await AddressRules.CheckAsync(scope.ServiceProvider, _factory.Services.GetRequiredService<HomePortOptions>(), new AddressValues { PublicUrl = url }, Portal, null,
                _factory.Services.GetRequiredService<HomePortOptions>().Address, Ct);
            return check.Errors.TryGetValue(AddressRules.PublicUrlField, out var error) && error.Contains("Turn HTTPS off first", StringComparison.Ordinal);
        }

        Assert.False(await RefusedAsync("http://" + Portal));
        await SetAsync(HttpsState.On);
        Assert.True(await RefusedAsync("http://" + Portal));
        Assert.True(await RefusedAsync("http://home.example.com"));
        Assert.True(await RefusedAsync(string.Empty));
        Assert.False(await RefusedAsync("https://home.example.com"));
    }

    [Fact]
    public async Task A_certificate_that_runs_out_or_cant_be_used_is_said_once_while_https_is_on()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        await AddCertificateAsync("portal", Portal);
        await ChoicesAsync(settings => settings.Choices[Portal] = "portal");
        async Task<List<string>> LookAsync(double days)
        {
            var before = await _factory.QueryAsync(db => db.AuditLog.MaxAsync(e => (long?)e.Id, Ct)) ?? 0;
            await using var scope = _factory.Services.CreateAsyncScope();
            for (var i = 0; i < 2; i++)
            {
                await CertificateWatch.RunAsync(scope.ServiceProvider, DateTime.UtcNow.AddDays(days), Ct);
            }

            return await _factory.QueryAsync(db => db.AuditLog.Where(e => e.Id > before).OrderBy(e => e.Id).Select(e => e.Action + ": " + e.Detail).ToListAsync(Ct));
        }

        await SetAsync(HttpsState.Testing);
        Assert.Empty(await LookAsync(0));
        await SetAsync(HttpsState.On);
        Assert.Empty(await LookAsync(0));
        foreach (var (left, said) in new[] { (31, false), (30, true), (20, false), (14, true), (7, true), (1, true) })
        {
            var found = await LookAsync(90 - left + 0.5);
            Assert.Equal(said ? 1 : 0, found.Count(text => text.StartsWith(CertificateWatch.ExpiringAction, StringComparison.Ordinal) && text.Contains("'portal'", StringComparison.Ordinal)));
        }

        // Its key is gone: the wildcard takes over, although an Admin chose the other one. Both are named.
        var portal = (await CertificatesAsync()).Find("portal")!;
        File.Delete(Path.Combine(_factory.Services.GetRequiredService<CertificateFiles>().Folder, portal.Current!.File + ".key"));
        var gone = Assert.Single(await LookAsync(0));
        Assert.StartsWith(CertificateWatch.UnusableAction, gone, StringComparison.Ordinal);
        Assert.Contains("'wildcard'", gone, StringComparison.Ordinal);
        Assert.Contains("'portal'", gone, StringComparison.Ordinal);

        // Rigging renews its own.
        await ChoicesAsync(settings =>
        {
            settings.Items.RemoveAll(item => item.Id == "portal");
            settings.Choices.Clear();
            settings.Items[0].Owner = "rigging";
        });
        Assert.Empty(await LookAsync(85));
        await ChoicesAsync(settings => settings.Items.Clear());
        Assert.Contains($"no certificate for {Portal}", Assert.Single(await LookAsync(0)), StringComparison.Ordinal);

        var alerts = _factory.Services.GetRequiredService<SecurityAlertWatcher>();
        await alerts.ScanAsync(Ct);
        await _factory.UpdateAsync(db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = CertificateWatch.UnusableAction, Detail = "There's no certificate for portal.example.com" });
            db.AuditLog.Add(new AuditEntry { Time = DateTime.UtcNow, Action = CertificateWatch.ExpiringAction, Detail = "The certificate 'wildcard' is valid until then" });
            return db.SaveChangesAsync(Ct);
        });
        Assert.Equal(2, (await alerts.ScanAsync(Ct)).Count(alert => alert is { Event: SecurityEvent.Certificate, Always: true }));
    }

    [Fact]
    public async Task Moving_to_a_name_without_a_valid_certificate_warns_while_https_is_on()
    {
        await AddCertificateAsync("wildcard", "*.example.com");
        async Task<bool> WarnsAsync(string url)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var check = await AddressRules.CheckAsync(scope.ServiceProvider, _factory.Services.GetRequiredService<HomePortOptions>(), new AddressValues { PublicUrl = url }, Portal, null,
                _factory.Services.GetRequiredService<HomePortOptions>().Address, Ct);
            Assert.Empty(check.Errors);
            return check.Warnings.Exists(text => text.Contains("HomePort's own HTTPS", StringComparison.Ordinal));
        }

        Assert.False(await WarnsAsync("https://portal.example.net"));
        await SetAsync(HttpsState.On);
        Assert.True(await WarnsAsync("https://portal.example.net"));
        Assert.False(await WarnsAsync("https://home.example.com"));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)")]
    private static partial Regex FormToken();

    private Task<CertificateSettings> CertificatesAsync() =>
        _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<CertificateSettings>(CertificateSettings.Section, Ct));

    private async Task ChoicesAsync(Action<CertificateSettings> change)
    {
        await _factory.UpdateAsync(async db =>
        {
            var store = new SettingsStore(db, TimeProvider.System);
            var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, Ct);
            change(settings);
            await store.SaveAsync(CertificateSettings.Section, settings, Ct);
        });
        Listeners.CertificatesChanged();
    }

    // As if the test's authority were one every browser trusts.
    private async Task PublicTrustAsync()
    {
        await ChoicesAsync(settings => settings.Items.ForEach(item => (item.Current!.Trust, item.Current.Chain) = (CertificateTrust.Public, item.Current.Chain + "-public")));
        var until = Environment.TickCount64 + (long)Guard.TotalMilliseconds;
        while (_factory.Services.GetRequiredService<EdgeCertificates>().For(Portal)?.Facts.Trust != CertificateTrust.Public)
        {
            Assert.True(Environment.TickCount64 < until, "The certificate wasn't read again.");
            await Task.Delay(20, Ct);
        }
    }

    private async Task<bool> SendsHstsAsync(string name, string path = "/signin", string? host = null, string? peer = null)
    {
        using var client = Client(out _);
        using var response = await client.SendAsync(Get(name, path, host: host, peer: peer), Ct);
        return response.Headers.Contains(Hsts);
    }

    private async Task<(HttpStatusCode Status, string? Location)> PlainAsync(string host, string path)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Guard };
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://127.0.0.1:{_redirect}{path}"));
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, Ct);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains(Hsts));
        return (response.StatusCode, response.Headers.TryGetValues("Location", out var location) ? location.Single() : null);
    }

    // The Local account's form, at the server's own address, from a device at home.
    private async Task SignInAtHomeAsync()
    {
        const string Password = "a long example password";
        var secret = Totp.NewSecret();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            Assert.Null(await AdminWrite.RunAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), async () =>
                (await LocalAccount.SaveAsync(AdminCall.ForCommandLine(scope.ServiceProvider), "local-admin", Password, secret, null, null, Ct)).Error, Ct));
        }

        using var client = Client(out _);
        using var page = await client.SendAsync(Get(Portal, LocalAccount.SignInPath, host: Home, peer: AtHome), Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var form = Get(Portal, LocalAccount.SignInPath, host: Home, peer: AtHome);
        form.Method = HttpMethod.Post;
        form.Headers.Add("Cookie", Cookies(page));
        form.Headers.Add("Origin", "https://" + Home);
        form.Content = new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", FormToken().Match(await page.Content.ReadAsStringAsync(Ct)).Groups[1].Value), new("_handler", "signin-local"),
            new("Username", "local-admin"), new("Password", Password), new("Code", Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow))),
        ]);
        using var signedIn = await client.SendAsync(form, Ct);
        Assert.Contains("__Host-", Cookies(signedIn), StringComparison.Ordinal);
        Assert.Equal(1, await _factory.QueryAsync(db => db.AuditLog.CountAsync(e => e.Action == LocalAccount.UsedAction, Ct)));
    }

    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", response.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(cookie => cookie.Split(';')[0]) : []);

    private static async Task<(string Cookies, string Token)> SignedInAsync(HttpClient client, User user)
    {
        using var signedIn = await client.SendAsync(Get(Portal, $"/test/signin?user={user.Id}", peer: "203.0.113.7"), Ct);
        var cookies = Cookies(signedIn);
        using var request = Get(Portal, "/admin/tabs", peer: "203.0.113.7");
        request.Headers.Add("Cookie", cookies);
        using var page = await client.SendAsync(request, Ct);
        return ($"{cookies}; {Cookies(page)}", FormToken().Match(await page.Content.ReadAsStringAsync(Ct)).Groups[1].Value);
    }

    /// <param name="client">Over HomePort's own https; null for the old way, through the proxy.</param>
    private async Task<string> ConfirmAsync(HttpClient? client, string cookies, string token)
    {
        using var proxy = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Guard };
        var id = (await _factory.QueryAsync(async db => await AddressSettings.ReadAsync(db, Ct))).Settings.Pending!.Id;
        var path = AddressEndpoints.ConfirmPath;
        for (var round = 0; ; round++)
        {
            using var request = client is null ? new HttpRequestMessage(HttpMethod.Post, new Uri(HttpPorts[0], path)) : Get(Portal, path, peer: "203.0.113.7");
            request.Method = HttpMethod.Post;
            if (client is null)
            {
                request.Headers.Host = Portal;
                request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.250.80.1");
                request.Headers.Add("X-Forwarded-Proto", "https");
                request.Headers.Add("X-Forwarded-For", "203.0.113.7");
            }

            request.Headers.Add("Origin", "https://" + Portal);
            request.Headers.Add("Cookie", cookies);
            request.Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), new(AddressEndpoints.IdField, id)]);
            using var response = await (client ?? proxy).SendAsync(request, Ct);
            var to = response.Headers.Location!.ToString();
            if (response.StatusCode == HttpStatusCode.TemporaryRedirect && round == 0)
            {
                path = to;
                continue;
            }

            return to.Split('=')[^1];
        }
    }
}
