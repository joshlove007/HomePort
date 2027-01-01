using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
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
            Settings = [("HomePort:PublicUrl", PublicUrl), ("HomePort:GateAccessLog", "true")],
            ConfigureServices = services => services.AddSingleton<TimeProvider>(Clock).AddSingleton<HostNameLookups>(Lookups),
        };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateAccessLog>().Output = AccessLog.Writer;
        using var scope = Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(GateSettings.Section, new GateSettings { Hosts = [ProtectedHost] }).GetAwaiter().GetResult();
    }

    internal ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);

    internal FakeHostNameLookups Lookups { get; }

    public HomePortFactory Factory { get; }

    public CapturedText AccessLog { get; } = new();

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

    /// <summary>When set, lookups of names starting with <c>slow</c> wait for it (until they time out), and of names starting
    /// with <c>stuck</c> wait for it regardless of any timeout.</summary>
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

        if (Hold is { } stuck && name.StartsWith("stuck", StringComparison.Ordinal))
        {
            await stuck.Task;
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

        using var response = await SendAsync($"/api/v2/auth/{threshold}", SigninFixture.OverHttps(cookie), headers: GateHeaders());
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
    public async Task Identity_attributes_leave_the_compat_headers_alone_and_name_the_person_in_remote_name()
    {
        var user = await AddUserAsync("named", GroupLevels.User, email: "named@example.test");
        await Factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            (row.DisplayName, row.PrincipalName, row.OtherEmails) = ("Named Person", user.Username + "@corp.example", "named.other@example.test");
            await db.SaveChangesAsync(Cancel);
        });
        var cookie = await SessionCookieAsync(user);

        using var compat = await SendAsync("/api/v2/auth/4", SigninFixture.OverHttps(cookie), headers: GateHeaders());
        using var native = await SendAsync("/auth/check?group=4", cookie);

        Assert.Equal(HttpStatusCode.OK, compat.StatusCode);
        // The short user name and the primary address keep their meaning for the nginx gate and Organizr-style apps.
        Assert.Equal(user.Username, Header(compat, "X-Organizr-User"));
        Assert.Equal("named@example.test", Header(compat, "X-Organizr-Email"));
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal(user.Username, Header(native, "Remote-User"));
        Assert.Equal("named@example.test", Header(native, "Remote-Email"));
        Assert.Equal("Named Person", Header(native, "Remote-Name"));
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
        Assert.Equal("guest@guest.com", Header(garbage, "X-Organizr-Email"));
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
    public async Task Forward_auth_answers_are_never_cached()
    {
        var cookie = await SessionCookieAsync(await AddUserAsync("nostore", GroupLevels.User));

        (string Path, string? Cookie, HttpStatusCode Status)[] cases =
        [
            ("/api/v2/auth/4", cookie, HttpStatusCode.OK),
            ("/api/v2/auth/1", cookie, HttpStatusCode.Unauthorized),
            ("/api/v2/auth-4", cookie, HttpStatusCode.OK),
            ("/api/v2/organizr-auth/1", cookie, HttpStatusCode.Unauthorized),
            ("/auth/check?group=4", cookie, HttpStatusCode.OK),
            ("/auth/check?group=1", cookie, HttpStatusCode.Forbidden),
            ("/auth/check", null, HttpStatusCode.Unauthorized),
            ("/auth/check?redirect=1", null, HttpStatusCode.Redirect),
        ];

        foreach (var (path, sent, status) in cases)
        {
            using var response = await SendAsync(path, sent);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore == true, $"{path}: Cache-Control {response.Headers.CacheControl}");
        }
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
    public async Task Only_host_names_an_admin_listed_are_ever_looked_up()
    {
        var listed = NewHostName("listed");
        var other = NewHostName("other");
        fixture.Lookups.Answers[listed] = ClientIp;
        fixture.Lookups.Answers[other] = ClientIp;
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(listed.ToUpperInvariant());
        try
        {
            using var allowListed = await SendAsync($"/api/v2/auth/0/allow/{listed}", headers: client);
            using var denyListed = await SendAsync($"/api/v2/auth/999/deny/{listed}", headers: client);
            using var otherClient = await SendAsync($"/api/v2/auth/0/allow/{listed}", headers: [("X-Forwarded-For", "10.20.30.41")]);
            using var allowOther = await SendAsync($"/api/v2/auth/0/allow/{other}", headers: client);
            using var denyOther = await SendAsync($"/api/v2/auth/999/deny/{other}", headers: client);
            using var queryOther = await SendAsync($"/api/v2/auth/0?whitelist={other}", headers: client);

            Assert.Equal(HttpStatusCode.OK, allowListed.StatusCode);
            Assert.Equal("User is whitelisted", (await EnvelopeAsync(allowListed)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, denyListed.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(denyListed)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
            Assert.Equal(1, fixture.Lookups.Calls.Count(n => n == listed));
            Assert.Equal(HttpStatusCode.Unauthorized, allowOther.StatusCode);
            Assert.Equal(HttpStatusCode.OK, denyOther.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, queryOther.StatusCode);
            Assert.DoesNotContain(other, fixture.Lookups.Calls);
        }
        finally
        {
            await SaveGateAsync();
        }
    }

    [Fact]
    public async Task A_listed_name_matches_with_a_trailing_dot_or_other_case()
    {
        var name = NewHostName("nas");
        fixture.Lookups.Answers[name] = ClientIp;
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(name);
        try
        {
            using var allowed = await SendAsync($"/api/v2/auth/0/allow/{name.ToUpperInvariant()}.", headers: client);
            using var denied = await SendAsync($"/api/v2/auth/999/deny/{name}.", headers: client);

            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal("User is whitelisted", (await EnvelopeAsync(allowed)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
            Assert.Equal(1, fixture.Lookups.Calls.Count(n => n == name));
        }
        finally
        {
            await SaveGateAsync();
        }
    }

    [Fact]
    public async Task A_listed_name_of_the_longest_length_still_counts_with_a_trailing_dot()
    {
        // 253 characters, the longest a host name can be; with the trailing dot the request's entry is 254.
        var name = $"long-{Guid.NewGuid():N}.{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 10)}.example.test";
        Assert.Equal(253, name.Length);
        fixture.Lookups.Answers[name] = ClientIp;
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(name);
        try
        {
            using var denied = await SendAsync($"/api/v2/auth/999/deny/{name.ToUpperInvariant()}.", headers: client);

            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
            Assert.True(ClientLists.IsHostName(name + "."));
        }
        finally
        {
            await SaveGateAsync();
        }
    }

    [Fact]
    public async Task A_listed_name_whose_lookup_fails_denies_on_a_deny_list_and_never_allows()
    {
        var name = NewHostName("timeout");
        fixture.Lookups.TimingOut[name] = true;
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(name);
        try
        {
            using var denied = await SendAsync($"/api/v2/auth/999/deny/{name}", headers: client);
            using var allowed = await SendAsync($"/api/v2/auth/0/allow/{name}", headers: client);

            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
            Assert.Equal("User is not Authorized or User is locked", (await EnvelopeAsync(allowed)).GetProperty("message").GetString());
            // Failures aren't cached: each request asked again.
            Assert.Equal(2, fixture.Lookups.Calls.Count(n => n == name));
        }
        finally
        {
            await SaveGateAsync();
        }
    }

    [Fact]
    public async Task A_burst_on_an_expired_deny_entry_uses_one_lookup_and_nobody_is_refused()
    {
        var name = NewHostName("slow-burst");
        fixture.Lookups.Answers[name] = "10.99.99.99";
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync(name);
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
            await SaveGateAsync();
        }
    }

    [Fact]
    public async Task A_long_list_answers_correctly_on_the_first_request_after_an_idle_gap()
    {
        var others = Enumerable.Range(0, 11).Select(i => NewHostName($"idle{i}")).ToList();
        var clientName = NewHostName("idle-client");
        others.ForEach(name => fixture.Lookups.Answers[name] = "10.99.99.99");
        fixture.Lookups.Answers[clientName] = ClientIp;
        var deny = $"/api/v2/auth/999/deny/{string.Join(',', others[..6])}";
        var allow = $"/api/v2/auth/0/allow/{string.Join(',', [.. others[6..], clientName])}";
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync([.. others, clientName]);
        try
        {
            using var deniedFirst = await SendAsync(deny, headers: client);
            using var allowedFirst = await SendAsync(allow, headers: client);
            fixture.Clock.Advance(HostNameLookups.Lifetime + TimeSpan.FromMinutes(2));
            using var deniedAfterGap = await SendAsync(deny, headers: client);
            using var allowedAfterGap = await SendAsync(allow, headers: client);

            Assert.Equal(HttpStatusCode.OK, deniedFirst.StatusCode);
            Assert.Equal(HttpStatusCode.OK, allowedFirst.StatusCode);
            Assert.Equal(HttpStatusCode.OK, deniedAfterGap.StatusCode);
            Assert.Equal(HttpStatusCode.OK, allowedAfterGap.StatusCode);
            Assert.Equal("User is whitelisted", (await EnvelopeAsync(allowedAfterGap)).GetProperty("message").GetString());
        }
        finally
        {
            await SaveGateAsync();
        }
    }

    private static string NewHostName(string prefix) => $"{prefix}-{Guid.NewGuid():N}.example.test";

    private async Task SaveGateAsync(params string[] resolvable) =>
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(GateSettings.Section, new GateSettings { Hosts = [ForwardAuthFixture.ProtectedHost], ResolvableHostNames = [.. resolvable] }, Cancel);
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
    public async Task The_group_check_ignores_the_organizr_cookie_on_another_sites_request_and_the_organizr_routes_do_not()
    {
        var user = await AddUserAsync("crosssite", GroupLevels.User, password: "Correct-horse-1");
        using var login = await SigninFixture.CompatLoginAsync(fixture.Client, SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
        const string evil = "https://elsewhere.example.net";
        const string app = $"https://{ForwardAuthFixture.ProtectedHost}";

        // Links, forms and frames from other sites, and a WebSocket, where Chromium only sends Origin.
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("/auth/check?group=4", ("Sec-Fetch-Site", "cross-site")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("/auth/check", ("Origin", evil)));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("/auth/check?app=auto&group=4", ("Origin", "null")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("/auth/check?group=4"));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("/auth/check?group=4", ("Sec-Fetch-Site", "same-origin"), ("Origin", app)));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("/auth/check?group=4", ("Origin", app)));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("/auth/check?group=4", ("Origin", $"http://{ForwardAuthFixture.ProtectedHost}")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("/auth/check?group=999", ("Sec-Fetch-Site", "cross-site")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync("/api/v2/auth/4", ("Sec-Fetch-Site", "cross-site"), ("Origin", evil)));

        async Task<HttpStatusCode> CheckAsync(string path, params (string, string)[] headers)
        {
            using var response = await SendAsync(path, $"{name}={token}", headers:
                [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", $"{ForwardAuthFixture.ProtectedHost}:443"), .. headers]);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task Without_the_apps_name_the_group_check_counts_an_app_on_homeports_own_host_as_the_same_site()
    {
        var user = await AddUserAsync("otherport", GroupLevels.User, password: "Correct-horse-1");
        using var login = await SigninFixture.CompatLoginAsync(fixture.Client, SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");

        // An app on another port of HomePort's host, behind a proxy that sends no X-Forwarded-Host; a WebSocket only has Origin.
        Assert.Equal(HttpStatusCode.OK, await CheckAsync($"{ForwardAuthFixture.PublicUrl}:8989"));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("https://elsewhere.example.net:8989"));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync($"https://{ForwardAuthFixture.ProtectedHost}"));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync("http://portal.example.com:8989"));

        async Task<HttpStatusCode> CheckAsync(string origin)
        {
            using var response = await SendAsync("/auth/check?group=4", $"{name}={token}", headers: [("X-Forwarded-Proto", "https"), ("Origin", origin)]);
            return response.StatusCode;
        }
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
    [InlineData(Proxy, "me@sonarr.example.com", null)]
    [InlineData(Proxy, "sonarr.example.com/evil", null)]
    [InlineData(Proxy, "evil.example, sonarr.example.com", "https://sonarr.example.com/x")]
    [InlineData(Proxy, "portal.example.com", "https://portal.example.com/x")]
    public async Task Return_urls_only_come_from_trusted_proxies_and_protected_hosts(string from, string host, string? rd)
    {
        // Called by HomePort's public name: a forwarded host that isn't usable never falls back to it.
        using var response = await SendAsync("/auth/check", from: from,
            headers: [("Host", "portal.example.com"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", host), ("X-Forwarded-Uri", "/x")]);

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

        // Nor does any other host header a client could send.
        using var spoofing = new HttpRequestMessage(HttpMethod.Get, new Uri("/auth/check", UriKind.Relative));
        spoofing.Headers.Host = "homepage.example.com";
        spoofing.Headers.Add(HomePortFactory.RemoteAddressHeader, Proxy);
        spoofing.Headers.Add("X-Forwarded-Proto", "https");
        spoofing.Headers.Add("X-Original-Host", "evil.example");
        using var spoofed = await client.SendAsync(spoofing, Cancel);

        Assert.Equal("https://homepage.example.com/signin", Header(spoofed, ForwardAuthEndpoints.SignInHeader));
    }

    [Fact]
    public async Task A_forward_auth_check_counts_as_using_the_session_with_either_cookie()
    {
        var user = await AddUserAsync("seen", GroupLevels.User, password: "Correct-horse-1");
        var cookie = await SessionCookieAsync(user);
        using var login = await SigninFixture.CompatLoginAsync(Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
        var stale = fixture.Clock.GetUtcNow().UtcDateTime.AddMinutes(-10);
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeen, stale), Cancel));

        using var native = await SendAsync("/auth/check?group=4", cookie);
        using var compat = await SendAsync("/api/v2/auth/4", $"{name}={token}");
        await Touches.FlushAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal(HttpStatusCode.OK, compat.StatusCode);
        var seen = await Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.LastSeen).ToListAsync(Cancel));
        Assert.Equal(2, seen.Count);
        Assert.All(seen, lastSeen => Assert.True(lastSeen > stale.AddMinutes(5)));
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData(Web.Tabs.TabsEndpoints.HealthPath, false)]
    public async Task Asking_about_the_up_down_dots_isnt_activity(string path, bool counts)
    {
        var (user, cookie, stale) = await StaleSessionAsync("dots-touch");

        using (await SendAsync(path, cookie))
        {
        }

        await Touches.FlushAsync(Cancel);
        Assert.Equal(counts, await LastSeenAsync(user) > stale);
    }

    private SessionTouches Touches => Factory.Services.GetRequiredService<SessionTouches>();

    private async Task<(User User, string Cookie, DateTime Stale)> StaleSessionAsync(string prefix)
    {
        var user = await AddUserAsync(prefix, GroupLevels.User);
        var cookie = await SessionCookieAsync(user);
        var stale = fixture.Clock.GetUtcNow().UtcDateTime.AddMinutes(-10);
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeen, stale), Cancel));
        return (user, cookie, stale);
    }

    private Task<DateTime> LastSeenAsync(User user) =>
        Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.LastSeen).SingleAsync(Cancel));

    [Fact]
    public async Task A_held_write_lock_neither_delays_nor_fails_forward_auth_and_the_touch_lands_afterwards()
    {
        var (user, cookie, stale) = await StaleSessionAsync("db-busy");
        HttpStatusCode during;
        TimeSpan took;
        int flushedWhileLocked;
        DateTime stillStale;
        Task<int> inFlight;
        await using (var writer = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Factory.DatabasePath};Pooling=False"))
        {
            await writer.OpenAsync(Cancel);
            await using (var begin = writer.CreateCommand())
            {
                // What a long import holds: the writer lock, for as long as it runs.
                begin.CommandText = "BEGIN IMMEDIATE";
                await begin.ExecuteNonQueryAsync(Cancel);
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var response = await SendAsync("/auth/check?group=4", cookie))
            {
                during = response.StatusCode;
            }

            took = watch.Elapsed;
            // Waits for a background flush that may be stuck on the lock too, then fails within its own write timeout.
            flushedWhileLocked = await Touches.FlushAsync(Cancel);
            stillStale = await LastSeenAsync(user);
            // Like the 5 s background loop happening to run now: it takes the note and waits on the lock.
            inFlight = Touches.FlushAsync(Cancel);
        }

        // Flushes run one at a time: this one also waits for a background flush that took the note, so afterwards the
        // touch has landed whichever flush wrote it.
        await Touches.FlushAsync(Cancel);
        var landed = await LastSeenAsync(user);
        await inFlight;

        Assert.Equal(HttpStatusCode.OK, during);
        // Without the queue the request waited for the lock (SQLite's busy timeout, 30 s) and then failed; well under that
        // is enough to tell, with room for a loaded test run.
        Assert.True(took < TimeSpan.FromSeconds(15), $"forward auth took {took}");
        Assert.Equal(0, flushedWhileLocked);
        Assert.Equal(stale, stillStale);
        Assert.True(landed > stale.AddMinutes(5));
    }

    [Fact]
    public async Task Parallel_checks_of_one_session_write_last_seen_once()
    {
        var (user, cookie, stale) = await StaleSessionAsync("parallel");
        await Touches.FlushAsync(Cancel);
        var before = Touches.Written;

        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var response = await SendAsync("/auth/check?group=4", cookie);
            return response.StatusCode;
        }));
        await Touches.FlushAsync(Cancel);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(1, Touches.Written - before);
        Assert.True(await LastSeenAsync(user) > stale.AddMinutes(5));
    }

    [Fact]
    public async Task A_session_changed_outside_homeport_stops_working_once_the_short_cache_expires()
    {
        var user = await AddUserAsync("cached", GroupLevels.User);
        var cookie = await SessionCookieAsync(user);

        using var first = await SendAsync("/auth/check?group=4", cookie);
        // Straight in the database, so nothing tells the cache.
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        fixture.Clock.Advance(ForwardAuthCache.Lifetime + TimeSpan.FromSeconds(1));
        using var expired = await SendAsync("/auth/check?group=4", cookie);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task Revoking_signing_out_locking_or_demoting_applies_to_forward_auth_at_once()
    {
        var revoked = await AddUserAsync("revoked", GroupLevels.User);
        var signedOut = await AddUserAsync("signedout", GroupLevels.User);
        var locked = await AddUserAsync("locked", GroupLevels.User);
        var demoted = await AddUserAsync("demoted", GroupLevels.User);
        var ended = await AddUserAsync("ended", GroupLevels.User);
        var cookies = new Dictionary<int, string>();
        foreach (var user in new[] { revoked, signedOut, locked, demoted, ended })
        {
            cookies[user.Id] = await SessionCookieAsync(user);
            using var warm = await SendAsync("/auth/check?group=4", cookies[user.Id]);
            Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        }

        await WithScopeAsync(s => HomePort.Web.Users.UserRules.RevokeSessionsAsync(s.GetRequiredService<HomePortDb>(), revoked.Id, fixture.Clock.GetUtcNow().UtcDateTime, Cancel));
        using var afterRevoke = await SendAsync("/auth/check?group=4", cookies[revoked.Id]);
        (await SendAsync("/test/signout", cookies[signedOut.Id])).Dispose();
        using var afterSignOut = await SendAsync("/auth/check?group=4", cookies[signedOut.Id]);
        await Factory.UpdateAsync(async db =>
        {
            var user = await db.Users.FirstAsync(u => u.Id == locked.Id, Cancel);
            user.Locked = true;
            user.RotateSecurityStamp();
            await db.SaveChangesAsync(Cancel);
        });
        using var afterLock = await SendAsync("/auth/check?group=4", cookies[locked.Id]);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.FirstAsync(u => u.Id == demoted.Id, Cancel)).GroupId = 5;
            await db.SaveChangesAsync(Cancel);
        });
        using var afterDemotion = await SendAsync("/auth/check?group=4", cookies[demoted.Id]);
        // The session console ends one session by its handle.
        await WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            var sessionId = await db.Sessions.Where(x => x.UserId == ended.Id).Select(x => x.Id).SingleAsync(Cancel);
            return await AdminWrite.RunAsync(db, async () => await HomePort.Web.Users.SessionConsole.RevokeAsync(db, ended.Id, HomePort.Web.Users.SessionConsole.Handle(sessionId), Cancel) is null ? AdminError.NotAuthorized : null, Cancel);
        });
        using var afterSessionEnded = await SendAsync("/auth/check?group=4", cookies[ended.Id]);

        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterSignOut.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLock.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, afterDemotion.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterSessionEnded.StatusCode);
    }

    [Fact]
    public async Task Traefik_mode_sends_people_to_the_sign_in_page_and_back()
    {
        const string page = "https://sonarr.example.com/x?y=1";
        var user = await AddUserAsync("traefik", GroupLevels.User, password: "Correct-horse-1");
        using var response = await SendAsync("/api/v2/auth/0", from: Proxy, headers:
            [("X-Forwarded-Server", "traefik"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost), ("X-Forwarded-Uri", "/x?y=1")]);
        var location = response.Headers.Location;

        using var browser = Factory.AnonymousClient();
        using var signedIn = await SigninFixture.PostSignInPageAsync(browser, SigninFixture.NewIp(), location!.Query, "signin", ("Username", user.Username), ("Password", "Correct-horse-1"));
        using var landing = await browser.GetAsync(signedIn.Headers.Location, Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal($"{ForwardAuthFixture.PublicUrl}/signin?rd={Uri.EscapeDataString(page)}", location.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Equal($"/signin/continue?rd={Uri.EscapeDataString(page)}", signedIn.Headers.Location?.PathAndQuery);
        Assert.Contains($"url={page}", await landing.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_configured_portal_url_gets_return_before_its_fragment()
    {
        await SaveRedirectUrlAsync("https://portal.example.com/login?a=1#top");
        try
        {
            using var response = await SendAsync("/api/v2/auth/0", from: Proxy, headers:
                [("X-Forwarded-Server", "traefik"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", ForwardAuthFixture.ProtectedHost), ("X-Forwarded-Uri", "/x?y=1")]);
            var location = response.Headers.Location!;
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Query);

            Assert.Equal("https://portal.example.com/login", location.GetLeftPart(UriPartial.Path));
            Assert.Equal("#top", location.Fragment);
            Assert.Equal("1", query["a"].ToString());
            Assert.Equal("https://sonarr.example.com/x?y=1", query["return"].ToString());
        }
        finally
        {
            await SaveRedirectUrlAsync(null);
        }
    }

    private Task<bool> SaveRedirectUrlAsync(string? url) =>
        WithScopeAsync(async s =>
        {
            var settings = s.GetRequiredService<SettingsStore>();
            var redirect = await settings.GetAsync<ForwardAuthRedirectSettings>(ForwardAuthRedirectSettings.Section, Cancel);
            redirect.ForwardAuthRedirectUrl = url;
            await settings.SaveAsync(ForwardAuthRedirectSettings.Section, redirect, Cancel);
            return true;
        });

    [Fact]
    public async Task A_cached_session_ends_with_the_session()
    {
        var user = await AddUserAsync("ending", GroupLevels.User);
        var cookie = await SessionCookieAsync(user);
        var ends = fixture.Clock.GetUtcNow().UtcDateTime.AddSeconds(2);
        // Straight in the database, so only the entry's own cap can end it before the cache lifetime.
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, ends), Cancel));

        using var before = await SendAsync("/auth/check?group=4", cookie);
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        using var after = await SendAsync("/auth/check?group=4", cookie);

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task A_cached_organizr_cookie_ends_with_its_token()
    {
        var user = await AddUserAsync("token-ending", GroupLevels.User, password: "Correct-horse-1");
        using var login = await SigninFixture.CompatLoginAsync(Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", user.Username), ("password", "Correct-horse-1"));
        var (name, token) = SigninFixture.FindCookie(login, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException("No compat cookie");
        var tokenExpires = await Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Expires).SingleAsync(Cancel));
        // The session outlives the token, so only the token's exp can end the cached answer.
        await Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, tokenExpires.AddDays(30)), Cancel));
        fixture.Clock.Advance(tokenExpires - fixture.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(2));

        using var before = await SendAsync("/api/v2/auth/4", $"{name}={token}");
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        using var after = await SendAsync("/api/v2/auth/4", $"{name}={token}");

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal("Guest", (await EnvelopeAsync(after)).GetProperty("data").GetProperty("user").GetString());
    }

    [Fact]
    public async Task Only_a_trusted_proxy_can_ask_for_traefik_mode()
    {
        using var response = await SendAsync("/api/v2/auth/0", from: "192.168.1.50", headers: [("X-Forwarded-Server", "traefik")]);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("User is not Authorized or User is locked", (await EnvelopeAsync(response)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Every_entry_of_a_long_list_counts()
    {
        // 50 query entries plus the inert address the path form adds: the client is the 51st entry of the deny list.
        var deny = string.Join(',', Enumerable.Range(1, 49).Select(i => $"10.99.0.{i}").Append(ClientIp));
        var allow = string.Join(',', Enumerable.Range(1, 99).Select(i => $"10.98.0.{i}").Append(ClientIp));
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];

        using var denied = await SendAsync($"/api/v2/auth/999?blacklist={deny}", headers: client);
        using var allowed = await SendAsync($"/api/v2/auth/0/allow/{allow}", headers: client);

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Fifty_slow_listed_names_are_looked_up_together_within_the_time_budget()
    {
        var names = Enumerable.Range(0, GateSettings.MaxResolvableHostNames).Select(i => NewHostName($"stuck{i}")).ToList();
        var list = string.Join(',', names);
        (string, string)[] client = [("X-Forwarded-For", ClientIp)];
        await SaveGateAsync([.. names]);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Lookups.Hold = hold;
        try
        {
            var deny = SendAsync($"/api/v2/auth/999/deny/{list}", headers: client);
            var allow = SendAsync($"/api/v2/auth/0/allow/{list}", headers: client);
            using var denied = await deny;
            using var allowed = await allow;

            // The lookups never end on their own, so answering at all means the list's budget ended them (that it's one
            // budget for all of them is checked with a controlled clock below).
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal("User is blacklisted", (await EnvelopeAsync(denied)).GetProperty("message").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
            Assert.Equal("User is not Authorized or User is locked", (await EnvelopeAsync(allowed)).GetProperty("message").GetString());
            Assert.All(names, name => Assert.Equal(1, fixture.Lookups.Calls.Count(n => n == name)));
        }
        finally
        {
            hold.TrySetResult();
            fixture.Lookups.Hold = null;
            await SaveGateAsync();
        }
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
        var wildcardName = await SaveAsync(Caller(admin), "sonarr.example.com", false, null, "*.example.com");
        var addressName = await SaveAsync(Caller(admin), "sonarr.example.com", false, null, "10.0.0.1");
        var tooManyNames = await SaveAsync(Caller(admin), "sonarr.example.com", false, null, string.Join(",", Enumerable.Range(0, GateSettings.MaxResolvableHostNames + 1).Select(i => $"n{i}.example.com")));
        var saved = await SaveAsync(Caller(admin), "Sonarr.example.com\n*.apps.example.com", true, "https://portal.example.com/login", "NAS.example.com, media.example.com");

        Assert.Equal(AdminError.NotAuthorized, coAdmin);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, invalid?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, badUrl?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, wildcardName?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, addressName?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, tooManyNames?.Status);
        Assert.Null(saved);
        var (gate, redirect, compat) = await WithScopeAsync(async s =>
        {
            var settings = s.GetRequiredService<SettingsStore>();
            return (await settings.GetAsync<GateSettings>(GateSettings.Section, Cancel),
                await settings.GetAsync<ForwardAuthRedirectSettings>(ForwardAuthRedirectSettings.Section, Cancel),
                await settings.GetAsync<CompatSettings>(CompatSettings.Section, Cancel));
        });
        Assert.Equal(["sonarr.example.com", "*.apps.example.com"], gate.Hosts);
        Assert.Equal(["nas.example.com", "media.example.com"], gate.ResolvableHostNames);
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

    private async Task<AdminError?> SaveAsync(CurrentUser caller, string hosts, bool redirect, string? url, string? resolvable = null) =>
        await WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            return await AdminWrite.RunAsync(db, () => ForwardAuthPage.SaveSettingsAsync(db, caller, TimeProvider.System, hosts, redirect, url, resolvable, Confirmed.Done), Cancel);
        });

    // docs/forward-auth.md "One app's rules": ?app= decides by a built-in gate app's rules, for a trusted proxy only.
    [Fact]
    public async Task An_app_check_lets_lan_guests_in_by_the_trusted_proxys_client_address_and_signs_in_everyone_else()
    {
        var host = await AddAppAsync("lan", app => (app.Mode, app.MinGroupId, app.LanCidrs) = (GateMode.Lan, GroupLevels.User, ["192.168.0.0/24"]));
        var cookie = await SessionCookieAsync(await AddUserAsync("lanapp", GroupLevels.User));

        using var lanGuest = await SendAsync("/auth/check?app=auto", headers: App(host, "192.168.0.10"));
        using var outsideGuest = await SendAsync("/auth/check?app=auto", headers: App(host, "203.0.113.6"));
        using var outsideRedirect = await SendAsync("/auth/check?app=auto&redirect=1", headers: App(host, "203.0.113.6"));
        using var outsideUser = await SendAsync("/auth/check?app=auto", cookie, headers: App(host, "203.0.113.6"));
        using var proxyNamesNobody = await SendAsync("/auth/check?app=auto", headers: App(host, clientIp: null));
        using var hostWithPort = await SendAsync("/auth/check?app=auto", headers: App(host.ToUpperInvariant() + ":443", "192.168.0.10"));

        Assert.Equal(HttpStatusCode.OK, lanGuest.StatusCode);
        Assert.Null(Header(lanGuest, "Remote-User"));
        Assert.Equal(HttpStatusCode.Unauthorized, outsideGuest.StatusCode);
        Assert.StartsWith(ForwardAuthFixture.PublicUrl + "/signin", Header(outsideGuest, ForwardAuthEndpoints.SignInHeader), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, outsideRedirect.StatusCode);
        Assert.Equal(HttpStatusCode.OK, outsideUser.StatusCode);
        Assert.NotNull(Header(outsideUser, "Remote-User"));
        // A trusted proxy that names no client says nothing about where it is: not the LAN.
        Assert.Equal(HttpStatusCode.Unauthorized, proxyNamesNobody.StatusCode);
        Assert.Equal(HttpStatusCode.OK, hostWithPort.StatusCode);
    }

    [Fact]
    public async Task App_checks_never_believe_forwarded_headers_from_anyone_but_a_trusted_proxy()
    {
        var host = await AddAppAsync("spoof", app => (app.Mode, app.LanCidrs, app.PathRules) =
            (GateMode.Lan, ["192.168.0.0/24"], [new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public }]));

        // A client calling HomePort directly, claiming a LAN address, the app's host and a public page.
        using var untrusted = await SendAsync("/auth/check?app=auto", from: "203.0.113.5", headers: [.. App(host, "192.168.0.10"), ("X-Forwarded-Uri", "/api")]);
        using var untrustedPinned = await SendAsync($"/auth/check?app={host}&group=999", from: "203.0.113.5", headers: [.. App(host, "192.168.0.10"), ("X-Forwarded-Uri", "/api")]);
        using var untrustedEveryone = await SendAsync("/auth/check?app=auto&group=999", from: "203.0.113.5", headers: App(host, "203.0.113.6"));
        // app=auto naming a host that is no app's: the group check, as without ?app=.
        using var unknown = await SendAsync("/auth/check?app=auto", headers: App("nothing.example.com", "192.168.0.10"));
        using var unknownEveryone = await SendAsync("/auth/check?app=auto&group=999", headers: App("nothing.example.com", "203.0.113.6"));
        // An app named outright that can't be used is refused, whatever the group says.
        using var unknownPinned = await SendAsync("/auth/check?app=nothing.example.com&group=999", headers: App(host, "203.0.113.6"));
        using var twice = await SendAsync($"/auth/check?app=auto&app={host}&group=999", headers: App(host, "192.168.0.10"));

        Assert.Equal(HttpStatusCode.Unauthorized, untrusted.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, untrustedPinned.StatusCode);
        Assert.Equal(HttpStatusCode.OK, untrustedEveryone.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknownEveryone.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unknownPinned.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, twice.StatusCode);
    }

    [Fact]
    public async Task A_lan_only_app_check_refuses_everyone_off_the_lan_with_a_403_signed_in_or_not()
    {
        var host = await AddAppAsync("lanonly", app => (app.Mode, app.LanCidrs) = (GateMode.LanOnly, ["192.168.0.0/24"]));
        var admin = await SessionCookieAsync(await AddUserAsync("lanonlyadmin", GroupLevels.Admin));

        using var lan = await SendAsync($"/auth/check?app={host}", headers: App(host, "192.168.0.10"));
        using var outside = await SendAsync($"/auth/check?app={host}&redirect=1", headers: App(host, "203.0.113.6"));
        using var outsideAdmin = await SendAsync($"/auth/check?app={host}", admin, headers: App(host, "203.0.113.6"));

        Assert.Equal(HttpStatusCode.OK, lan.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
        Assert.Null(outside.Headers.Location);
        Assert.Null(Header(outside, ForwardAuthEndpoints.SignInHeader));
        Assert.Equal(HttpStatusCode.Forbidden, outsideAdmin.StatusCode);
    }

    [Fact]
    public async Task App_checks_follow_path_rules_by_the_forwarded_page_and_apply_every_rule_when_it_is_unclear()
    {
        var host = await AddAppAsync("paths", app => (app.Mode, app.MinGroupId, app.LanCidrs, app.PathRules) =
            (GateMode.Lan, GroupLevels.User, ["192.168.0.0/24"],
             [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin }, new GatePathRule { Prefix = "/api", Access = GatePathAccess.Public }]));
        var user = await SessionCookieAsync(await AddUserAsync("pathsuser", GroupLevels.User));
        var admin = await SessionCookieAsync(await AddUserAsync("pathsadmin", GroupLevels.Admin));
        const string Outside = "203.0.113.6";
        const string Lan = "192.168.0.10";

        async Task<HttpStatusCode> CheckAsync(string? cookie, string client, params (string Name, string Value)[] page)
        {
            using var response = await SendAsync("/auth/check?app=auto", cookie, headers: [.. App(host, client), .. page]);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/api/v1/status?x=1")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync(null, Outside, ("X-Original-URI", "/api/v1")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/movies")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/admin/users")));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync(user, Lan, ("X-Forwarded-Uri", "/admin")));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync(admin, Outside, ("X-Forwarded-Uri", "/admin")));
        // The same tricks the gate sees through: another letter case, an encoded slash. Dot segments go to the app
        // unresolved through a proxy, so they get every rule at once, whichever way they point.
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/api/../admin")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/admin/../api")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/admin/%2e%2e/api")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/./api")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/admin%0A")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/api#/../admin")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/ADMIN")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/API")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/api%2F..%2Fadmin")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan, ("X-Forwarded-Uri", "/api%252F..%252Fadmin")));
        // No page, two that disagree (one passed on from the browser), or not a path: every rule at once.
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Lan));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "/api"), ("X-Original-URI", "/admin")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null, Outside, ("X-Forwarded-Uri", "https://evil.example/api")));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync(user, Outside));
    }

    [Fact]
    public async Task App_checks_honour_the_paths_mode_the_allow_lists_and_the_apps_identity_header_choice()
    {
        var listed = await AddUserAsync("listed", GroupLevels.User);
        var listedCookie = await SessionCookieAsync(listed);
        var other = await SessionCookieAsync(await AddUserAsync("unlisted", GroupLevels.User));
        var allowList = await AddAppAsync("allow", app => (app.MinGroupId, app.AllowedUserIds) = (GroupLevels.Admin, [listed.Id]));
        var paths = await AddAppAsync("pathsmode", app => (app.Mode, app.PathPrefixes) = (GateMode.Paths, ["/settings"]));
        var quiet = await AddAppAsync("quiet", app => (app.MinGroupId, app.SendIdentityHeaders) = (GroupLevels.User, false));
        var open = await AddAppAsync("open", app => app.Mode = GateMode.Open);
        var off = await AddAppAsync("off", app => (app.MinGroupId, app.Enabled) = (GroupLevels.Admin, false));

        using var listedIn = await SendAsync("/auth/check?app=auto", listedCookie, headers: App(allowList, "203.0.113.6"));
        using var otherOut = await SendAsync("/auth/check?app=auto", other, headers: App(allowList, "203.0.113.6"));
        using var pathsOpen = await SendAsync("/auth/check?app=auto", headers: [.. App(paths, "203.0.113.6"), ("X-Forwarded-Uri", "/")]);
        using var pathsProtected = await SendAsync("/auth/check?app=auto", headers: [.. App(paths, "203.0.113.6"), ("X-Forwarded-Uri", "/Settings/x")]);
        using var quietIn = await SendAsync("/auth/check?app=auto", other, headers: App(quiet, "203.0.113.6"));
        using var openIn = await SendAsync("/auth/check?app=auto", other, headers: App(open, "203.0.113.6"));
        // A turned-off app is no app: the group check (anyone signed in by default) decides.
        using var offIn = await SendAsync("/auth/check?app=auto", other, headers: App(off, "203.0.113.6"));

        Assert.Equal(HttpStatusCode.OK, listedIn.StatusCode);
        Assert.Equal(listed.Username, Header(listedIn, "Remote-User"));
        Assert.Equal(HttpStatusCode.Forbidden, otherOut.StatusCode);
        Assert.Equal(HttpStatusCode.OK, pathsOpen.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, pathsProtected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, quietIn.StatusCode);
        Assert.Null(Header(quietIn, "Remote-User"));
        Assert.Equal(HttpStatusCode.OK, openIn.StatusCode);
        Assert.Null(Header(openIn, "Remote-User"));
        Assert.Equal(HttpStatusCode.OK, offIn.StatusCode);
    }

    [Fact]
    public async Task An_app_whose_whole_allow_list_was_deleted_lets_in_nobody_new()
    {
        const int Friends = 77;
        await Factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = Friends, Name = "Check friends" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        var listed = await AddUserAsync("last-listed", GroupLevels.User);
        var listedCookie = await SessionCookieAsync(listed);
        var other = await SessionCookieAsync(await AddUserAsync("never-listed", GroupLevels.User));
        var boss = await AddUserAsync("list-admin", GroupLevels.Admin);
        var bossCookie = await SessionCookieAsync(boss);
        // The strictest app: Admins, plus one person and one group.
        var host = await AddAppAsync("lastentry", app => (app.MinGroupId, app.AllowedUserIds, app.AllowedGroupIds) = (GroupLevels.Admin, [listed.Id], [Friends]));
        async Task<HttpStatusCode> CheckAsync(string? cookie)
        {
            using var response = await SendAsync("/auth/check?app=auto", cookie, headers: App(host, "203.0.113.6"));
            return response.StatusCode;
        }

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Forbidden), (await CheckAsync(listedCookie), await CheckAsync(other)));

        using (var admin = await Factory.SignedInClientAsync(boss))
        {
            using var user = await admin.DeleteAsync(new Uri($"/api/v2/users/{listed.Id}", UriKind.Relative), TestContext.Current.CancellationToken);
            using var group = await admin.DeleteAsync(new Uri($"/api/v2/groups/{Friends}", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NoContent), (user.StatusCode, group.StatusCode));
        }

        await Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(TestContext.Current.CancellationToken);
        await Factory.UpdateAsync(async db =>
        {
            var app = await db.GatedApps.SingleAsync(a => a.Host == host, TestContext.Current.CancellationToken);
            Assert.Empty(app.AllowedUserIds);
            Assert.Empty(app.AllowedGroupIds);
        });
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await CheckAsync(listedCookie));
        Assert.Equal(HttpStatusCode.Forbidden, await CheckAsync(other));
        Assert.Equal(HttpStatusCode.OK, await CheckAsync(bossCookie));
    }

    [Fact]
    public async Task The_simulator_decides_like_the_check()
    {
        var host = await AddAppAsync("try", app => (app.Mode, app.MinGroupId, app.LanCidrs, app.PathRules) =
            (GateMode.Lan, GroupLevels.CoAdmin, ["192.168.0.0/24"], [new GatePathRule { Prefix = "/private", Access = GatePathAccess.LanOnly }]));
        var config = Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>();
        var hosts = Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.UnknownHosts>();
        var user = new HomePort.Web.Gate.ForwardAuthIdentity(int.MaxValue, "plain", null, GroupLevels.User, null);
        HomePort.Web.Gate.GateTrial Try(string path, HomePort.Web.Gate.ForwardAuthIdentity? caller, string from) =>
            HomePort.Web.Gate.GateSimulator.Try(config, hosts, [], new Uri($"https://{host}{path}"), caller, IPAddress.Parse(from))!;

        Assert.True(Try("/", null, "192.168.0.5").Allowed);
        Assert.Equal("Asked to sign in", Try("/", null, "203.0.113.6").Verdict);
        Assert.Equal("Refused (403): not allowed", Try("/", user, "203.0.113.6").Verdict);
        Assert.Equal("Refused (403): local network only", Try("/private/x", user, "203.0.113.6").Verdict);
        // As the check reads it: dot segments are kept, so every rule applies.
        Assert.Equal("Refused (403): local network only", Try("/private/../", null, "203.0.113.6").Verdict);
        Assert.Equal("Asked to sign in", Try("?next=/private", null, "203.0.113.6").Verdict);
        Assert.Null(HomePort.Web.Gate.GateSimulator.Try(config, hosts, [], new Uri("https://unknown.example.com/"), null, null));
    }

    [Fact]
    public async Task Health_checks_cover_apps_forward_auth_decides_for_while_the_gate_is_off()
    {
        var host = await AddAppAsync("health", app => app.MinGroupId = GroupLevels.User);
        var config = Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>();

        Assert.DoesNotContain(config.Routes, route => route.Host == host);
        Assert.Contains(config.HealthRoutes, route => route.Host == host);
    }

    [Fact]
    public async Task App_checks_are_written_to_the_access_log()
    {
        var host = await AddAppAsync("logged", app => app.MinGroupId = GroupLevels.User);

        using var refused = await SendAsync("/auth/check?app=auto", headers: [.. App(host, "203.0.113.6"), ("X-Forwarded-Uri", "/api?apikey=hidden"), ("X-Forwarded-Method", "POST")]);
        var line = string.Empty;
        for (var i = 0; i < 200 && line.Length == 0; i++)
        {
            await Task.Delay(50, Cancel);
            line = fixture.AccessLog.ToString().Split('\n').FirstOrDefault(l => l.Contains(host, StringComparison.Ordinal)) ?? string.Empty;
        }

        var entry = JsonElement.Parse(line.Trim());
        Assert.Equal(("POST", "/api", 401, "guest", true),
            (entry.GetProperty("method").GetString(), entry.GetProperty("path").GetString(), entry.GetProperty("status").GetInt32(),
                entry.GetProperty("user").GetString(), entry.GetProperty("forwardAuth").GetBoolean()));
    }

    [Fact]
    public async Task App_checks_show_the_maintenance_page_only_when_asked()
    {
        var user = await SessionCookieAsync(await AddUserAsync("maintenance-user", GroupLevels.User));
        var host = await AddAppAsync("maint", app => (app.MinGroupId, app.Maintenance, app.MaintenanceMessage) = (GroupLevels.User, true, "Back at noon"));

        using var ignored = await SendAsync("/auth/check?app=auto", user, headers: App(host, "203.0.113.6"));
        using var shown = await SendAsync("/auth/check?app=auto&maintenance=1", user, headers: App(host, "203.0.113.6"));
        // Signed out too, before any sign-in redirect, as the gate does.
        using var visitor = await SendAsync("/auth/check?app=auto&maintenance=1&redirect=1", headers: App(host, "203.0.113.6"));
        var up = await AddAppAsync("maintoff", app => app.MinGroupId = GroupLevels.User);
        using var working = await SendAsync("/auth/check?app=auto&maintenance=1", user, headers: App(up, "203.0.113.6"));

        Assert.Equal(HttpStatusCode.OK, ignored.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, shown.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, visitor.StatusCode);
        Assert.Equal(HttpStatusCode.OK, working.StatusCode);
        Assert.Contains("Back at noon", await shown.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        // Off the LAN, a LAN-only app says nothing about maintenance.
        var lanOnly = await AddAppAsync("maintlan", app => (app.Mode, app.LanCidrs, app.Maintenance, app.MaintenanceMessage) =
            (GateMode.LanOnly, ["192.168.0.0/24"], true, "Back at noon"));
        using var outside = await SendAsync("/auth/check?app=auto&maintenance=1", user, headers: App(lanOnly, "203.0.113.6"));
        using var inside = await SendAsync("/auth/check?app=auto&maintenance=1", user, headers: App(lanOnly, "192.168.0.10"));

        Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
        Assert.DoesNotContain("Back at noon", await outside.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, inside.StatusCode);
    }

    /// <summary>Adds an enabled gate app on a host of its own (the gate itself stays off) and returns its host.</summary>
    private async Task<string> AddAppAsync(string prefix, Action<GatedApp> configure)
    {
        var host = $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)] + ".example.com";
        await Factory.UpdateAsync(async db =>
        {
            var app = new GatedApp { Host = host, BackendUrl = "http://192.168.0.20:8080" };
            configure(app);
            db.GatedApps.Add(app);
            await db.SaveChangesAsync(Cancel);
        });
        await Factory.Services.GetRequiredService<HomePort.Web.Gate.Proxy.GateConfig>().ReloadAsync(Cancel);
        return host;
    }

    /// <summary>What a trusted proxy's sub-request says about the browser's request: the app's host and the client.</summary>
    private static (string, string)[] App(string host, string? clientIp) =>
        clientIp is null ? [("X-Forwarded-Host", host)] : [("X-Forwarded-Host", host), ("X-Forwarded-For", clientIp)];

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

