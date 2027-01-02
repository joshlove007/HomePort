using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Portal;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Settings;

/// <summary>The admin pages' settings in Ctrl+K: the list is what the pages show, and nobody is offered what they can't open.</summary>
public sealed partial class AdminSettingsTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private const string Generator = "admin-settings.mjs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CurrentUser Caller(int group) => new(1, "somebody", group, null);

    private static List<(string Page, string Name, string Card, string? Words)> Offered(int group, bool frontDoor = false) =>
        [.. SettingsSearch.For(Caller(group), frontDoor).SelectMany(page => page.Settings.Select(s => (page.Href, s.Label.Length > 0 ? s.Label : s.Card, s.Card, s.Words)))];

    /// <summary>Renew it with: node tests/HomePort.Tests/Settings/admin-settings.mjs</summary>
    [Fact]
    public async Task The_list_is_what_the_pages_show() => await NodeAsync(Path.Combine(Source(), Generator), "--check");

    [Fact]
    public async Task What_makes_the_list_passes_its_tests() => await NodeAsync("--test", Path.Combine(Source(), "admin-settings.test.mjs"));

    [Theory]
    [InlineData("two-factor")]
    [InlineData("2FA")]
    [InlineData("SMTP")]
    [InlineData("logo")]
    [InlineData("cookie")]
    [InlineData("certificate")]
    [InlineData("backup")]
    [InlineData("timeout")]
    [InlineData("lockout")]
    [InlineData("webhook")]
    [InlineData("dark mode")]
    [InlineData("MFA")]
    [InlineData("SSL")]
    [InlineData("LDAP")]
    [InlineData("SSO")]
    public void Words_people_look_for_find_something(string word) =>
        Assert.Contains(Offered(GroupLevels.Admin), s => $"{s.Name} {s.Words}".Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>What an Admin is offered is on its page as that opens, or else what brings it up is: no result leads to nothing.</summary>
    [Fact]
    public async Task An_Admin_finds_each_one_or_what_opens_it()
    {
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("settingsadmin", GroupLevels.Admin));
        List<string> missing = [];
        var through = 0;
        foreach (var page in SettingsSearch.For(Caller(GroupLevels.Admin), frontDoor: false))
        {
            using var response = await client.GetAsync(new Uri(page.Href, UriKind.Relative), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page.Href}: {response.StatusCode}");
            var source = await response.Content.ReadAsStringAsync(Ct);
            var text = Text(source);
            if (page.Settings.Any(s => s.How == "at"))
            {
                Assert.All(page.Settings, s => Assert.Contains($"id=\"{s.Through}\"", source, StringComparison.Ordinal));
                continue;
            }

            // js/setting-jump.js waits for it.
            Assert.Contains($"data-hp-page=\"{page.Href}\"", source, StringComparison.Ordinal);
            foreach (var s in page.Settings.Where(s => !text.Contains(s.Label.Length > 0 ? s.Label : s.Card, StringComparison.Ordinal) || !text.Contains(s.Card, StringComparison.Ordinal)))
            {
                through++;
                if (s.Through is not { } opener || !(text.Contains(opener, StringComparison.Ordinal) || WebUtility.HtmlDecode(source).Contains($"aria-label=\"{opener}\"", StringComparison.Ordinal)))
                {
                    missing.Add($"{page.Href} | {s.Card} | {s.Label} | {s.How} {s.Through}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Neither there nor opened by something that is:\n" + string.Join('\n', missing));
        Assert.True(through > 50);
    }

    /// <summary>js/palette.js with the real names: what people see first for a word that's in many of them.</summary>
    [Fact]
    public Task The_best_ones_come_first() => WithNamesAsync("PALETTE_JS", "palette.js", "palette.test.mjs");

    /// <summary>js/setting-jump.js with the real names: the line on what to open, and what gets the focus.</summary>
    [Fact]
    public Task The_line_on_where_a_setting_is_comes_from_the_list() => WithNamesAsync("SETTING_JUMP_JS", "setting-jump.js", "setting-jump.test.mjs");

    /// <summary>The buttons that get the focus: each one only opens something. Look at what a new one does before adding it here.</summary>
    [Fact]
    public void Only_buttons_that_open_something_get_the_focus()
    {
        Assert.Equal("Add a feed, Add a service, Add app, Add block, Add certificate, Add mapping, Import gate rules, New announcement, New invite, New token",
            string.Join(", ", AdminSettings.All.Where(s => s.How is "press" or "press or edit").Select(s => s.Through!).Distinct().Order(StringComparer.Ordinal)));
        Assert.Equal("Check now, Try it", string.Join(", ", AdminSettings.All.Where(s => s.How == "use").Select(s => s.Through!).Distinct().Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void Buttons_on_admin_pages_have_no_id()
    {
        var web = Path.Combine(Source(), "..", "..", "..", "src", "HomePort.Web");
        string[] folders = ["Components/Admin", "Components/Layout", "Components/Shared", "Homepage", "Plugins"];
        var found = folders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(web, folder), "*.razor", SearchOption.AllDirectories))
            // Its button only copies what's next to it.
            .Where(file => Path.GetFileName(file) != "CopyButton.razor")
            .SelectMany(file => ButtonId().Matches(File.ReadAllText(file)).Select(match => $"{Path.GetFileName(file)}: {match.Value}"));
        Assert.Empty(found);
    }

    private static async Task WithNamesAsync(string variable, string script, string tests)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { pages = SettingsSearch.For(Caller(GroupLevels.Admin), frontDoor: false) }, JsonSerializerOptions.Web), Ct);
            await NodeAsync(start => (start.Environment[variable], start.Environment["SETTING_NAMES"]) = (Path.Combine(Source(), "..", "..", "..", "src", "HomePort.Web", "wwwroot", "js", script), file),
                "--test", Path.Combine(Source(), "..", "Dock", tests));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Every page a Co-Admin is offered a setting on, as they get it: each one is there.</summary>
    [Fact]
    public async Task A_Co_Admin_finds_only_what_they_can_open()
    {
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("settingsco", GroupLevels.CoAdmin));
        var offered = Offered(GroupLevels.CoAdmin);
        List<string> missing = [];
        foreach (var page in offered.GroupBy(s => s.Page))
        {
            using var response = await client.GetAsync(new Uri(page.Key, UriKind.Relative), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page.Key}: {response.StatusCode}");
            var text = Text(await response.Content.ReadAsStringAsync(Ct));
            missing.AddRange(page.Where(s => !text.Contains(s.Name, StringComparison.Ordinal) || !text.Contains(s.Card, StringComparison.Ordinal)).Select(s => $"{page.Key} | {s.Card} | {s.Name}"));
        }

        Assert.True(offered.Count > 300);
        Assert.True(missing.Count == 0, "Not there for a Co-Admin:\n" + string.Join('\n', missing));
        Assert.DoesNotContain(AdminSettings.All.Where(s => s.AdminsOnly), s => offered.Contains((s.Route, s.Name, s.Card, s.Words)));
        Assert.DoesNotContain(offered, s => s.Page == "/admin/signin");
    }

    [Fact]
    public void Two_pages_with_one_name_say_which_and_the_switchers_own_rows_arent_listed_again()
    {
        var pages = SettingsSearch.For(Caller(GroupLevels.Admin), frontDoor: false);

        Assert.Equal(pages.Count, pages.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(pages.Single(p => p.Href == "/admin/portal").Settings, s => s is { Card: "Navigation", Label: "" });
        Assert.Contains(pages.Single(p => p.Href == "/admin/email").Settings, s => s is { Card: "Mail server (SMTP)", Label: "Server" });
    }

    [Fact]
    public void The_front_door_leaves_out_the_pages_it_hides()
    {
        Assert.Contains(Offered(GroupLevels.Admin), s => s.Page.StartsWith(AdminNav.HomepagePath, StringComparison.Ordinal));
        Assert.DoesNotContain(Offered(GroupLevels.Admin, frontDoor: true), s =>
            s.Page.StartsWith(AdminNav.HomepagePath, StringComparison.Ordinal) || s.Page == AdminNav.AnnouncementsPath);
    }

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, false)]
    public async Task The_names_come_by_level_and_arent_kept(int group, bool signInPage)
    {
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("settings" + group, group));

        using var response = await client.GetAsync(new Uri(SettingsSearch.Path, UriKind.Relative), Ct);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(signInPage, body.RootElement.GetProperty("pages").EnumerateArray().Any(p => p.GetProperty("href").GetString() == "/admin/signin"));
        Assert.Contains("data-hp-settings", await client.GetStringAsync(new Uri("/admin", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nobody_else_gets_them_also_not_somebody_who_was_a_Co_Admin()
    {
        using var guest = factory.AnonymousClient();
        using var person = await factory.SignedInClientAsync(await factory.AddUserAsync("settingsuser", GroupLevels.PowerUser));
        var before = await factory.AddUserAsync("settingsbefore", GroupLevels.CoAdmin);
        using var lowered = await factory.SignedInClientAsync(before);
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == before.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));

        foreach (var client in new[] { guest, person, lowered })
        {
            using var response = await client.GetAsync(new Uri(SettingsSearch.Path, UriKind.Relative), Ct);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain("SMTP", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("data-hp-settings", await person.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    private static string Text(string source) => Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(source, " ")), " ");

    private static Task NodeAsync(params string[] arguments) => NodeAsync(_ => { }, arguments);

    private static async Task NodeAsync(Action<ProcessStartInfo> change, params string[] arguments)
    {
        var node = Dock.DockHostScriptTests.Node();
        Assert.SkipWhen(node is null, "Node isn't installed here.");
        var start = new ProcessStartInfo(node!, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        change(start);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);

        Assert.True(process.ExitCode == 0, await output + await errors);
    }

    // From the source, as it reads the pages there.
    private static string Source()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "tests", "HomePort.Tests", "Settings");
            if (File.Exists(Path.Combine(path, Generator)))
            {
                return path;
            }
        }

        throw new FileNotFoundException(Generator);
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("""<(?:MudButton|MudIconButton|MudFab|MudLink|button|a|summary)\b(?:"[^"]*"|[^>"])*?\s[iI]d="[^"]*""")]
    private static partial Regex ButtonId();
}
