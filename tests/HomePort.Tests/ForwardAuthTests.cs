using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>HomePort with a public URL, one protected host and a clock the tests move, shared by <see cref="ForwardAuthTests"/>.</summary>
public sealed class ForwardAuthFixture : IDisposable
{
    public const string PublicUrl = "https://portal.example.com";
    public const string ProtectedHost = "sonarr.example.com";

    public ForwardAuthFixture()
    {
        Lookups = new FakeHostNameLookups(Clock);
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", PublicUrl)],
            ConfigureServices = services => services.AddSingleton<TimeProvider>(Clock).AddSingleton<HostNameLookups>(Lookups),
        };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var scope = Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(GateSettings.Section, new GateSettings { Hosts = [ProtectedHost] }).GetAwaiter().GetResult();
    }

    internal ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

    internal FakeHostNameLookups Lookups { get; }

    public HomePortFactory Factory { get; }

    /// <summary>Sends cookies only when a test adds them, like a proxy's sub-request.</summary>
    public HttpClient Client { get; }

    public void Dispose()
    {
        Client.Dispose();
        Factory.Dispose();
    }
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Answers host names from <see cref="Answers"/> instead of DNS and records every lookup.</summary>
internal sealed class FakeHostNameLookups(TimeProvider time) : HostNameLookups(time)
{
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public System.Collections.Concurrent.ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>When set, lookups of names starting with <c>slow</c> wait for it.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Names whose lookup times out.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, bool> TimingOut { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names DNS says don't exist.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, bool> NotFound { get; } = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken)
    {
        Calls.Enqueue(name);
        if (Hold is { } hold && name.StartsWith("slow", StringComparison.Ordinal))
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        if (TimingOut.ContainsKey(name))
        {
            throw new OperationCanceledException("synthetic timeout");
        }

        if (NotFound.ContainsKey(name))
        {
            throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
        }

        return Answers.TryGetValue(name, out var address) ? [IPAddress.Parse(address)] : [];
    }
}

public sealed class ForwardAuthTests(ForwardAuthFixture fixture) : IClassFixture<ForwardAuthFixture>
{
    private const string Proxy = "127.0.0.1";
    private const string ClientIp = "10.20.30.40";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    // compatibility.md §A item 11: thresholds 0, 3 and 4, the browser's cookie, Host, X-Real-IP, X-Forwarded-For and -Proto.
    [Theory]
    [InlineData(GroupLevels.Admin, 0, HttpStatusCode.OK)]
    [InlineData(GroupLevels.Admin, 4, HttpStatusCode.OK)]
    [InlineData(GroupLevels.CoAdmin, 0, HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.PowerUser, 0, HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.PowerUser, 3, HttpStatusCode.OK)]
    [InlineData(GroupLevels.PowerUser, 4, HttpStatusCode.OK)]
    [InlineData(GroupLevels.User, 3, HttpStatusCode.Unauthorized)]
    [InlineData(GroupLevels.User, 4, HttpStatusCode.OK)]
    public async Task The_nginx_gate_thresholds_admit_exactly_the_groups_at_or_below_them(int group, int threshold, HttpStatusCode expected)
    {
        var user = await AddUserAsync("gate", group, email: "gate@example.test");
        var cookie = await SessionCookieAsync(user);

        using var response = await SendAsync($"/api/v2/auth/{threshold}", cookie, headers: GateHeaders());
        var body = await EnvelopeAsync(response);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(threshold, body.GetProperty("data").GetProperty("requested_group").GetInt32());
        Assert.Equal(ClientIp, body.GetProperty("data").GetProperty("user_ip").GetString());
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal("User is authorized", body.GetProperty("message").GetString());
            Assert.Equal(user.Username, Header(response, "X-Organizr-User"));
            Assert.Equal("gate@example.test", Header(response, "X-Organizr-Email"));
            Assert.Equal(group.ToString(System.Globalization.CultureInfo.InvariantCulture), Header(response, "X-Organizr-Group"));
            Assert.Equal(user.Username, Header(response, "Remote-User"));
            Assert.Equal("gate@example.test", Header(response, "Remote-Email"));
            Assert.Equal(await GroupNameAsync(group), Header(response, "Remote-Groups"));
        }
        else
        {
            Assert.Equal("User is not Authorized or User is locked", body.GetProperty("message").GetString());
            Assert.Null(Header(response, "X-Organizr-User"));
        }
    }