/// <summary>
/// Runs alone (<see cref="ProcessWideState"/>): <see cref="AccessGeneration"/> is process-wide, so a test elsewhere
/// that bumps it would drop cached sessions too and could make this pass without the shared stamp.
/// </summary>
[Collection(nameof(ProcessWideState))]
public sealed class ForwardAuthSharedStampTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_revocation_another_process_publishes_applies_to_the_next_forward_auth_decision()
    {
        using var fixture = new ForwardAuthFixture();
        var factory = fixture.Factory;
        User user = null!;
        await factory.UpdateAsync(async db =>
        {
            user = new User { Username = "cli-revoked", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        string cookie;
        using (var signIn = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel))
        {
            var (name, value) = SigninFixture.FindCookie(signIn, AuthSetup.CookieName) ?? throw new InvalidOperationException("No session cookie");
            cookie = $"{name}={value}";
        }

        async Task<HttpStatusCode> CheckAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/auth/check?group=4", UriKind.Relative));
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
            using var response = await fixture.Client.SendAsync(request, Cancel);
            return response.StatusCode;
        }

        var warm = await CheckAsync();
        var generation = AccessGeneration.Current;
        // What the admin command does in its own process: revoke in the database (this process's generation doesn't
        // move), then publish a new shared stamp.
        await factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        await factory.UpdateAsync(db => SharedAccessStamp.WriteSharedAsync(db, DateTime.UtcNow, Cancel));
        // No clock moves: the very next decision sees it.
        var next = await CheckAsync();

        Assert.Equal(generation, AccessGeneration.Current);
        Assert.Equal(HttpStatusCode.OK, warm);
        Assert.Equal(HttpStatusCode.Unauthorized, next);
    }

    [Fact]
    public async Task A_revocation_published_before_the_journal_mode_switch_applies_to_the_next_decision()
    {
        using var fixture = new ForwardAuthFixture();
        var factory = fixture.Factory;
        User user = null!;
        await factory.UpdateAsync(async db =>
        {
            user = new User { Username = "journal-revoked", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync(Cancel);
        });
        string cookie;
        using (var signIn = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel))
        {
            var (name, value) = SigninFixture.FindCookie(signIn, AuthSetup.CookieName) ?? throw new InvalidOperationException("No session cookie");
            cookie = $"{name}={value}";
        }

        async Task<HttpStatusCode> CheckAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/auth/check?group=4", UriKind.Relative));
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
            using var response = await fixture.Client.SendAsync(request, Cancel);
            return response.StatusCode;
        }

        var warm = await CheckAsync();
        // A fresh version connection, as after an earlier switch: the next check reads its first data_version (the first
        // check has already done whatever it writes).
        factory.Services.GetRequiredService<DatabaseVersion>().Dispose();
        var again = await CheckAsync();
        // Another process revokes and publishes a new stamp; before forward auth looks again, an admin switches the
        // journal mode and back, which reopens the version connection: its data_version starts counting again, from where
        // the one before started.
        await factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));
        await factory.UpdateAsync(db => SharedAccessStamp.WriteSharedAsync(db, DateTime.UtcNow, Cancel));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var mode = await DatabaseJournal.ReadAsync(db, Cancel);
            Assert.NotEqual(mode, await DatabaseJournal.SetAsync(scope.ServiceProvider, db, mode == "WAL" ? "DELETE" : "WAL", Cancel));
            Assert.Equal(mode, await DatabaseJournal.SetAsync(scope.ServiceProvider, db, mode, Cancel));
        }

        var next = await CheckAsync();

        Assert.Equal(HttpStatusCode.OK, warm);
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Equal(HttpStatusCode.Unauthorized, next);
    }

    [Fact]
    public async Task The_database_version_moves_only_when_another_connection_commits()
    {
        using var fixture = new ForwardAuthFixture();
        var versions = fixture.Factory.Services.GetRequiredService<DatabaseVersion>();
        long Read()
        {
            using var scope = fixture.Factory.Services.CreateScope();
            return versions.Read(scope.ServiceProvider.GetRequiredService<HomePortDb>());
        }

        var first = Read();
        var again = Read();
        await fixture.Factory.UpdateAsync(db => SharedAccessStamp.WriteSharedAsync(db, DateTime.UtcNow, Cancel));
        var afterWrite = Read();

        Assert.Equal(first, again);
        Assert.NotEqual(again, afterWrite);
    }
}

