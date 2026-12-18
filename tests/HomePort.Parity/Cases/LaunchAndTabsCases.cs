using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #25-35: the bootstrap payload, tabs and categories.</summary>
public sealed class LaunchAndTabsCases(ParityEnvironment env)
{
    private static readonly ParityRules Launch = new()
    {
        SameValues = ["response.data.user.username", "response.data.user.groupID", "response.data.user.loggedin"],
        Divergences = [KnownDivergences.StatusOmitsHostDetails, KnownDivergences.NoSecretsInApi, KnownDivergences.LaterFeatures, KnownDivergences.SsoUrlsForAllowedCallers],
    };

    [ParityFact]
    public async Task Case25_launch_lists_the_tabs_alice_may_see()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/launch") with { As = "alice" }, Launch);

        Assert.Equal(TabNames(result.Baseline), TabNames(result.HomePort));
        Assert.Equal("4", result.HomePort.Value("response.data.user.groupID"));
        var sso = Assert.IsType<JsonObject>(result.HomePort.Node("response.data.sso"));
        Assert.Superset(new HashSet<string> { "myPlexAccessToken", "id_token", "jellyfin_credentials", "komga_token" }, sso.Select(p => p.Key).ToHashSet());
    }

    [ParityFact]
    public async Task Case26_launch_shows_a_guest_only_guest_tabs()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/launch"), Launch);

        Assert.Equal(TabNames(result.Baseline), TabNames(result.HomePort));
        Assert.Equal(["Welcome"], TabNames(result.HomePort));
    }

    [ParityFact]
    public async Task Case27_tab_editor_is_not_for_users()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/tabs") with { As = "alice" });

        Assert.Equal(401, result.HomePort.Status);
        Assert.Equal("Not Authorized", result.HomePort.Value("response.message"));
    }

    [ParityFact]
    public async Task Case28_tab_editor_with_the_api_key()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/tabs") with { WithApiKey = true }, new() { Divergences = [KnownDivergences.NoSecretsInApi] });

        Assert.Superset(new HashSet<string> { "tabs", "categories", "groups" }, Assert.IsType<JsonObject>(result.HomePort.Node("response.data")).Select(p => p.Key).ToHashSet());
    }

    [ParityFact]
    public async Task Case29_new_tab_gets_the_defaults()
    {
        var name = "New" + FakeInstall.RandomText(8);
        var create = ParityRequest.Post("/api/v2/tabs") with
        {
            WithApiKey = true,
            Json = JsonSerializer.Serialize(new { name, url = "https://new.example.test", image = "fontawesome::star" }),
        };

        var created = await env.AssertSameAsync(create);
        var listed = await env.SendAsync(ParityRequest.Get("/api/v2/tabs") with { WithApiKey = true });

        Assert.Equal("Tab added", created.HomePort.Value("response.message"));
        foreach (var snapshot in new[] { listed.HomePort, listed.Baseline })
        {
            var tabs = Assert.IsType<JsonArray>(snapshot.Node("response.data.tabs"));
            var tab = tabs.Single(t => t?["name"]?.ToString() == name)!;
            var highestOther = tabs.Where(t => t != tab).Max(t => int.Parse(t!["order"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("1", tab["type"]?.ToString());
            Assert.True(ParityComparer.SameValue(JsonValue.Create(0), tab["enabled"]), $"{snapshot.Target}: a new tab starts disabled.");
            Assert.Equal((highestOther + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), tab["order"]?.ToString());
        }
    }

    [ParityFact]
    public async Task Case30_create_without_form_key_or_api_key_is_refused()
    {
        // A forged request comes from a browser on another site. HomePort's CSRF check reads the origin headers browsers
        // add (api/index.md lets HomePort pick its own scheme); a script without them is no CSRF risk and isn't refused.
        var request = ParityRequest.Post("/api/v2/tabs") with
        {
            As = "bob",
            Json = JsonSerializer.Serialize(new { name = "Nope" + FakeInstall.RandomText(6), url = "https://nope.example.test", image = "fontawesome::ban" }),
            Headers = new Dictionary<string, string> { ["Origin"] = "https://elsewhere.example.test", ["Sec-Fetch-Site"] = "cross-site" },
        };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.CsrfInsteadOfFormKey] });

        Assert.True(result.HomePort.Status is 401 or 403, $"HomePort answered {result.HomePort.Status}.");
    }

    [ParityFact]
    public async Task Case31_duplicate_tab_name_is_409_whatever_the_case()
    {
        var request = ParityRequest.Post("/api/v2/tabs") with
        {
            WithApiKey = true,
            Json = JsonSerializer.Serialize(new { name = "MOVIES", url = "https://dupe.example.test", image = "fontawesome::copy" }),
        };

        var result = await env.AssertSameAsync(request);

        Assert.Equal(409, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case32_tab_group_range_must_hold()
    {
        var request = ParityRequest.Put($"/api/v2/tabs/{TabId("Movies")}") with { WithApiKey = true, Json = """{"group_id":1,"group_id_max":2}""" };

        var result = await env.AssertSameAsync(request, new() { CompareMessage = false });

        Assert.Equal(409, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case33_reorder_tabs()
    {
        var request = ParityRequest.Put("/api/v2/tabs") with { WithApiKey = true, Json = $$"""[{"id":{{TabId("Archive")}},"order":9}]""" };

        var result = await env.AssertSameAsync(request);
        var listed = await env.SendAsync(ParityRequest.Get("/api/v2/tabs") with { WithApiKey = true });

        Assert.Equal("Tab Order updated", result.HomePort.Value("response.message"));
        foreach (var snapshot in new[] { listed.HomePort, listed.Baseline })
        {
            var archive = Assert.IsType<JsonArray>(snapshot.Node("response.data.tabs")).Single(t => t?["name"]?.ToString() == "Archive");
            Assert.True(archive?["order"]?.ToString() == "9", $"{snapshot.Target}: Archive's order is {archive?["order"]}, expected 9.");
        }
    }

    [ParityFact]
    public async Task Case34_delete_unknown_tab_is_404()
    {
        var result = await env.AssertSameAsync(ParityRequest.Delete("/api/v2/tabs/99999") with { WithApiKey = true });

        Assert.Equal(404, result.HomePort.Status);
        Assert.Equal("id not found", result.HomePort.Value("response.message"));
    }

    [ParityFact]
    public async Task Case35_add_and_delete_a_category()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var name = "Cat" + FakeInstall.RandomText(8);
        var create = ParityRequest.Post("/api/v2/categories") with
        {
            WithApiKey = true,
            Json = JsonSerializer.Serialize(new { category = name, image = "fontawesome::tag" }),
        };

        var created = await env.AssertSameAsync(create);
        Assert.Equal("Category added", created.HomePort.Value("response.message"));

        var deletes = new Dictionary<string, ResponseSnapshot>();
        foreach (var target in new[] { env.HomePort, env.Fork })
        {
            var categories = await target.SendAsync(ParityRequest.Get("/api/v2/categories") with { WithApiKey = true }, cancellationToken);
            var id = Assert.IsType<JsonArray>(categories.Node("response.data.categories")).Single(c => c?["category"]?.ToString() == name)!["id"];
            deletes[target.Name] = await target.SendAsync(ParityRequest.Delete($"/api/v2/categories/{id}") with { WithApiKey = true }, cancellationToken);
        }

        ParityAssert.Same(ParityRequest.Delete("/api/v2/categories/{id}"), deletes[env.Fork.Name], deletes[env.HomePort.Name], ParityRules.Default);
        Assert.Equal(204, deletes[env.HomePort.Name].Status);
    }

    // Built-in tabs are 1 and 2, the fake tabs follow in order on every target.
    private int TabId(string name) => FakeInstall.BuiltInTabs.Count + env.Install.Tabs.ToList().FindIndex(t => t.Name == name) + 1;

    private static List<string> TabNames(ResponseSnapshot snapshot) =>
        snapshot.Node("response.data.tabs") is JsonArray tabs ? [.. tabs.Select(t => t?["name"]?.ToString() ?? "").Order(StringComparer.Ordinal)] : [];
}