    [Fact]
    public async Task Guests_pass_999_only_and_say_so_in_the_headers()
    {
        using var everyone = await SendAsync("/api/v2/auth/999");
        using var users = await SendAsync("/api/v2/auth/4");
        using var noGroup = await SendAsync("/api/v2/auth");

        Assert.Equal(HttpStatusCode.OK, everyone.StatusCode);
        Assert.Equal("Guest", Header(everyone, "X-Organizr-User"));
        Assert.Equal("999", Header(everyone, "X-Organizr-Group"));
        Assert.Equal(string.Empty, Header(everyone, "X-Organizr-Email"));
        Assert.Null(Header(everyone, "Remote-User"));
        Assert.Equal(HttpStatusCode.Unauthorized, users.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noGroup.StatusCode);
        Assert.Equal(0, (await EnvelopeAsync(noGroup)).GetProperty("data").GetProperty("requested_group").GetInt32());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_locked_or_disabled_user_is_refused_and_only_passes_as_a_guest(bool locked, bool disabled)
    {
        var user = await AddUserAsync("blocked", GroupLevels.Admin);
        var cookie = await SessionCookieAsync(user);
        await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, locked).SetProperty(x => x.Disabled, disabled), Cancel));

        using var refused = await SendAsync("/api/v2/auth/4", cookie);
        using var guest = await SendAsync("/api/v2/auth/999", cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, guest.StatusCode);
        Assert.Equal("Guest", Header(guest, "X-Organizr-User"));
    }

    [Fact]
    public async Task The_api_key_is_the_organizr_api_caller_at_level_0_but_not_on_the_native_check()
    {
        var key = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));

        using var compat = await SendAsync("/api/v2/auth/0", headers: [("Token", key)]);
        using var query = await SendAsync($"/api/v2/auth/0?apikey={key}");
        using var native = await SendAsync("/auth/check?group=0", headers: [("Token", key)]);

        Assert.Equal(HttpStatusCode.OK, compat.StatusCode);
        Assert.Equal("Organizr API", Header(compat, "X-Organizr-User"));
        Assert.Equal("0", Header(compat, "X-Organizr-Group"));
        Assert.Null(Header(compat, "Remote-User"));
        Assert.Equal(HttpStatusCode.OK, query.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, native.StatusCode);
    }

    [Fact]
    public async Task The_organizr_cookie_alone_identifies_the_user_and_a_bad_one_is_a_guest()
    {
        var user = await AddUserAsync("compat", GroupLevels.User, password: "Correct-horse-1");
        using var login = await SigninFixture.CompatLoginAsync(Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");

        using var valid = await SendAsync("/api/v2/auth/4", $"{name}={token}");
        using var garbage = await SendAsync("/api/v2/auth/999", $"{name}=garbage");

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal(user.Username, Header(valid, "X-Organizr-User"));
        Assert.Equal(HttpStatusCode.OK, garbage.StatusCode);
        Assert.Equal("Guest", Header(garbage, "X-Organizr-User"));
        Assert.Equal("guest@guest.com", (await EnvelopeAsync(garbage)).GetProperty("data").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Forward_auth_never_sets_a_cookie_even_where_other_routes_would()
    {
        var user = await AddUserAsync("nocookie", GroupLevels.User);
        var session = await SessionCookieAsync(user);
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        var compatName = await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var cookies = $"{session}; {compatName}=garbage";

        using var compat = await SendAsync("/api/v2/auth/999", cookies);
        using var native = await SendAsync("/auth/check", cookies);
        using var other = await SendAsync("/api/v2/token/me", cookies);

        Assert.Equal(HttpStatusCode.OK, compat.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, native.StatusCode);
        Assert.False(compat.Headers.Contains("Set-Cookie"));
        Assert.False(native.Headers.Contains("Set-Cookie"));
        Assert.True(other.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Every_alias_and_method_works()
    {
        var cookie = await SessionCookieAsync(await AddUserAsync("alias", GroupLevels.CoAdmin));

        foreach (var path in new[] { "/api/v2/auth/1", "/api/v2/auth/1/", "/api/v2/organizr-auth/1", "/api/v2/auth-1", "/api/v2/auth?group=1", "/api/v2/auth/0?group=1", "/api/v2/auth-?group=1" })
        {
            using var response = await SendAsync(path, cookie);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
        }

        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Options })
        {
            using var response = await SendAsync("/api/v2/auth/1", cookie, method);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method}: {response.StatusCode}");
        }

        using var tooHigh = await SendAsync("/api/v2/auth-0", cookie);
        using var legacy = await SendAsync("/api?v1/auth&group=1", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, tooHigh.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, legacy.StatusCode);
        Assert.Equal("/api/v2/auth?group=1", legacy.Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_tab_name_uses_the_group_of_the_first_tab_containing_it()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = $"Movies {suffix}", GroupId = GroupLevels.SuperUser });
            db.Tabs.Add(new Tab { Name = $"More Movies {suffix}", GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        var coAdmin = await SessionCookieAsync(await AddUserAsync("tab-co", GroupLevels.CoAdmin));
        var user = await SessionCookieAsync(await AddUserAsync("tab-user", GroupLevels.User));

        using var allowed = await SendAsync($"/api/v2/auth/MOVIES%20{suffix}", coAdmin);
        using var refused = await SendAsync($"/api/v2/auth/movies%20{suffix}", user);
        using var unknown = await SendAsync($"/api/v2/auth/nothing-{suffix}", coAdmin);
        using var wildcard = await SendAsync("/api/v2/auth/%25", user);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(GroupLevels.SuperUser, (await EnvelopeAsync(allowed)).GetProperty("data").GetProperty("requested_group").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(0, (await EnvelopeAsync(unknown)).GetProperty("data").GetProperty("requested_group").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, wildcard.StatusCode);
    }

    [Fact]
    public async Task Allow_and_deny_lists_match_the_client_address_from_a_trusted_proxy()
    {
        using var allowed = await SendAsync($"/api/v2/auth/0/whitelist/1.1.1.1,{ClientIp}", from: Proxy, headers: [("X-Forwarded-For", ClientIp)]);
        using var denied = await SendAsync($"/api/v2/auth/999/bl/{ClientIp}", from: Proxy, headers: [("X-Forwarded-For", ClientIp)]);
        using var queryAllowed = await SendAsync($"/api/v2/auth/0?whitelist={ClientIp}", from: Proxy, headers: [("X-Forwarded-For", ClientIp)]);
        using var queryDenied = await SendAsync($"/api/v2/auth/999?blacklist={ClientIp}", from: Proxy, headers: [("X-Forwarded-For", ClientIp)]);
        using var otherClient = await SendAsync($"/api/v2/auth/0/allow/{ClientIp}", from: Proxy, headers: [("X-Forwarded-For", "10.20.30.41")]);
        using var bogus = await SendAsync("/api/v2/auth/1/bogus");

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("User is whitelisted", (await EnvelopeAsync(allowed)).GetProperty("message").GetString());
        Assert.Null(Header(allowed, "X-Organizr-User"));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.OK, queryAllowed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, queryDenied.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, bogus.StatusCode);
        var error = await EnvelopeAsync(bogus);
        Assert.Equal("bogus is not a valid type", error.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("data").ValueKind);
    }

    [Fact]
    public async Task Forwarded_addresses_only_count_from_a_trusted_proxy_and_then_the_entry_it_added()
    {
        using var untrusted = await SendAsync($"/api/v2/auth/0/allow/{ClientIp}", from: "192.168.1.50", headers: [("X-Forwarded-For", ClientIp)]);
        using var spoofedChain = await SendAsync($"/api/v2/auth/0/allow/{ClientIp}", from: Proxy, headers: [("X-Forwarded-For", $"{ClientIp}, 10.9.9.9")]);
        using var otherHeaders = await SendAsync($"/api/v2/auth/0/allow/{ClientIp}", from: "192.168.1.50", headers: [("Client-IP", ClientIp), ("X-Real-IP", ClientIp)]);

        Assert.Equal(HttpStatusCode.Unauthorized, untrusted.StatusCode);
        Assert.Equal("192.168.1.50", (await EnvelopeAsync(untrusted)).GetProperty("data").GetProperty("user_ip").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, spoofedChain.StatusCode);
        Assert.Equal("10.9.9.9", (await EnvelopeAsync(spoofedChain)).GetProperty("data").GetProperty("user_ip").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, otherHeaders.StatusCode);
    }

    [Fact]
    public async Task List_host_names_are_never_looked_up_unless_an_admin_turns_it_on()
    {
        var name = $"nas-{Guid.NewGuid():N}.example.test";
        fixture.Lookups.Answers[name] = ClientIp;
        var path = $"/api/v2/auth/0/allow/{name}";
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];

        using var off = await SendAsync(path, headers: client);
        using var offBlocked = await SendAsync($"/api/v2/auth/999/deny/{name}", headers: client);
        var callsWhileOff = fixture.Lookups.Calls.Count(n => n == name);
        await SaveGateAsync(resolveListHostNames: true);
        try
        {
            using var on = await SendAsync(path, headers: client);
            using var again = await SendAsync(path, headers: client);
            using var otherClient = await SendAsync(path, headers: [("X-Forwarded-For", "10.20.30.41")]);

            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
            Assert.Equal("User is whitelisted", (await EnvelopeAsync(on)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
            Assert.Equal(1, fixture.Lookups.Calls.Count(n => n == name));
        }
        finally
        {
            await SaveGateAsync(resolveListHostNames: false);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, off.StatusCode);
        Assert.Equal(HttpStatusCode.OK, offBlocked.StatusCode);
        Assert.Equal(0, callsWhileOff);
    }

    [Fact]
    public async Task A_lookup_that_times_out_or_finds_no_free_slot_denies_on_a_deny_list_and_never_allows()
    {
        var timingOut = $"timeout-{Guid.NewGuid():N}.example.test";
        var busy = $"busy-{Guid.NewGuid():N}.example.test";
        fixture.Lookups.TimingOut[timingOut] = true;
        fixture.Lookups.Answers[busy] = ClientIp;
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(resolveListHostNames: true);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Lookups.Hold = hold;
        var slow = Enumerable.Range(0, HostNameLookups.MaxConcurrent)
            .Select(i => fixture.Lookups.MatchAsync($"slow-{Guid.NewGuid():N}.example.test", ClientIp, true, Cancel)).ToList();
        try
        {
            using var deniedWhileBusy = await SendAsync($"/api/v2/auth/999/deny/{busy}", headers: client);
            using var allowedWhileBusy = await SendAsync($"/api/v2/auth/0/allow/{busy}", headers: client);
            hold.SetResult();
            await Task.WhenAll(slow);
            using var deniedOnTimeout = await SendAsync($"/api/v2/auth/999/deny/{timingOut}", headers: client);
            using var allowedOnTimeout = await SendAsync($"/api/v2/auth/0/allow/{timingOut}", headers: client);
            using var allowedOnceFree = await SendAsync($"/api/v2/auth/0/allow/{busy}", headers: client);

            Assert.Equal(HttpStatusCode.Unauthorized, deniedWhileBusy.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(deniedWhileBusy)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, allowedWhileBusy.StatusCode);
            Assert.Equal("User is not Authorized or User is locked", (await EnvelopeAsync(allowedWhileBusy)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, deniedOnTimeout.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(deniedOnTimeout)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, allowedOnTimeout.StatusCode);
            Assert.Equal(HttpStatusCode.OK, allowedOnceFree.StatusCode);
        }
        finally
        {
            hold.TrySetResult();
            fixture.Lookups.Hold = null;
            await SaveGateAsync(resolveListHostNames: false);
        }
    }

    [Fact]
    public async Task Long_host_name_lists_fill_in_over_a_few_requests()
    {
        // A deny list of six names that aren't the client, and an allow list of five other such names plus the client's.
        var others = Enumerable.Range(0, 11).Select(i => $"long{i}-{Guid.NewGuid():N}.example.test").ToList();
        var clientName = $"client-{Guid.NewGuid():N}.example.test";
        others.ForEach(name => fixture.Lookups.Answers[name] = "10.99.99.99");
        fixture.Lookups.Answers[clientName] = ClientIp;
        var denyList = string.Join(',', others[..6]);
        var allowList = string.Join(',', [.. others[6..], clientName]);
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(resolveListHostNames: true);
        try
        {
            var denied = new List<HttpStatusCode>();
            var allowed = new List<HttpStatusCode>();
            for (var i = 0; i < 3; i++)
            {
                using var deny = await SendAsync($"/api/v2/auth/999/deny/{denyList}", headers: client);
                using var allow = await SendAsync($"/api/v2/auth/0/allow/{allowList}", headers: client);
                denied.Add(deny.StatusCode);
                allowed.Add(allow.StatusCode);
            }

            // First request: 4 names looked up, the rest unknown, so the deny list denies and the allow list doesn't allow.
            Assert.Equal(HttpStatusCode.Unauthorized, denied[0]);
            Assert.Equal(HttpStatusCode.Unauthorized, allowed[0]);
            // The second looks up the remaining two; from then on every name is answered from the cache.
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], denied[1..]);
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], allowed[1..]);
            Assert.All([.. others, clientName], name => Assert.Equal(1, fixture.Lookups.Calls.Count(n => n == name)));
        }
        finally
        {
            await SaveGateAsync(resolveListHostNames: false);
        }
    }

    [Fact]
    public async Task A_burst_on_an_expired_deny_entry_uses_one_lookup_and_nobody_is_refused()
    {
        var name = $"slow-burst-{Guid.NewGuid():N}.example.test";
        fixture.Lookups.Answers[name] = "10.99.99.99";
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(resolveListHostNames: true);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var warm = await SendAsync($"/api/v2/auth/999/deny/{name}", headers: client);
            fixture.Clock.Advance(HostNameLookups.Lifetime + TimeSpan.FromSeconds(1));
            fixture.Lookups.Hold = hold;

            // The refresh stays in flight for the whole burst.
            var burst = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
            {
                using var response = await SendAsync($"/api/v2/auth/999/deny/{name}", headers: client);
                return response.StatusCode;
            }));

            Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
            Assert.All(burst, status => Assert.Equal(HttpStatusCode.OK, status));
            Assert.Equal(2, fixture.Lookups.Calls.Count(n => n == name));
        }
        finally
        {
            hold.TrySetResult();
            fixture.Lookups.Hold = null;
            await SaveGateAsync(resolveListHostNames: false);
        }
    }

    [Fact]
    public async Task A_long_list_answers_correctly_on_the_first_request_after_an_idle_gap()
    {
        var others = Enumerable.Range(0, 11).Select(i => $"idle{i}-{Guid.NewGuid():N}.example.test").ToList();
        var clientName = $"idle-client-{Guid.NewGuid():N}.example.test";
        others.ForEach(name => fixture.Lookups.Answers[name] = "10.99.99.99");
        fixture.Lookups.Answers[clientName] = ClientIp;
        var deny = $"/api/v2/auth/999/deny/{string.Join(',', others[..6])}";
        var allow = $"/api/v2/auth/0/allow/{string.Join(',', [.. others[6..], clientName])}";
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(resolveListHostNames: true);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                (await SendAsync(deny, headers: client)).Dispose();
                (await SendAsync(allow, headers: client)).Dispose();
            }

            fixture.Clock.Advance(HostNameLookups.Lifetime + TimeSpan.FromMinutes(2));
            using var deniedAfterGap = await SendAsync(deny, headers: client);
            using var allowedAfterGap = await SendAsync(allow, headers: client);

            Assert.Equal(HttpStatusCode.OK, deniedAfterGap.StatusCode);
            Assert.Equal(HttpStatusCode.OK, allowedAfterGap.StatusCode);
            Assert.Equal("User is whitelisted", (await EnvelopeAsync(allowedAfterGap)).GetProperty("message").GetString());
        }
        finally
        {
            await SaveGateAsync(resolveListHostNames: false);
        }
    }

    private async Task SaveGateAsync(bool resolveListHostNames) =>
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(GateSettings.Section, new GateSettings { Hosts = [ForwardAuthFixture.ProtectedHost], ResolveListHostNames = resolveListHostNames }, Cancel);
            return true;
        });

    [Fact]
    public async Task The_native_check_answers_200_with_remote_headers_or_403_for_signed_in_people()
    {
        var user = await AddUserAsync("native", GroupLevels.User, email: "native@example.test");
        var cookie = await SessionCookieAsync(user);

        using var allowed = await SendAsync("/auth/check?group=4", cookie);
        using var anySignedIn = await SendAsync("/auth/check", cookie);
        using var forbidden = await SendAsync("/auth/check?group=1", cookie);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(user.Username, Header(allowed, "Remote-User"));
        Assert.Equal("native@example.test", Header(allowed, "Remote-Email"));
        Assert.Equal("User", Header(allowed, "Remote-Groups"));
        Assert.Equal(HttpStatusCode.OK, anySignedIn.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Null(Header(forbidden, ForwardAuthEndpoints.SignInHeader));
        Assert.Null(Header(forbidden, "Remote-User"));
    }

    [Fact]
    public async Task A_guest_gets_401_with_a_sign_in_link_back_to_the_page_they_asked_for()
    {
        const string page = "/calendar?week=2&tag=a%20b";
        var expected = $"{ForwardAuthFixture.PublicUrl}/signin?rd={Uri.EscapeDataString($"https://{ForwardAuthFixture.ProtectedHost}{page}")}";
        (string, string)[] forwarded = [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost), ("X-Forwarded-Uri", page)];

        using var nginx = await SendAsync("/auth/check?group=4", from: Proxy, headers: forwarded);
        using var originalUri = await SendAsync("/auth/check", from: Proxy, headers: [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost), ("X-Original-URI", page)]);
        using var redirect = await SendAsync("/auth/check?group=4&redirect=1", from: Proxy, headers: forwarded);

        Assert.Equal(HttpStatusCode.Unauthorized, nginx.StatusCode);
        Assert.Empty(await nginx.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(expected, Header(nginx, ForwardAuthEndpoints.SignInHeader));
        Assert.Equal(expected, Header(originalUri, ForwardAuthEndpoints.SignInHeader));
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal(expected, redirect.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("192.168.1.50", "sonarr.example.com", null)]
    [InlineData(Proxy, "radarr.example.com", null)]
    [InlineData(Proxy, "sonarr.example.com.evil.example", null)]
    [InlineData(Proxy, "portal.example.com", "https://portal.example.com/x")]
    public async Task Return_urls_only_come_from_trusted_proxies_and_protected_hosts(string from, string host, string? rd)
    {
        using var response = await SendAsync("/auth/check", from: from, headers: [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", host), ("X-Forwarded-Uri", "/x")]);

        var link = rd is null ? $"{ForwardAuthFixture.PublicUrl}/signin" : $"{ForwardAuthFixture.PublicUrl}/signin?rd={Uri.EscapeDataString(rd)}";
        Assert.Equal(link, Header(response, ForwardAuthEndpoints.SignInHeader));
    }

    [Fact]
    public async Task An_explicit_rd_is_kept_only_for_protected_hosts()
    {
        var target = $"https://{ForwardAuthFixture.ProtectedHost}/a?b=1";

        using var kept = await SendAsync($"/auth/check?rd={Uri.EscapeDataString(target)}");
        using var dropped = await SendAsync($"/auth/check?rd={Uri.EscapeDataString("https://evil.example/a")}");
        using var userInfo = await SendAsync($"/auth/check?rd={Uri.EscapeDataString($"https://me@{ForwardAuthFixture.ProtectedHost}/")}");

        Assert.Equal($"{ForwardAuthFixture.PublicUrl}/signin?rd={Uri.EscapeDataString(target)}", Header(kept, ForwardAuthEndpoints.SignInHeader));
        Assert.Equal($"{ForwardAuthFixture.PublicUrl}/signin", Header(dropped, ForwardAuthEndpoints.SignInHeader));
        Assert.Equal($"{ForwardAuthFixture.PublicUrl}/signin", Header(userInfo, ForwardAuthEndpoints.SignInHeader));
    }

    [Fact]
    public async Task The_sign_in_page_returns_people_to_protected_hosts()
    {
        using var client = Factory.AnonymousClient();

        using var allowed = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString($"https://{ForwardAuthFixture.ProtectedHost}/calendar"), UriKind.Relative), Cancel);
        using var refused = await client.GetAsync(new Uri("/signin/continue?rd=" + Uri.EscapeDataString("https://radarr.example.com/"), UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
    }

    [Fact]
    public async Task Without_a_public_url_sign_in_links_use_the_host_the_proxy_called_homeport_by()
    {
        using var factory = new HomePortFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/auth/check", UriKind.Relative));
        request.Headers.Host = "homepage.example.com";
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, Proxy);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost);

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal("https://homepage.example.com/signin", Header(response, ForwardAuthEndpoints.SignInHeader));
    }

    [Fact]
    public async Task A_revoked_session_stops_working_once_the_short_cache_expires()
    {
        var user = await AddUserAsync("cached", GroupLevels.User);
        var cookie = await SessionCookieAsync(user);

        using var first = await SendAsync("/auth/check?group=4", cookie);
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        using var cached = await SendAsync("/auth/check?group=4", cookie);
        fixture.Clock.Advance(ForwardAuthCache.Lifetime + TimeSpan.FromSeconds(1));
        using var expired = await SendAsync("/auth/check?group=4", cookie);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task Traefik_mode_answers_an_empty_401_with_a_location()
    {
        using var response = await SendAsync("/api/v2/auth/0", from: Proxy, headers:
            [("X-Forwarded-Server", "traefik"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost), ("X-Forwarded-Uri", "/x?y=1")]);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal($"{ForwardAuthFixture.PublicUrl}/?return={Uri.EscapeDataString("https://sonarr.example.com/x?y=1")}", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Only_an_admin_saves_the_protected_hosts_and_the_compat_section_keeps_its_uuid()
    {
        var admin = await AddUserAsync("fa-admin", GroupLevels.Admin);
        await WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var uuid = await WithScopeAsync(async s => (await s.GetRequiredService<SettingsStore>().GetAsync<CompatSettings>(CompatSettings.Section, Cancel)).Uuid);

        var coAdmin = await SaveAsync(new CurrentUser(admin.Id + 1000, "co", GroupLevels.CoAdmin, null), "evil.example", false, null);
        var invalid = await SaveAsync(Caller(admin), "sonarr.example.com, https://x/", false, null);
        var badUrl = await SaveAsync(Caller(admin), "sonarr.example.com", true, "javascript:alert(1)");
        var saved = await SaveAsync(Caller(admin), "Sonarr.example.com\n*.apps.example.com", true, "https://portal.example.com/login", resolveListHostNames: true);

        Assert.Equal(AdminError.NotAuthorized, coAdmin);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, invalid?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, badUrl?.Status);
        Assert.Null(saved);
        var (gate, redirect, compat) = await WithScopeAsync(async s =>
        {
            var settings = s.GetRequiredService<SettingsStore>();
            return (await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel),
                await settings.GetAsync<ForwardAuthRedirectSettings>(ForwardAuthRedirectSettings.Section, Cancel),
                await settings.GetAsync<CompatSettings>(CompatSettings.Section, Cancel));
        });
        Assert.Equal(["sonarr.example.com", "*.apps.example.com"], gate.Hosts);
        Assert.True(gate.ResolveListHostNames);
        Assert.True(redirect.ForwardAuthRedirect);
        Assert.Equal("https://portal.example.com/login", redirect.ForwardAuthRedirectUrl);
        Assert.Equal(uuid, compat.Uuid);

        // Put the fixture's settings back for the other tests.
        Assert.Null(await SaveAsync(Caller(admin), ForwardAuthFixture.ProtectedHost, false, null));
    }

    [Fact]
    public async Task The_settings_page_is_for_admins_only()
    {
        using var admin = await Factory.SignedInClientAsync(await AddUserAsync("fa-page-admin", GroupLevels.Admin));
        using var coAdmin = await Factory.SignedInClientAsync(await AddUserAsync("fa-page-co", GroupLevels.CoAdmin));

        using var allowed = await admin.GetAsync(new Uri("/admin/forward-auth", UriKind.Relative), Cancel);
        using var denied = await coAdmin.GetAsync(new Uri("/admin/forward-auth", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Protected hosts", await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    private async Task<AdminError?> SaveAsync(CurrentUser caller, string hosts, bool redirect, string? url, bool resolveListHostNames = false) =>
        await WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            return await AdminWrite.RunAsync(db, () => ForwardAuthPage.SaveSettingsAsync(db, caller, TimeProvider.System, hosts, redirect, url, resolveListHostNames), Cancel);
        });

    private static CurrentUser Caller(User user) => new(user.Id, user.Username, user.GroupId, null);

    private static (string, string)[] GateHeaders() =>
        [("Host", "homepage.example.com"), ("X-Real-IP", ClientIp), ("X-Forwarded-For", ClientIp), ("X-Forwarded-Proto", "https")];

    private async Task<HttpResponseMessage> SendAsync(string path, string? cookie = null, HttpMethod? method = null, string? from = Proxy, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (from is not null)
        {
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
        }

        foreach (var (name, value) in headers)
        {
            if (name == "Host")
            {
                request.Headers.Host = value;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static async Task<JsonElement> EnvelopeAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("response");

    private async Task<string> SessionCookieAsync(User user)
    {
        using var response = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        var (name, value) = SigninFixture.FindCookie(response, AuthSetup.CookieName) ?? throw new InvalidOperationException("No session cookie");
        return $"{name}={value}";
    }

    private async Task<User> AddUserAsync(string prefix, int groupId, string? email = null, string? password = null)
    {
        User user = null!;
        await Factory.UpdateAsync(async db =>
        {
            user = new User { Username = $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 9, 50)], Email = email, GroupId = groupId, Created = DateTime.UtcNow };
            if (password is not null)
            {
                user.PasswordHash = LocalPasswords.Hash(user, password);
            }

            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        return user;
    }

    private Task<string> GroupNameAsync(int groupId) =>
        WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Groups.Where(g => g.Id == groupId).Select(g => g.Name).FirstAsync(Cancel));

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }
}

public sealed class ForwardAuthUnitTests
{
    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("jos\u00e9", "jos%C3%A9")]
    [InlineData("evil\r\nSet-Cookie: x=1", "evilSet-Cookie: x=1")]
    [InlineData(null, "")]
    public void Header_values_are_always_sendable(string? value, string expected) =>
        Assert.Equal(expected, ForwardAuthEndpoints.HeaderValue(value));

    [Fact]
    public void Protected_hosts_are_host_names_or_wildcards_under_a_real_domain()
    {
        var (hosts, invalid) = GateSettings.Parse("A.example.com, *.example.com\n.b.example.com a.example.com");

        Assert.Equal(["a.example.com", "*.example.com", ".b.example.com"], hosts);
        Assert.Null(invalid);
        Assert.Equal("*.com", GateSettings.Parse("a.example.com, *.com").Invalid);
        Assert.Equal("https://x", GateSettings.Parse("https://x").Invalid);
        Assert.Equal("a_b.example.com", GateSettings.Parse("a_b.example.com").Invalid);
        Assert.Equal("*", GateSettings.Parse("*").Invalid);
    }

    [Fact]
    public async Task Host_name_lookups_are_cached_and_few_at_a_time_and_unknown_when_busy()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        lookups.Answers["nas.example.test"] = "10.0.0.5";

        var slow = Enumerable.Range(0, HostNameLookups.MaxConcurrent).Select(i => lookups.MatchAsync($"slow{i}.example.test", "10.0.0.5", true, cancel)).ToList();
        var whileBusy = (await lookups.MatchAsync("nas.example.test", "10.0.0.5", true, cancel)).Match;
        lookups.Hold.SetResult();
        await Task.WhenAll(slow);
        var notAllowedToLookUp = (await lookups.MatchAsync("nas.example.test", "10.0.0.5", false, cancel)).Match;
        var first = (await lookups.MatchAsync("nas.example.test", "10.0.0.5", true, cancel)).Match;
        var cached = (await lookups.MatchAsync("NAS.example.test", "10.0.0.5", false, cancel)).Match;
        var otherClient = (await lookups.MatchAsync("nas.example.test", "10.0.0.6", true, cancel)).Match;
        var callsBeforeExpiry = lookups.Calls.Count(n => n.Equals("nas.example.test", StringComparison.OrdinalIgnoreCase));
        clock.Advance(HostNameLookups.Lifetime);
        var afterExpiry = (await lookups.MatchAsync("nas.example.test", "10.0.0.5", true, cancel)).Match;

        Assert.Equal(HostNameMatch.Unknown, whileBusy);
        Assert.Equal(HostNameMatch.Unknown, notAllowedToLookUp);
        Assert.Equal(HostNameMatch.Match, first);
        Assert.Equal(HostNameMatch.Match, cached);
        Assert.Equal(HostNameMatch.NoMatch, otherClient);
        Assert.Equal(1, callsBeforeExpiry);
        Assert.Equal(HostNameMatch.Match, afterExpiry);
        Assert.Equal(2, lookups.Calls.Count(n => n == "nas.example.test"));
    }

    [Fact]
    public async Task Concurrent_questions_about_one_name_share_one_lookup_and_stale_answers_have_a_limit()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        lookups.Answers["slow.example.test"] = "10.0.0.5";

        var waiting = Enumerable.Range(0, 20).Select(_ => lookups.MatchAsync("slow.example.test", "10.0.0.5", true, cancel)).ToList();
        lookups.Hold.SetResult();
        var answers = await Task.WhenAll(waiting);
        clock.Advance(HostNameLookups.Lifetime + TimeSpan.FromSeconds(1));
        lookups.TimingOut["slow.example.test"] = true;
        var stale = await lookups.MatchAsync("slow.example.test", "10.0.0.5", false, cancel);
        clock.Advance(HostNameLookups.Lifetime);
        var tooStale = await lookups.MatchAsync("slow.example.test", "10.0.0.5", false, cancel);

        Assert.All(answers, answer => Assert.Equal(HostNameMatch.Match, answer.Match));
        Assert.Single(answers, answer => answer.LookedUp);
        Assert.Equal(HostNameMatch.Match, stale.Match);
        Assert.False(stale.LookedUp);
        Assert.Equal(HostNameMatch.Unknown, tooStale.Match);
        // The first lookup and the background refresh (which timed out, so the old answer stayed until it was too stale).
        Assert.Equal(2, lookups.Calls.Count(n => n == "slow.example.test"));
    }

    [Fact]
    public async Task Timeouts_are_unknown_and_not_cached_and_missing_names_are_kept_briefly()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock);
        lookups.TimingOut["timeout.example.test"] = true;
        lookups.NotFound["gone.example.test"] = true;

        var timeout = (await lookups.MatchAsync("timeout.example.test", "10.0.0.5", true, cancel)).Match;
        var timeoutAgain = (await lookups.MatchAsync("timeout.example.test", "10.0.0.5", true, cancel)).Match;
        var missing = (await lookups.MatchAsync("gone.example.test", "10.0.0.5", true, cancel)).Match;
        var missingCached = (await lookups.MatchAsync("gone.example.test", "10.0.0.5", true, cancel)).Match;
        clock.Advance(HostNameLookups.NotFoundLifetime);
        await lookups.MatchAsync("gone.example.test", "10.0.0.5", true, cancel);

        Assert.Equal(HostNameMatch.Unknown, timeout);
        Assert.Equal(HostNameMatch.Unknown, timeoutAgain);
        Assert.Equal(2, lookups.Calls.Count(n => n == "timeout.example.test"));
        Assert.Equal(HostNameMatch.NoMatch, missing);
        Assert.Equal(HostNameMatch.NoMatch, missingCached);
        Assert.Equal(2, lookups.Calls.Count(n => n == "gone.example.test"));
    }

    [Fact]
    public async Task A_full_cache_keeps_its_live_names_and_only_makes_room_from_expired_ones()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock);
        lookups.Answers["keep.example.test"] = "10.0.0.5";
        lookups.Answers["late.example.test"] = "10.0.0.5";
        await lookups.MatchAsync("keep.example.test", "10.0.0.5", true, cancel);
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 1; i < HostNameLookups.MaxNames; i++)
        {
            await lookups.MatchAsync($"filler{i}.example.test", "10.0.0.5", true, cancel);
        }

        var whileFull = (await lookups.MatchAsync("late.example.test", "10.0.0.5", true, cancel)).Match;
        var kept = (await lookups.MatchAsync("keep.example.test", "10.0.0.5", true, cancel)).Match;
        var lateCallsWhileFull = lookups.Calls.Count(n => n == "late.example.test");
        var countWhileFull = lookups.Count;
        // keep.example.test (the oldest) expires first and makes room; the fillers are still live.
        clock.Advance(HostNameLookups.Lifetime - TimeSpan.FromSeconds(30));
        var afterExpiry = (await lookups.MatchAsync("late.example.test", "10.0.0.5", true, cancel)).Match;

        Assert.Equal(HostNameMatch.Unknown, whileFull);
        Assert.Equal(0, lateCallsWhileFull);
        Assert.Equal(HostNameMatch.Match, kept);
        Assert.Equal(1, lookups.Calls.Count(n => n == "keep.example.test"));
        Assert.Equal(HostNameLookups.MaxNames, countWhileFull);
        Assert.Equal(HostNameMatch.Match, afterExpiry);
        Assert.Equal(HostNameLookups.MaxNames, lookups.Count);
    }

    [Fact]
    public void The_cache_forgets_after_its_lifetime_and_never_grows_past_its_cap()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var cache = new ForwardAuthCache(clock);
        var identity = new ForwardAuthIdentity(1, "alice", null, GroupLevels.User, "User");

        cache.Add("a", identity);
        var hit = cache.TryGet("a", out var found);
        clock.Advance(ForwardAuthCache.Lifetime);
        var afterLifetime = cache.TryGet("a", out _);
        for (var i = 0; i <= ForwardAuthCache.MaxEntries; i++)
        {
            cache.Add($"k{i}", identity);
        }

        Assert.True(hit);
        Assert.Same(identity, found);
        Assert.False(afterLifetime);
        Assert.True(cache.Count <= ForwardAuthCache.MaxEntries);
    }
}
