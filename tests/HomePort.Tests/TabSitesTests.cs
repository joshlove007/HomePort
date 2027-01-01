using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Which site a tab leads to, and that a new one is confirmed first (docs/sso.md "What else asks for it").</summary>
public sealed partial class TabSitesTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string TabsUrl = "/api/admin/v1/tabs";

    private readonly HomePortFactory _factory = new() { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("https://app.example.com/a?b=//c.example#d", "https://app.example.com")]
    [InlineData("HTTPS://App.Example.COM.:443", "https://app.example.com")]
    [InlineData("http://app.example.com:8080/", "http://app.example.com:8080")]
    [InlineData("https://app.example.com:80/", "https://app.example.com:80")]
    [InlineData(@"https:\\app.example.com\x", "https://app.example.com")]
    [InlineData("https:/app.example.com", "https://app.example.com")]
    [InlineData("https://app.example.com?x@y.example", "https://app.example.com")]
    [InlineData("https://bücher.example/", "https://xn--bcher-kva.example")]
    [InlineData("http://[::1]:81/", "http://[::1]:81")]
    [InlineData("https://app.example.com/{username}", "https://app.example.com")]
    [InlineData("/app", null)]
    [InlineData("/app/{username}", null)]
    [InlineData("", null)]
    [InlineData("//app.example.com/", TabUrls.AnySite)]
    [InlineData(@"/\app.example.com/", TabUrls.AnySite)]
    [InlineData("/{group}/", TabUrls.AnySite)]
    [InlineData("https://{username}.example.com/", TabUrls.AnySite)]
    [InlineData("https://{domain}/", TabUrls.AnySite)]
    [InlineData("https://{email}/", TabUrls.AnySite)]
    [InlineData("https://app.example.com:{group_id}/", TabUrls.AnySite)]
    [InlineData("https://app.example.com%2ey.example/", TabUrls.AnySite)]
    [InlineData("https://straße.example/", TabUrls.AnySite)]
    [InlineData("https://app.example.com@y.example/", TabUrls.AnySite)]
    public void A_site_is_scheme_host_and_port_as_a_browser_reads_them(string url, string? site) => Assert.Equal(site, TabUrls.SiteOf(url));

    [Theory]
    [InlineData("https://known.example.com/other", null, false)]
    [InlineData("https://gated.example.com/", null, false)]
    [InlineData("https://portal.example.com/app/", null, false)]
    [InlineData("/app/", null, false)]
    [InlineData("https://known.example.com:8443/", null, true)]
    [InlineData("http://known.example.com/", null, true)]
    [InlineData("http://192.168.0.20:8989/", null, true)]
    [InlineData("https://new.example.net/", null, true)]
    [InlineData("https://{username}.example.com/", null, true)]
    [InlineData("https://known.example.com/", "http://192.168.0.77/", true)]
    public async Task A_session_confirms_a_new_site_for_a_new_or_changed_tab(string url, string? localUrl, bool asks)
    {
        await SetUpAsync();
        using var client = await CoAdminAsync();
        var id = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Name == "Notes").Select(t => t.Id).SingleAsync(Ct));
        var person = await _factory.QueryAsync(db => db.Sessions.Select(s => s.UserId).SingleAsync(Ct));
        (HttpMethod Method, string Path, object Body, object Confirmed)[] calls =
        [
            (HttpMethod.Post, TabsUrl, new { name = "One", image = "i", url, localUrl }, new { name = "One", image = "i", url, localUrl, currentPassword = Password }),
            (HttpMethod.Put, TabsUrl + "/by-name/Two", new { image = "i", url, localUrl }, new { image = "i", url, localUrl, currentPassword = Password }),
            (HttpMethod.Post, "/api/v2/tabs", new { name = "Three", image = "i", url, url_local = localUrl }, new { name = "Three", image = "i", url, url_local = localUrl, current_password = Password }),
            (HttpMethod.Patch, $"{TabsUrl}/{id}", new { url, localUrl }, new { url, localUrl, currentPassword = Password }),
            (HttpMethod.Put, $"/api/v2/tabs/{id}", new { url, url_local = localUrl }, new { url, url_local = localUrl, current_password = Password }),
        ];
        foreach (var (method, path, body, confirmed) in calls)
        {
            var before = await StateAsync();
            await Confirmed.HoursAreOverAsync(_factory.Services, person, Ct);

            var (status, text) = await SendAsync(client, method, path, body);

            Assert.True(asks == (status == HttpStatusCode.Forbidden), $"{method} {path}: {status} {text}");
            Assert.Equal(asks, before == await StateAsync());
            if (asks)
            {
                Assert.Contains("your password as current", text, StringComparison.Ordinal);
                (status, text) = await SendAsync(client, method, path, confirmed);
                Assert.True((int)status is 200 or 201, $"{method} {path}: {status} {text}");
            }

            await RestoreAsync();
        }
    }

    [Fact]
    public async Task Everything_else_about_a_tab_is_saved_without_asking()
    {
        await SetUpAsync();
        using var client = await CoAdminAsync();
        await _factory.UpdateAsync(db => db.Tabs.Where(t => t.Name == "Notes").ExecuteUpdateAsync(s => s.SetProperty(t => t.Url, "https://{username}@odd.example.com/"), Ct));
        var id = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Name == "Notes").Select(t => t.Id).SingleAsync(Ct));

        // Its address as it is, however odd, isn't a change.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, $"{TabsUrl}/{id}", new { url = "https://{username}@odd.example.com/", name = "Paper", image = "j", enabled = false, group = "Power User" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"/api/v2/tabs/{id}", new { name = "Pens", image = "k", order = 7, enabled = 1 })).Status);
    }

    [Fact]
    public async Task An_address_with_a_user_name_is_refused()
    {
        await SetUpAsync();
        using var client = await CoAdminAsync();
        foreach (var url in new[] { "https://known.example.com@y.example/", "https://alice:synthetic@known.example.com/", @"https:\\known.example.com@y.example" })
        {
            var (status, text) = await SendAsync(client, HttpMethod.Post, "/api/v2/tabs", new { name = "Odd", image = "i", url, current_password = Password });
            Assert.True(status == HttpStatusCode.UnprocessableEntity, text);
        }

        Assert.Equal(1, await _factory.QueryAsync(db => db.Tabs.CountAsync(t => t.Name == "Notes" || t.Name == "Odd", Ct)));
    }

    // Type 0 is a HomePort page, whose address needs no slash.
    [Theory]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,x", false)]
    [InlineData("/app\nx", false)]
    [InlineData("api/v2/page/homepage", true)]
    public async Task A_homeport_page_has_a_plain_address_too(string url, bool saved)
    {
        await SetUpAsync();
        using var client = await CoAdminAsync();
        var id = await _factory.QueryAsync(db => db.Tabs.Where(t => t.Name == "Notes").Select(t => t.Id).SingleAsync(Ct));
        var expected = saved ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity;
        Assert.Equal(expected, (await SendAsync(client, HttpMethod.Post, "/api/v2/tabs", new { name = "Page", image = "i", type = 0, url })).Status);
        Assert.Equal(expected, (await SendAsync(client, HttpMethod.Post, "/api/v2/tabs", new { name = "Local", image = "i", type = 0, url = "api/v2/page/homepage", url_local = url })).Status);
        Assert.Equal(expected, (await SendAsync(client, HttpMethod.Put, $"/api/v2/tabs/{id}", new { type = 0, url })).Status);
    }

    [Theory]
    [InlineData("https://xn--bücher.example/")]
    [InlineData("https://-ü.example/")]
    [InlineData("https://ü..example/")]
    public void An_address_that_cannot_be_read_never_counts_as_known(string url) => Assert.Equal(TabUrls.AnySite, TabUrls.SiteOf(url));

    [Fact]
    public async Task Tokens_and_the_api_key_are_not_asked_and_their_sites_are_known_afterwards()
    {
        await SetUpAsync();
        var admin = await _factory.AddUserAsync("alice", GroupLevels.Admin);
        string token, key;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            token = (await Confirmed.TokenAsync(scope.ServiceProvider, admin, "wiring", 30, [AgentScopes.Read, AgentScopes.ConfigApply], Ct)).Created!.Token;
            key = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Ct);
        }

        using var agent = _factory.AnonymousClient();
        agent.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using (var made = await agent.PostAsJsonAsync(new Uri(TabsUrl, UriKind.Relative), new { name = "Agent", image = "i", url = "https://agent.example.net/" }, Ct))
        {
            Assert.True(made.StatusCode == HttpStatusCode.Created, await made.Content.ReadAsStringAsync(Ct));
        }

        using var script = _factory.AnonymousClient();
        script.DefaultRequestHeaders.Add("Token", key);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(script, HttpMethod.Post, "/api/v2/tabs", new { name = "Script", image = "i", url = "https://script.example.net/" })).Status);

        using var client = await CoAdminAsync();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(client, HttpMethod.Post, TabsUrl, new { name = "Same", image = "i", url = "https://agent.example.net/b" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/api/v2/tabs", new { name = "Same too", image = "i", url = "https://script.example.net/b" })).Status);
    }

    [Fact]
    public async Task An_import_asks_once_and_names_the_new_sites()
    {
        await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var options = scope.ServiceProvider.GetRequiredService<HomePortOptions>();
        var caller = new CurrentUser(null, "carol", GroupLevels.CoAdmin, null);
        DashboardLink Link(string name, string url) => new(name, url, "", "fontawesome::link");
        DashboardLink[] links = [Link("A", "https://known.example.com/a"), Link("B", "https://b.example.net/"), Link("C", "https://b.example.net/c"), Link("D", "https://d.example.net:8443/")];
        var asked = 0;
        Task<AdminError?> Add(DashboardLink[] chosen, AdminError? answer) => AdminWrite.RunAsync(db, () => DashboardImport.AddAsync(db, caller, TimeProvider.System, chosen, GroupLevels.User, options, _ =>
        {
            asked++;
            return Task.FromResult(answer);
        }, Ct), Ct);

        Assert.Equal(["https://b.example.net", "https://d.example.net:8443"], await TabSites.NewAsync(db, options, [.. links.Select(link => link.Url)], Ct));
        Assert.NotNull(await Add(links, new AdminError(403, "Not confirmed")));
        Assert.Equal((1, 1), (asked, await db.Tabs.CountAsync(t => t.Url!.Contains("example.") && t.GroupId == GroupLevels.User, Ct)));

        Assert.Null(await Add(links, null));
        Assert.Equal(2, asked);
        Assert.Null(await Add([Link("E", "https://b.example.net/e")], null));
        Assert.Equal(2, asked);
        Assert.Equal(422, (await Add([Link("F", "https://b.example.net@y.example/")], null))?.Status);
    }

    // A tab, a gated app and a Co-Admin with a password.
    private async Task SetUpAsync()
    {
        var carol = await _factory.AddUserAsync("carol", GroupLevels.CoAdmin);
        await _factory.UpdateAsync(async db =>
        {
            await db.Users.Where(u => u.Id == carol.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, LocalPasswords.Hash(carol, Password)), Ct);
            db.Tabs.Add(new Tab { Name = "Notes", Url = "https://known.example.com/", Image = "i", Enabled = true, GroupId = GroupLevels.User });
            db.GatedApps.Add(new GatedApp { Host = "gated.example.com", BackendUrl = "http://192.168.0.20:8989/", MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Ct);
        });
    }

    // A confirmed address is a known one: the next call starts from the first ones again.
    private Task RestoreAsync() => _factory.UpdateAsync(async db =>
    {
        await db.Tabs.Where(t => t.Name == "One" || t.Name == "Two" || t.Name == "Three").ExecuteDeleteAsync(Ct);
        await db.Tabs.Where(t => t.Name == "Notes").ExecuteUpdateAsync(s => s.SetProperty(t => t.Url, "https://known.example.com/").SetProperty(t => t.LocalUrl, (string?)null), Ct);
    });

    private Task<string> StateAsync() => _factory.QueryAsync(async db =>
        string.Join('\n', (await db.Tabs.AsNoTracking().OrderBy(t => t.Id).ToListAsync(Ct)).Select(t => $"{t.Id} {t.Name} {t.Url} {t.LocalUrl}")));

    private async Task<HttpClient> CoAdminAsync() =>
        await _factory.SignedInClientAsync(await _factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "carol", Ct)));

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body, body.GetType()) };
        if (path.StartsWith("/api/admin/", StringComparison.Ordinal))
        {
            request.Headers.Add("RequestVerificationToken", FormKey().Match(await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct)).Groups[1].Value);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"")]
    private static partial Regex FormKey();
}
