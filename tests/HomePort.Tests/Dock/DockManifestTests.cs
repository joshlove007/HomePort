using HomePort.Data;
using HomePort.Web.Dock;

namespace HomePort.Tests.Dock;

public sealed class DockManifestTests
{
    private const string App = "https://ship.example.test";

    // A copy of the Dock spec's example manifest (joshlove007/OwnWaters-Dock, example-dock-app.json at c3ec100).
    private static string SpecExample()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "tests", "HomePort.Tests", "Dock", "example-dock-app.json");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new FileNotFoundException("example-dock-app.json");
    }

    private static DockManifest Valid(string json)
    {
        var manifest = DockManifest.Parse(json, App, out var errors);
        Assert.True(manifest is not null, string.Join(" ", errors));
        return manifest!;
    }

    private static IReadOnlyList<string> Invalid(string json)
    {
        Assert.Null(DockManifest.Parse(json, App, out var errors));
        Assert.NotEmpty(errors);
        return errors;
    }

    /// <summary>The fake app's manifest with one top-level field replaced (or removed, for null).</summary>
    private static string With(string field, string? value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(FakeDockApp.DefaultManifest)!.AsObject();
        node.Remove(field);
        if (value is not null)
        {
            node[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        }

        return node.ToJsonString();
    }

    [Fact]
    public void The_specs_example_is_valid()
    {
        var manifest = Valid(SpecExample());

        Assert.Equal("SHIP", manifest.Name);
        Assert.Equal([1], manifest.SupportedVersions);
        Assert.Equal(["theme", "navigate", "sections", "badge", "search", "shortcuts", "surfaces", "status"], manifest.Capabilities);
        Assert.Equal(["allow-downloads", "allow-modals"], manifest.Sandbox);
        Assert.True(manifest.SameSiteRequired);
        Assert.Equal(new DockSearch(15, 500, 2), manifest.Search);
        Assert.Equal("/connect/dock", manifest.PairingPath);
        Assert.Equal("https://ship.example.test/", manifest.EmbedUrl);
        Assert.Equal(6, manifest.Sections.Count);
    }

    [Fact]
    public void Defaults_fill_in_what_a_minimal_manifest_leaves_out()
    {
        var manifest = Valid("""{"manifestVersion":1,"supportedVersions":[1],"id":"min","name":"Min","capabilities":[]}""");

        Assert.Equal("/", manifest.EmbedPath);
        Assert.Equal(DockSearch.Default, manifest.Search);
        Assert.Null(manifest.PairingPath);
        Assert.Empty(manifest.Icons);
    }

    [Fact]
    public void Unknown_fields_and_tokens_are_ignored_not_errors()
    {
        var manifest = Valid(With("future", """{"anything": [1, 2]}"""));

        Assert.Contains("telepathy", manifest.Capabilities);
        Assert.Contains("allow-top-navigation", manifest.Sandbox);
    }

    [Theory]
    [InlineData("manifestVersion", null)]
    [InlineData("manifestVersion", "2")]
    [InlineData("supportedVersions", "[]")]
    [InlineData("supportedVersions", "[1, 1]")]
    [InlineData("supportedVersions", "[0]")]
    [InlineData("supportedVersions", "[1.5]")]
    [InlineData("id", "\"Not A Token\"")]
    [InlineData("name", "\"\"")]
    [InlineData("name", "\"\u200b\u202e\"")]
    [InlineData("name", "\"A name that is far longer than forty characters in all\"")]
    [InlineData("name", "42")]
    [InlineData("version", "\"1.0 beta\"")]
    [InlineData("capabilities", null)]
    [InlineData("capabilities", "\"theme\"")]
    [InlineData("capabilities", "[\"theme\", \"theme\"]")]
    [InlineData("icons", "[{\"src\": \"https://cdn.example/icon.png\", \"type\": \"image/png\"}]")]
    [InlineData("icons", "[{\"src\": \"//cdn.example/icon.png\", \"type\": \"image/png\"}]")]
    [InlineData("icons", "[{\"src\": \"/icon.gif\", \"type\": \"image/gif\"}]")]
    [InlineData("icons", "[{\"src\": \"/icon.png\", \"sizes\": \"0x10\", \"type\": \"image/png\"}]")]
    [InlineData("icons", "[]")]
    [InlineData("embed", "{\"url\": \"//evil.example/\"}")]
    [InlineData("embed", "{\"url\": \"/\\t/evil.example\"}")]
    [InlineData("embed", "{\"sameSiteRequired\": \"yes\"}")]
    [InlineData("embed", "{\"sandbox\": [\"allow-modals\", \"allow-modals\"]}")]
    [InlineData("sections", "[{\"id\": \"a\", \"label\": \"A\", \"path\": \"/a/..//other.example/x\"}]")]
    [InlineData("sections", "[{\"id\": \"a\", \"label\": \"A\"}]")]
    [InlineData("search", "{\"maxResults\": 21}")]
    [InlineData("search", "{\"timeoutMs\": 50}")]
    [InlineData("pairing", "{}")]
    [InlineData("homepage", "\"http://github.com/x\"")]
    [InlineData("oidc", "{\"issuer\": \"http://id.example\"}")]
    [InlineData("surfaces", "{\"Account\": {\"path\": \"/a\"}}")]
    [InlineData("surfaces", "{\"account.profile\": {}}")]
    [InlineData("surfaces", "{\"account.profile\": {\"path\": \"//evil.example/\"}}")]
    [InlineData("surfaces", "{\"account.profile\": {\"path\": \"/a\", \"minHeight\": 2001}}")]
    [InlineData("surfaces", "[]")]
    [InlineData("status", "{\"path\": \"/api/status?v=1\"}")]
    [InlineData("status", "{\"path\": \"/api/status#x\"}")]
    [InlineData("status", "{}")]
    [InlineData("agent", "{\"mcp\": \"https://elsewhere.example/mcp\"}")]
    public void Breaking_a_schema_or_protocol_rule_is_an_error(string field, string? value) => Invalid(With(field, value));

    [Fact]
    public void The_1_1_fields_are_read_with_their_defaults()
    {
        var manifest = Valid(With("surfaces", """{"account.security": {"path": "/dock/surface/security", "minHeight": 160}, "admin.user": {"path": "/dock/surface/user"}}"""));
        var withStatus = Valid(With("status", """{"path": "/api/dock/v1/status"}"""));
        var withAgent = Valid(With("agent", """{"openapi": "/openapi.json"}"""));

        Assert.Equal([("account.security", "/dock/surface/security", 160), ("admin.user", "/dock/surface/user", 80)],
            manifest.Surfaces.Select(s => (s.Name, s.Path, s.MinHeight)));
        Assert.Equal([[], ["user"]], manifest.Surfaces.Select(s => s.Subjects));
        Assert.Equal("/api/dock/v1/status", withStatus.StatusPath);
        Assert.Equal(new DockAgent(null, "/openapi.json"), withAgent.Agent);
    }

    [Fact]
    public void More_than_eight_surfaces_is_an_error()
    {
        var surfaces = string.Join(',', Enumerable.Range(0, 9).Select(i => $$"""
            "test.s{{i}}": {"path": "/s{{i}}"}
            """));
        Invalid(With("surfaces", $"{{{surfaces}}}"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("\"refused\"", false)]
    [InlineData("\"future\"", false)]
    [InlineData("true", false)]
    [InlineData("\"allowed\"", true)]
    public void Gated_permission_is_explicit_and_unknown_values_refuse(string? value, bool allowed)
    {
        var embed = value is null ? "{}" : $"{{\"hostGate\":{value}}}";
        Assert.Equal(allowed, Valid(With("embed", embed)).HostGateAllowed);
    }

    [Fact]
    public void Badges_and_typed_surface_subjects_are_checked()
    {
        var manifest = Valid(With("badges", """{"path":"/dock/badges"}"""));
        Assert.Equal("/dock/badges", manifest.BadgesPath);
        Invalid(With("badges", """{"path":"/dock/badges?q=1"}"""));
        Invalid(With("badges", """{"path":"/dock/badges#x"}"""));
        var subjects = Valid(With("surfaces", """{"rigging.wire":{"path":"/wire","subjects":["container","project","hostname"]}}"""));
        Assert.Equal(["container", "project", "hostname"], subjects.Surfaces[0].Subjects);
        Invalid(With("surfaces", """{"rigging.wire":{"path":"/wire","subjects":["container","container"]}}"""));
        Invalid(With("surfaces", """{"account.security":{"path":"/","subjects":["hostname"]}}"""));
        Assert.Empty(Valid(With("surfaces", """{"admin.other":{"path":"/"}}""")).Surfaces);
        Assert.Empty(Valid(With("surfaces", """{"future.card":{"path":"/","subjects":["future"]}}""")).Surfaces[0].Subjects);
    }

    [Fact]
    public void More_than_eight_sections_is_an_error()
    {
        var sections = string.Join(',', Enumerable.Range(0, 9).Select(i => $$"""{"id":"s{{i}}","label":"S{{i}}","path":"/s{{i}}"}"""));
        Invalid(With("sections", $"[{sections}]"));
    }

    [Theory]
    [InlineData("""{"manifestVersion":1, /* note */ "supportedVersions":[1],"id":"a","name":"A","capabilities":[]}""")]
    [InlineData("""{"manifestVersion":1,"supportedVersions":[1],"id":"a","name":"A","capabilities":[],}""")]
    [InlineData("""{"manifestVersion":1,"supportedVersions":[1],"id":"a","name":"A","name":"B","capabilities":[]}""")]
    [InlineData("""{"manifestVersion":1,"supportedVersions":[1],"id":"a","name":"\uD800","capabilities":[]}""")]
    [InlineData("""[1]""")]
    [InlineData("""not json""")]
    public void Parsing_is_strict(string json) => Invalid(json);

    [Fact]
    public void Text_is_cleaned_for_display()
    {
        var manifest = Valid(With("name", "\"  Fake \\u202e SHIP \""));

        Assert.Equal("Fake SHIP", manifest.Name);
    }

    [Fact]
    public void Pages_for_people_and_groups_take_an_id_and_stay_on_the_apps_address()
    {
        var id = Guid.Parse("0A1B2C3D-0000-4000-8000-00000000ABCD");
        var manage = Valid(With("manage", """{"user":"/admin/users/{id}","group":"/admin/objects?id={id}","users/new":"/admin/new/user","groups/new":"/admin/new/group","apps/connect":"/admin/apps/connect","later":"/x"}""")).Manage;

        Assert.Equal("/admin/users/0a1b2c3d-0000-4000-8000-00000000abcd", DockManage.Path(manage.User, id, App));
        Assert.Equal("/admin/objects?id=0a1b2c3d-0000-4000-8000-00000000abcd", DockManage.Path(manage.Group, id, App));
        Assert.Equal(("/admin/new/user", "/admin/new/group", "/admin/apps/connect"), (manage.NewUser, manage.NewGroup, manage.ConnectApp));
        Assert.Null(DockManage.Path(manage.User, Guid.Empty, App));
        Assert.Null(DockManage.Path(null, id, App));
    }

    [Theory]
    [InlineData("""{"user":"/admin/users"}""")]
    [InlineData("""{"user":"/admin/{id}/{id}"}""")]
    [InlineData("""{"user":"https://evil.example/{id}"}""")]
    [InlineData("""{"user":"//evil.example/{id}"}""")]
    [InlineData("""{"user":"/admin/users/{id}#x"}""")]
    [InlineData("""{"user":7,"group":null,"users/new":"/admin/{id}","groups/new":["/x"],"apps/connect":"https://evil.example/"}""")]
    [InlineData("{}")]
    public void A_page_that_breaks_the_rules_is_left_out_and_the_app_still_docks(string manage) =>
        Assert.Equal(new DockManage(), Valid(With("manage", manage)).Manage);

    [Theory]
    [InlineData("[]")]
    [InlineData("\"/admin\"")]
    [InlineData("null")]
    [InlineData("""{"a":"/","b":"/","c":"/","d":"/","e":"/","f":"/","g":"/","h":"/","i":"/"}""")]
    public void Pages_that_arent_a_short_list_refuse_a_new_manifest_but_not_one_already_docked(string manage)
    {
        var json = With("manage", manage);

        Assert.Null(DockManifest.Parse(json, App, out var errors));
        Assert.Contains(errors, error => error.Contains("manage", StringComparison.Ordinal));
        Assert.Equal(new DockManage(), DockManifest.FromSnapshot(json, App)!.Manage);
    }

    [Fact]
    public void Changed_pages_never_need_approval()
    {
        var old = Valid(FakeDockApp.DefaultManifest);
        var update = new DockUpdate(old, Valid(With("manage", """{"user":"/admin/users/{id}","apps/connect":"/admin/apps/connect"}""")));

        Assert.False(update.NeedsApproval);
        Assert.Contains(update.Changes, change => change.Contains("/admin/apps/connect", StringComparison.Ordinal));
    }

    [Fact]
    public void An_update_shows_pages_for_people_that_go_somewhere_else()
    {
        var changes = new DockUpdate(Valid(With("manage", """{"user":"/people/{id}"}""")), Valid(With("manage", """{"user":"/admin/users/{id}"}"""))).Changes;

        Assert.Contains(changes, change => change.Contains("Page for a person", StringComparison.Ordinal) && change.Contains("/admin/users/{id}", StringComparison.Ordinal));
    }

    [Fact]
    public void An_update_shows_a_section_that_now_goes_somewhere_else()
    {
        var old = Valid(FakeDockApp.DefaultManifest);
        var fresh = Valid(FakeDockApp.DefaultManifest.Replace("\"path\": \"/admin\"", "\"path\": \"/settings\"", StringComparison.Ordinal));

        var changes = new DockUpdate(old, fresh).Changes;

        Assert.Contains(changes, change => change.Contains("Admin (admin) at /settings", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(TabType.Iframe, "https://ship.example.test/", true)]
    [InlineData(TabType.Iframe, "https://ship.example.test/me", true)]
    [InlineData(TabType.Iframe, "https://elsewhere.example.test/", false)]
    [InlineData(TabType.Iframe, "https://ship.example.test/{username}", false)]
    [InlineData(TabType.NewWindow, "https://ship.example.test/", false)]
    public void A_dock_entry_only_applies_while_the_tab_still_opens_its_origin(TabType type, string url, bool applies) =>
        Assert.Equal(applies, DockApps.Applies(new Tab { Name = "x", Type = type, Url = url }, new DockApp { Origin = App }));
}