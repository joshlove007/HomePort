using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.AdminApi;

/// <summary>The setup token of a fresh install: one successful use, only while no Admin exists, only from nearby, for an hour.</summary>
public sealed class SetupTokenTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Password = "Correct-horse-battery-9";

    private static readonly string[] AgentScopes = ["read", "config:plan"];

    // Test hosts start without the setup token (HomePortFactory); these tests are about it.
    private static readonly (string, string) SetupOn = ("HomePort:Setup:Enabled", "true");

    private static async Task<string> TokenFileAsync(HomePortFactory factory)
    {
        _ = factory.Services;
        return (await File.ReadAllTextAsync(Path.Combine(factory.DataPath, "setup-token"), Cancel)).Trim();
    }

    private static async Task<HttpResponseMessage> SetupAsync(HomePortFactory factory, string? token, object body, string address = "192.168.1.20", string? forwardedFor = null)
    {
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/admin/v1/setup", UriKind.Relative)) { Content = JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.Add(HomePortFactory.RemoteAddressHeader, address);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static object Body(string password = Password, object? agentToken = null) => new
    {
        admin = new { username = "alex", email = "alex@example.test", password },
        agentToken,
    };

    private static Task<bool> IsFrontDoorAsync(HomePortFactory factory) =>
        factory.QueryAsync(db => PortalMode.IsFrontDoorAsync(new SettingsStore(db, TimeProvider.System), Cancel));

    [Fact]
    public async Task Setup_can_make_homeport_the_front_door_only_and_refuses_an_unknown_portal_mode()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        var admin = new { username = "alex", password = Password };

        using var unknown = await SetupAsync(factory, token, new { admin, portalMode = "kiosk" });
        var nobodyYet = !await factory.QueryAsync(db => db.Users.AnyAsync(Cancel));
        using var made = await SetupAsync(factory, token, new { admin, portalMode = "front-door" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal("setup.invalid-portalmode", (await AdminApiTests.ProblemAsync(unknown)).GetProperty("code").GetString());
        Assert.True(nobodyYet);
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        Assert.True(await IsFrontDoorAsync(factory));
        var audit = await factory.QueryAsync(db => db.AuditLog.SingleAsync(a => a.Action == "config.update", Cancel));
        Assert.Equal(("setup", "Portal mode: full -> front-door"), (audit.Via, audit.Detail));
    }

    [Fact]
    public async Task Setup_makes_the_first_admin_and_an_agent_token_and_then_the_token_is_dead()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        Assert.StartsWith(SetupToken.Prefix, token, StringComparison.Ordinal);

        using var response = await SetupAsync(factory, token, Body(agentToken: new { agentName = "Claude Code on nas", days = 1 }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var result = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("alex", result.GetProperty("admin").GetProperty("username").GetString());
        var agentToken = result.GetProperty("agentToken").GetProperty("token").GetString()!;
        Assert.Equal("Claude Code on nas for alex", result.GetProperty("agentToken").GetProperty("name").GetString());
        // No scopes named: the agent reads and proposes, and a person approves every change.
        Assert.Equal(["read", "config:plan"], result.GetProperty("agentToken").GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain(Password, result.ToString(), StringComparison.Ordinal);

        var admin = await factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == "alex", Cancel));
        Assert.Equal(GroupLevels.Admin, admin.GroupId);
        Assert.Equal("setup", (await factory.QueryAsync(db => db.AuditLog.SingleAsync(a => a.Action == "setup.complete", Cancel))).Via);
        Assert.Equal("setup", (await factory.QueryAsync(db => db.AuditLog.SingleAsync(a => a.Action == "user.create", Cancel))).Via);
        Assert.False(File.Exists(Path.Combine(factory.DataPath, "setup-token")));
        // No portalMode: the full portal, as before.
        Assert.False(await IsFrontDoorAsync(factory));

        // The agent token works on the admin API...
        using var client = factory.AnonymousClient();
        using var overview = AdminApiTests.Request(HttpMethod.Get, "/api/admin/v1/overview", agentToken);
        using (var read = await client.SendAsync(overview, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        // ...and the setup token never again.
        using var again = await SetupAsync(factory, token, Body());
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        Assert.Equal("setup.closed", (await AdminApiTests.ProblemAsync(again)).GetProperty("code").GetString());
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Message.Contains(agentToken, StringComparison.Ordinal) || e.Message.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Setup_refuses_wrong_tokens_far_addresses_and_weak_passwords_and_closes_once_an_admin_exists()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);

        using (var wrong = await SetupAsync(factory, SetupToken.Prefix + new string('a', 43), Body()))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal("setup.token-refused", (await AdminApiTests.ProblemAsync(wrong)).GetProperty("code").GetString());
        }

        using (var far = await SetupAsync(factory, token, Body(), address: "8.8.8.8"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, far.StatusCode);
            Assert.Equal("setup.address", (await AdminApiTests.ProblemAsync(far)).GetProperty("code").GetString());
        }

        // Forwarded by a proxy HomePort doesn't trust: the private address is only the proxy's.
        using (var proxied = await SetupAsync(factory, token, Body(), address: "172.17.0.1", forwardedFor: "8.8.4.4"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, proxied.StatusCode);
        }

        // A refused setup leaves the token usable for the next try.
        using (var weak = await SetupAsync(factory, token, Body(password: "short"), address: "10.1.2.3"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
            Assert.DoesNotContain("short", await weak.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }

        Assert.False(await factory.QueryAsync(db => db.Users.AnyAsync(Cancel)));

        // An Admin made another way (admin create-admin, an import) closes setup at once.
        await factory.AddUserAsync("someone", GroupLevels.Admin);
        using var closed = await SetupAsync(factory, token, Body(), address: "10.1.2.4");
        Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        Assert.Equal("setup.closed", (await AdminApiTests.ProblemAsync(closed)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Setup_is_rate_limited_per_address()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        _ = await TokenFileAsync(factory);
        HttpStatusCode last = default;
        for (var i = 0; i <= AdminApiRateLimits.SetupCalls; i++)
        {
            using var response = await SetupAsync(factory, SetupToken.Prefix + "nope", Body(), address: "192.168.7.7");
            last = response.StatusCode;
            if (last == HttpStatusCode.TooManyRequests)
            {
                Assert.True(response.Headers.RetryAfter is not null);
                Assert.Equal("rate-limited", (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString());
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task An_expired_setup_token_says_setup_is_closed()
    {
        var clock = new AccountCompatTests.ShiftedClock();
        using var factory = new HomePortFactory { Settings = [SetupOn], TestServices = services => services.AddSingleton(new SetupToken(clock)) };
        var token = await TokenFileAsync(factory);
        clock.Offset = SetupToken.Lifetime + TimeSpan.FromMinutes(1);

        using var response = await SetupAsync(factory, token, Body());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("setup.closed", (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString());
        Assert.False(await factory.QueryAsync(db => db.Users.AnyAsync(Cancel)));
    }

    [Fact]
    public async Task Setup_can_make_a_service_token_limited_to_its_owners_items()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);

        using (var unlimited = await SetupAsync(factory, token, Body(agentToken: new { kind = "service", agentName = "Rigging on nas", scopes = AgentScopes })))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unlimited.StatusCode);
            Assert.Equal("token.invalid-ownerscope", (await AdminApiTests.ProblemAsync(unlimited)).GetProperty("code").GetString());
        }

        // An explicit empty list is refused, never taken for the defaults.
        using (var none = await SetupAsync(factory, token, Body(agentToken: new { kind = "service", agentName = "Rigging on nas", ownerScope = "rigging", scopes = Array.Empty<string>() })))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, none.StatusCode);
            Assert.Equal("token.invalid-scopes", (await AdminApiTests.ProblemAsync(none)).GetProperty("code").GetString());
        }

        using var response = await SetupAsync(factory, token,
            Body(agentToken: new { kind = "service", agentName = "Rigging on nas", ownerScope = "rigging", scopes = AgentScopes }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)).GetProperty("agentToken").GetProperty("id").GetInt32();
        var row = await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == id, Cancel));
        Assert.Equal((ApiToken.KindService, "rigging"), (row.Kind, row.OwnerScope));
        Assert.True(row.Expires > DateTime.UtcNow.AddDays(ApiTokensAdmin.AgentMaxDays));
    }

    [Fact]
    public async Task The_setup_token_command_prints_it_only_while_there_is_no_admin()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);

        async Task<(int Code, string Output)> RunAsync()
        {
            using var output = new StringWriter();
            var code = await HomePort.Web.Admin.AdminCommands.RunAsync(HomePort.Web.Admin.AdminCommands.Parse(["setup-token"])!, factory.Services, TextReader.Null, output);
            return (code, output.ToString());
        }

        Assert.Equal((0, token + Environment.NewLine), await RunAsync());
        var audit = await factory.QueryAsync(db => db.AuditLog.SingleAsync(a => a.Action == "admin-cli.setup-token", Cancel));
        Assert.DoesNotContain(token, audit.Detail, StringComparison.Ordinal);

        await factory.AddUserAsync("someone", GroupLevels.Admin);
        var (code, output) = await RunAsync();
        Assert.Equal(1, code);
        Assert.DoesNotContain(token, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_password_can_come_from_a_secret_file_but_only_from_that_folder()
    {
        using var secrets = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(secrets.Path, "admin_pw"), Password + "\n", Cancel);
        using var factory = new HomePortFactory { Settings = [SetupOn, ("HomePort:Setup:PasswordFileFolder", secrets.Path)] };
        var token = await TokenFileAsync(factory);

        using (var outside = await SetupAsync(factory, token, new { admin = new { username = "alex", passwordFile = Path.Combine(secrets.Path, "..", "elsewhere") } }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, outside.StatusCode);
            Assert.Equal("setup.invalid-passwordfile", (await AdminApiTests.ProblemAsync(outside)).GetProperty("code").GetString());
        }

        using var response = await SetupAsync(factory, token, new { admin = new { username = "alex", passwordFile = Path.Combine(secrets.Path, "admin_pw") } }, address: "127.0.0.1");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var admin = await factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == "alex", Cancel));
        Assert.True(HomePort.Web.Auth.LocalPasswords.Verify(admin, Password, out _));
    }

    [Fact]
    public async Task A_proxy_that_does_not_name_its_client_is_not_nearby()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn, ("HomePort:TrustedProxyNetworks:0", "10.9.0.0/16")] };
        var token = await TokenFileAsync(factory);

        // A proxy that says it's one (here X-Real-IP) without a client HomePort believes, trusted or not.
        foreach (var address in new[] { "10.9.0.2", "127.0.0.1" })
        {
            using var proxied = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/admin/v1/setup", UriKind.Relative)) { Content = JsonContent.Create(Body()) };
            proxied.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            proxied.Headers.Add(HomePortFactory.RemoteAddressHeader, address);
            proxied.Headers.Add("X-Real-IP", "8.8.8.8");
            using var client = factory.AnonymousClient();
            using var response = await client.SendAsync(proxied, Cancel);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("setup.address", (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString());
        }

        using (var internet = await SetupAsync(factory, token, Body(), address: "10.9.0.2", forwardedFor: "8.8.8.8"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, internet.StatusCode);
        }

        // A call made on the Docker host arrives from the trusted gateway with no proxy header: that address is the caller.
        using var onTheHost = await SetupAsync(factory, token, Body(), address: "10.9.0.1");
        Assert.Equal(HttpStatusCode.Created, onTheHost.StatusCode);
    }

    [Fact]
    public async Task A_password_file_must_be_a_small_regular_file_reached_without_links()
    {
        using var folder = new TempDirectory();
        using var outside = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "big"), new string('x', 2000), Cancel);
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "elsewhere"), Password, Cancel);

        Assert.Null(await SetupEndpoints.ReadPasswordFileAsync(folder.Path, Path.Combine(folder.Path, "big"), Cancel));
        Assert.Null(await SetupEndpoints.ReadPasswordFileAsync(folder.Path, folder.Path, Cancel));
        // A path that makes no sense is refused like any other bad file, not a server error.
        Assert.Null(await SetupEndpoints.ReadPasswordFileAsync(folder.Path, Path.Combine(folder.Path, "bad\0name"), Cancel));
        // Only the first line counts, spaces kept: a second line couldn't be typed at sign-in.
        await File.WriteAllTextAsync(Path.Combine(folder.Path, "two-lines"), " correct horse \r\nsecond line\n", Cancel);
        Assert.Equal(" correct horse ", await SetupEndpoints.ReadPasswordFileAsync(folder.Path, Path.Combine(folder.Path, "two-lines"), Cancel));
        // A named pipe is never opened: that would wait for a writer while the setup token stays claimed.
        if (!OperatingSystem.IsWindows() && File.Exists("/usr/bin/mkfifo"))
        {
            var pipe = Path.Combine(folder.Path, "pipe");
            using (var mkfifo = System.Diagnostics.Process.Start("/usr/bin/mkfifo", pipe)!)
            {
                await mkfifo.WaitForExitAsync(Cancel);
            }

            Assert.Null(await Task.Run(() => SetupEndpoints.ReadPasswordFileAsync(folder.Path, pipe, Cancel), Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        }
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder.Path, "link"), Path.Combine(outside.Path, "elsewhere"));
            Directory.CreateSymbolicLink(Path.Combine(folder.Path, "dir"), outside.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This machine doesn't let the tests make symbolic links.");
        }

        Assert.Null(await SetupEndpoints.ReadPasswordFileAsync(folder.Path, Path.Combine(folder.Path, "link"), Cancel));
        Assert.Null(await SetupEndpoints.ReadPasswordFileAsync(folder.Path, Path.Combine(folder.Path, "dir", "elsewhere"), Cancel));
    }

    [Fact]
    public async Task A_fresh_install_shows_the_first_run_card_which_makes_the_admin_with_the_setup_token()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();
        const string ip = "192.168.1.20";

        using var cardRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        cardRequest.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var cardResponse = await client.SendAsync(cardRequest, Cancel);
        var card = await cardResponse.Content.ReadAsStringAsync(Cancel);
        using var wrong = await SetupFormAsync(client, ip, SetupToken.Prefix + new string('a', 43), Password, Password);
        using var mismatch = await SetupFormAsync(client, ip, token, Password, Password + "x");
        var nobodyYet = await factory.QueryAsync(db => db.Users.AnyAsync(Cancel));
        using var made = await SetupFormAsync(client, ip, token, Password, Password);

        Assert.Contains("Finish setting up HomePort", card, StringComparison.Ordinal);
        // Not in a container: the file to open, and no docker commands that can't work here.
        Assert.Contains(Path.Combine(factory.DataPath, "setup-token"), WebUtility.HtmlDecode(card), StringComparison.Ordinal);
        Assert.DoesNotContain("docker", card, StringComparison.Ordinal);
        Assert.DoesNotContain(token, card, StringComparison.Ordinal);
        var wrongPage = await wrong.Content.ReadAsStringAsync(Cancel);
        var mismatchPage = await mismatch.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("That setup token didn&#x27;t work", wrongPage, StringComparison.Ordinal);
        Assert.Matches("<input id=\"firstrun-token\"[^>]* aria-describedby=\"firstrun-error\" aria-invalid=\"true\" autofocus", wrongPage);
        Assert.Contains("The two passwords don&#x27;t match", mismatchPage, StringComparison.Ordinal);
        Assert.Matches("<input id=\"firstrun-password\"[^>]* aria-describedby=\"firstrun-error firstrun-password-hint\" aria-invalid=\"true\" autofocus", mismatchPage);
        Assert.DoesNotContain("autofocus", card, StringComparison.Ordinal);
        // A mistake elsewhere keeps the token that was typed, in an answer nothing stores. A refused one has to be replaced.
        Assert.Matches($"<input id=\"firstrun-token\"[^>]* value=\"{token}\"", mismatchPage);
        Assert.True(mismatch.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(Password, mismatchPage, StringComparison.Ordinal);
        Assert.DoesNotMatch("<input id=\"firstrun-token\"[^>]* value=\"hps_", wrongPage);
        Assert.DoesNotContain(factory.Logs.Entries, e => !e.Message.StartsWith("HomePort has no Admin yet", StringComparison.Ordinal) && e.Message.Contains(token, StringComparison.Ordinal));
        Assert.False(nobodyYet);
        // The new Admin is signed in and lands on the Overview.
        Assert.Equal(HttpStatusCode.Redirect, made.StatusCode);
        Assert.Equal("/admin", made.Headers.Location?.AbsolutePath);
        Assert.NotNull(SigninFixture.FindCookie(made, HomePort.Web.Auth.AuthSetup.CookieName));
        var admin = await factory.QueryAsync(db => db.Users.SingleAsync(Cancel));
        Assert.Equal(("alex", GroupLevels.Admin), (admin.Username, admin.GroupId));
        Assert.Equal("setup", (await factory.QueryAsync(db => db.AuditLog.SingleAsync(a => a.Action == "setup.complete", Cancel))).Via);
        Assert.False(File.Exists(Path.Combine(factory.DataPath, "setup-token")));
        // From now on, the normal sign-in page.
        using var later = factory.AnonymousClient();
        var signIn = await later.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);
        Assert.DoesNotContain("Finish setting up HomePort", signIn, StringComparison.Ordinal);
        Assert.DoesNotContain(factory.Logs.Entries, e => e.Message.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_first_run_card_has_no_setup_form_for_far_away_addresses()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "8.8.8.8");
        using var page = await client.SendAsync(request, Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        using var posted = await SigninFixture.PostFormAsync(client, "8.8.8.8", new Uri("/signin", UriKind.Relative), html, "setup",
            ("SetupToken", token), ("Username", "alex"), ("Password", Password), ("Confirm", Password));

        Assert.Contains("only be set up from the computer it runs on", html, StringComparison.Ordinal);
        Assert.Contains("admin create-admin", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"SetupToken\"", html, StringComparison.Ordinal);
        // Nothing about this server's folders, and never a token sent from there.
        Assert.DoesNotContain(factory.DataPath, WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotContain(AppContext.BaseDirectory, WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotContain(token, await posted.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.Redirect, posted.StatusCode);
        Assert.False(await factory.QueryAsync(db => db.Users.AnyAsync(Cancel)));
    }

    [Fact]
    public async Task A_setup_token_that_ran_out_while_the_card_was_open_says_so_after_the_post()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();
        const string ip = "192.168.1.21";
        using var get = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        get.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var page = await client.SendAsync(get, Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        factory.Services.GetRequiredService<SetupToken>().Close();

        using var posted = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "setup",
            ("SetupToken", token), ("Username", "alex"), ("Password", Password), ("Confirm", Password));
        var answer = await posted.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Contains("Setup is closed", answer, StringComparison.Ordinal);
        Assert.Contains("Stop HomePort and start it again", answer, StringComparison.Ordinal);
        Assert.False(await factory.QueryAsync(db => db.Users.AnyAsync(Cancel)));
    }

    [Theory]
    [InlineData("0123456789ab", "0123456789ab")]
    [InlineData("nas", "<container>")]
    public async Task In_a_container_the_first_run_card_gives_commands_for_that_container(string hostName, string container)
    {
        using var factory = new HomePortFactory
        {
            Settings = [SetupOn],
            TestServices = services => services.AddSingleton(new HostCommands(inContainer: true, hostName, "/app/HomePort.Web.dll")),
        };
        await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();

        var near = await CardAsync("192.168.1.23");
        var far = await CardAsync("8.8.8.8");
        factory.Services.GetRequiredService<SetupToken>().Close();
        var ranOut = await CardAsync("192.168.1.23");

        Assert.Contains($">docker exec {container} dotnet HomePort.Web.dll admin setup-token<", near, StringComparison.Ordinal);
        Assert.Contains($">docker exec -it {container} dotnet HomePort.Web.dll admin create-admin <user><", near, StringComparison.Ordinal);
        Assert.Equal(container == HostCommands.AnyContainer, near.Contains(">docker ps<", StringComparison.Ordinal));
        Assert.Contains($">docker restart {container}<", ranOut, StringComparison.Ordinal);
        Assert.Contains(">docker exec -it <container> dotnet HomePort.Web.dll admin create-admin <user><", far, StringComparison.Ordinal);
        Assert.Contains(factory.Logs.Entries, e => e.Message.StartsWith("HomePort has no Admin yet", StringComparison.Ordinal) && e.Message.Contains($"docker exec -it {container} dotnet", StringComparison.Ordinal));

        async Task<string> CardAsync(string ip)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
            using var page = await client.SendAsync(request, Cancel);
            return WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync(Cancel));
        }
    }

    [Fact]
    public async Task A_setup_post_after_someone_else_finished_setup_says_so()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();
        const string ip = "192.168.1.22";
        using var get = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        get.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var page = await client.SendAsync(get, Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        await factory.AddUserAsync("made-on-the-server", GroupLevels.Admin);

        using var posted = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "setup",
            ("SetupToken", token), ("Username", "alex"), ("Password", Password), ("Confirm", Password));

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Contains("Someone finished setting up HomePort meanwhile", await posted.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.False(await factory.QueryAsync(db => db.Users.AnyAsync(u => u.Username == "alex", Cancel)));
    }

    [Fact]
    public async Task With_the_setup_token_off_a_fresh_install_shows_the_sign_in_form()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:Setup:Enabled", "false")] };
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "192.168.1.20");

        using var page = await client.SendAsync(request, Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);

        Assert.DoesNotContain("Finish setting up HomePort", html, StringComparison.Ordinal);
        Assert.Contains("id=\"signin-password\"", html, StringComparison.Ordinal);
    }

    private static async Task<HttpResponseMessage> SetupFormAsync(HttpClient client, string ip, string token, string password, string confirm, string mode = PortalMode.Full,
        string username = "alex", string email = "alex@example.test") =>
        await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "setup",
            ("SetupToken", token), ("Username", username), ("Email", email), ("Password", password), ("Confirm", confirm), ("Mode", mode));

    [Theory]
    [InlineData("alex", "not-an-email", "firstrun-email")]
    [InlineData("alex", "kid@example.test", "firstrun-email")]
    [InlineData("kid", "alex@example.test", "firstrun-username")]
    [InlineData(" ", "alex@example.test", "firstrun-username")]
    [InlineData("jo\u0007sh", "alex@example.test", "firstrun-username")]
    [InlineData("al ex!", "alex@example.test", "firstrun-username")]
    [InlineData("alex", "jo\u0007sh@example.test", "firstrun-email")]
    public async Task The_first_run_card_marks_the_user_name_or_the_email_whichever_was_refused(string username, string email, string field)
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Username = "kid", Email = "kid@example.test", GroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        using var client = factory.AnonymousClient();

        using var response = await SetupFormAsync(client, "192.168.1.20", token, Password, Password, username: username, email: email);
        var page = await response.Content.ReadAsStringAsync(Cancel);

        var hint = field == "firstrun-username" ? " firstrun-username-hint" : string.Empty;
        Assert.Matches($"<input id=\"{field}\"[^>]* aria-describedby=\"firstrun-error{hint}\" aria-invalid=\"true\" autofocus", page);
        Assert.Equal(1, Regex.Count(page, "aria-invalid"));
        Assert.Equal(1, Regex.Count(page, " autofocus"));
    }

    [Theory]
    [InlineData(PortalMode.Full, false)]
    [InlineData(PortalMode.FrontDoor, true)]
    public async Task The_first_run_card_asks_how_homeport_will_be_used_and_keeps_the_answer(string mode, bool frontDoor)
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        var token = await TokenFileAsync(factory);
        using var client = factory.AnonymousClient();
        const string ip = "192.168.1.20";

        using var cardRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        cardRequest.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var cardResponse = await client.SendAsync(cardRequest, Cancel);
        var card = await cardResponse.Content.ReadAsStringAsync(Cancel);
        using var made = await SetupFormAsync(client, ip, token, Password, Password, mode);

        Assert.Contains("How will you use HomePort?", card, StringComparison.Ordinal);
        Assert.Contains("<input type=\"radio\" name=\"Mode\" value=\"full\" checked", card, StringComparison.Ordinal);
        Assert.Contains("<input type=\"radio\" name=\"Mode\" value=\"front-door\" />", card, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, made.StatusCode);
        Assert.Equal(frontDoor, await IsFrontDoorAsync(factory));
    }

    [Fact]
    public void A_setup_token_expires_and_works_only_once()
    {
        var clock = new StoppedClock(new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero));
        var setup = new SetupToken(clock);
        var token = setup.Issue();

        Assert.False(setup.TryClaim(token + "x"));
        Assert.True(setup.TryClaim(token));
        Assert.False(setup.TryClaim(token)); // held by the running setup
        setup.Release();
        Assert.True(setup.TryClaim(token));
        setup.Complete();
        Assert.False(setup.TryClaim(token));
        Assert.Null(setup.Expires);

        var late = setup.Issue();
        clock.Now += SetupToken.Lifetime;
        Assert.False(setup.TryClaim(late));
    }

    [Fact]
    public async Task No_setup_token_is_made_once_an_admin_exists()
    {
        using var factory = new HomePortFactory { Settings = [SetupOn] };
        _ = await TokenFileAsync(factory);
        await factory.AddUserAsync("root", GroupLevels.Admin);
        var token = new SetupToken(TimeProvider.System);
        var options = factory.Services.GetRequiredService<HomePortOptions>();

        await new SetupTokenStartup(factory.Services.GetRequiredService<IServiceScopeFactory>(), token, new SetupOptions(), options,
            HostCommands.Current, NullLogger<SetupTokenStartup>.Instance).StartAsync(Cancel);

        Assert.Null(token.Expires);
        Assert.False(File.Exists(Path.Combine(factory.DataPath, "setup-token")));
    }

    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