public sealed class ForwardAuthUnitTests
{
    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("alice@example.com", "alice@example.com")]
    [InlineData("Organizr API", "Organizr API")]
    [InlineData("jos\u00e9", "jos%C3%A9")]
    [InlineData("jos%C3%A9", "jos%25C3%25A9")]
    [InlineData("ad\r\nmin", "ad%0D%0Amin")]
    [InlineData("evil\r\nSet-Cookie: x=1", "evil%0D%0ASet-Cookie: x=1")]
    [InlineData(" admin ", "%20admin%20")]
    [InlineData(null, "")]
    public void Header_values_are_always_sendable(string? value, string expected) =>
        Assert.Equal(expected, ForwardAuthEndpoints.HeaderValue(value));

    [Theory]
    [InlineData("jos\u00e9", "jos%C3%A9")]
    [InlineData("ad\r\nmin", "admin")]
    [InlineData(" admin", "admin")]
    [InlineData("a\tb", "ab")]
    public void Different_names_never_get_the_same_header(string first, string second) =>
        Assert.NotEqual(ForwardAuthEndpoints.HeaderValue(first), ForwardAuthEndpoints.HeaderValue(second));

    [Fact]
    public void Protected_hosts_are_host_names_or_wildcards_and_list_names_are_plain_host_names()
    {
        var (hosts, invalid) = GateSettings.Parse("A.example.com, *.example.com\n.b.example.com a.example.com", wildcards: true, GateSettings.MaxHosts);

        Assert.Equal(["a.example.com", "*.example.com", ".b.example.com"], hosts);
        Assert.Null(invalid);
        Assert.Equal("*.com", GateSettings.Parse("a.example.com, *.com", true, 10).Invalid);
        Assert.Equal("https://x", GateSettings.Parse("https://x", true, 10).Invalid);
        Assert.Equal("a_b.example.com", GateSettings.Parse("a_b.example.com", true, 10).Invalid);
        Assert.Equal("*", GateSettings.Parse("*", true, 10).Invalid);
        Assert.Equal(["nas.example.com"], GateSettings.Parse("NAS.example.com", wildcards: false, 10).Hosts);
        Assert.Equal("*.example.com", GateSettings.Parse("*.example.com", wildcards: false, 10).Invalid);
        Assert.Equal("1nas.example.com", GateSettings.Parse("1nas.example.com", wildcards: false, 10).Invalid);
        Assert.Equal("more than 1 names", GateSettings.Parse("a.example.com b.example.com", wildcards: false, 1).Invalid);
        Assert.Equal(".", GateSettings.Parse("a.example.com, .", wildcards: false, 10).Invalid);
        Assert.Equal("..", GateSettings.Parse("..", wildcards: false, 10).Invalid);
        Assert.Equal(".", GateSettings.Parse(".", wildcards: true, 10).Invalid);
        Assert.Equal("..", GateSettings.Parse("a.example.com ..", wildcards: true, 10).Invalid);
    }

    [Fact]
    public async Task Concurrent_questions_about_one_name_share_one_lookup_and_stale_answers_have_a_limit()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        lookups.Answers["slow.example.test"] = "10.0.0.5";

        var waiting = Enumerable.Range(0, 20).Select(_ => lookups.MatchAsync("slow.example.test", "10.0.0.5", cancel)).ToList();
        lookups.Hold.SetResult();
        var answers = await Task.WhenAll(waiting);
        var cached = await lookups.MatchAsync("SLOW.example.test", "10.0.0.5", cancel);
        var otherClient = await lookups.MatchAsync("slow.example.test", "10.0.0.6", cancel);
        var callsWhileFresh = lookups.Calls.Count;
        clock.Advance(HostNameLookups.Lifetime + TimeSpan.FromSeconds(1));
        lookups.TimingOut["slow.example.test"] = true;
        var stale = await lookups.MatchAsync("slow.example.test", "10.0.0.5", cancel);
        clock.Advance(HostNameLookups.Lifetime);
        var tooStale = await lookups.MatchAsync("slow.example.test", "10.0.0.5", cancel);

        Assert.All(answers, answer => Assert.Equal(HostNameMatch.Match, answer));
        Assert.Equal(HostNameMatch.Match, cached);
        Assert.Equal(HostNameMatch.NoMatch, otherClient);
        Assert.Equal(1, callsWhileFresh);
        Assert.Equal(HostNameMatch.Match, stale);
        Assert.Equal(HostNameMatch.Unknown, tooStale);
        // The first lookup, the background refresh (timed out, so the old answer stayed) and the one once it was too stale.
        Assert.Equal(3, lookups.Calls.Count);
    }

    [Fact]
    public async Task A_long_list_of_slow_names_is_looked_up_at_once_within_one_budget()
    {
        var cancel = TestContext.Current.CancellationToken;
        // The budget runs on timers only the test fires, and these lookups never end on their own.
        var timers = new ManualTimers();
        var lookups = new FakeHostNameLookups(timers) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var names = Enumerable.Range(0, GateSettings.MaxResolvableHostNames).Select(i => $"stuck{i}.example.test").ToList();
        var resolvable = names.ToHashSet(StringComparer.Ordinal);
        try
        {
            var deny = ClientLists.ContainsAsync(names, "10.0.0.5", resolvable, lookups, unknownIsListed: true, cancel);
            var allow = ClientLists.ContainsAsync(names, "10.0.0.5", resolvable, lookups, unknownIsListed: false, cancel);

            // Every name is already being looked up (once, shared by both lists): one after another, only the first would be.
            Assert.Equal(names.Order(StringComparer.Ordinal), lookups.Calls.Order(StringComparer.Ordinal));
            Assert.False(deny.IsCompleted || allow.IsCompleted);

            // One budget per list, not one per name: exactly two timers. Ending them ends both lists; a list that started
            // another budget would wait on it. The time limit only turns lists that never end into a failure, not a hang.
            Assert.Equal(2, timers.Count);
            timers.FireAll();
            var lists = Task.WhenAll(deny, allow);
            Assert.Same(lists, await Task.WhenAny(lists, timers.WaitForTimersAsync(3, cancel)).WaitAsync(TimeSpan.FromMinutes(2), cancel));
            var (denied, allowed) = (await deny, await allow);
            Assert.True(denied);
            Assert.False(allowed);
        }
        finally
        {
            lookups.Hold.TrySetResult();
        }
    }

    [Fact]
    public async Task Timeouts_are_unknown_and_not_cached_and_missing_names_are_kept_briefly()
    {
        var cancel = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var lookups = new FakeHostNameLookups(clock);
        lookups.TimingOut["timeout.example.test"] = true;
        lookups.NotFound["gone.example.test"] = true;

        var timeout = await lookups.MatchAsync("timeout.example.test", "10.0.0.5", cancel);
        var timeoutAgain = await lookups.MatchAsync("timeout.example.test", "10.0.0.5", cancel);
        var missing = await lookups.MatchAsync("gone.example.test", "10.0.0.5", cancel);
        var missingCached = await lookups.MatchAsync("gone.example.test", "10.0.0.5", cancel);
        var missingCalls = lookups.Calls.Count(n => n == "gone.example.test");
        clock.Advance(HostNameLookups.NotFoundLifetime);
        await lookups.MatchAsync("gone.example.test", "10.0.0.5", cancel);

        Assert.Equal(HostNameMatch.Unknown, timeout);
        Assert.Equal(HostNameMatch.Unknown, timeoutAgain);
        Assert.Equal(2, lookups.Calls.Count(n => n == "timeout.example.test"));
        Assert.Equal(HostNameMatch.NoMatch, missing);
        Assert.Equal(HostNameMatch.NoMatch, missingCached);
        Assert.Equal(1, missingCalls);
        Assert.Equal(2, lookups.Calls.Count(n => n == "gone.example.test"));
    }

    [Fact]
    public void The_cache_forgets_after_its_lifetime_the_sessions_end_or_an_access_change_and_never_grows_past_its_cap()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var cache = new ForwardAuthCache(clock);
        var identity = new ForwardAuthIdentity(1, "alice", null, GroupLevels.User, "User");
        var never = DateTimeOffset.MaxValue;

        cache.Add("a", identity, generation: Seven, never);
        var hit = cache.TryGet("a", Seven, out var found);
        var newerGeneration = cache.TryGet("a", Seven with { Local = 8 }, out _);
        cache.Add("b", identity, generation: Seven, never);
        cache.Add("c", identity, generation: Seven, clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        var afterSessionEnd = cache.TryGet("c", Seven, out _);
        var beforeLifetime = cache.TryGet("b", Seven, out _);
        clock.Advance(ForwardAuthCache.Lifetime);
        var afterLifetime = cache.TryGet("b", Seven, out _);
        for (var i = 0; i <= ForwardAuthCache.MaxEntries; i++)
        {
            cache.Add($"k{i}", identity, generation: Seven, never);
        }

        Assert.True(hit);
        Assert.Same(identity, found);
        Assert.False(newerGeneration);
        Assert.False(afterSessionEnd);
        Assert.True(beforeLifetime);
        Assert.False(afterLifetime);
        Assert.True(cache.Count <= ForwardAuthCache.MaxEntries);
    }

    private static readonly ForwardAuthGeneration Seven = new(7, string.Empty);

    [Fact]
    public async Task The_shared_stamp_is_read_again_only_after_the_database_changed_and_a_new_one_drops_what_was_cached()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var cache = new ForwardAuthCache(clock);
        var identity = new ForwardAuthIdentity(1, "alice", null, GroupLevels.User, "User");
        var stamp = "first";
        var reads = 0;
        Task<string?> ReadAsync()
        {
            reads++;
            return Task.FromResult<string?>(stamp);
        }

        var before = await cache.GenerationAsync(1, ReadAsync);
        cache.Add("a", identity, before, DateTimeOffset.MaxValue);
        // Past the old once-a-second refresh: time alone never makes it read again.
        clock.Advance(TimeSpan.FromSeconds(3));
        var unchanged = await cache.GenerationAsync(1, ReadAsync);
        // The admin command revoked something and published a new stamp, so the database version moved.
        stamp = "second";
        var after = await cache.GenerationAsync(2, ReadAsync);

        Assert.Equal("first", unchanged.Shared);
        Assert.Equal("second", after.Shared);
        Assert.Equal(2, reads);
        Assert.False(cache.TryGet("a", after, out _));
    }

    [Fact]
    public async Task A_burst_of_decisions_shares_one_read_of_the_shared_stamp_and_a_failed_read_isnt_kept()
    {
        var cache = new ForwardAuthCache(new ManualClock(DateTimeOffset.UtcNow));
        var hold = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<string?> ReadAsync()
        {
            Interlocked.Increment(ref reads);
            return hold.Task;
        }

        var burst = Enumerable.Range(0, 50).Select(_ => cache.GenerationAsync(7, ReadAsync)).ToList();
        hold.SetResult("stamp");
        var generations = await Task.WhenAll(burst);

        Assert.Equal(1, reads);
        Assert.All(generations, generation => Assert.Equal("stamp", generation.Shared));

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GenerationAsync(8, () => throw new InvalidOperationException("database busy")));
        Assert.Equal("again", (await cache.GenerationAsync(8, () => Task.FromResult<string?>("again"))).Shared);
    }

    [Fact]
    public async Task A_stamp_published_while_a_request_waited_for_the_lock_is_used_without_another_read()
    {
        var cache = new ForwardAuthCache(new ManualClock(DateTimeOffset.UtcNow));
        await cache.GenerationAsync(7, () => Task.FromResult<string?>("stamp"));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var sharedField = typeof(ForwardAuthCache).GetField("_shared", flags)!;
        var gate = (Lock)typeof(ForwardAuthCache).GetField("_sharedLock", flags)!.GetValue(cache)!;
        var published = sharedField.GetValue(cache);
        var reads = 0;

        // The request misses the fast path, then waits for the lock while another read publishes the stamp and finishes.
        sharedField.SetValue(cache, null);
        Task<ForwardAuthGeneration> waiting;
        gate.Enter();
        try
        {
            waiting = Task.Run(() => cache.GenerationAsync(7, () =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<string?>("redundant");
            }), TestContext.Current.CancellationToken);
            // The lock is thread-bound, so wait here without awaiting.
            Thread.Sleep(200);
            sharedField.SetValue(cache, published);
        }
        finally
        {
            gate.Exit();
        }

        Assert.Equal("stamp", (await waiting).Shared);
        Assert.Equal(0, reads);
    }
}
