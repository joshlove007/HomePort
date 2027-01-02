using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.Oidc;

/// <summary>The single sign-on page's table editor for group mappings, and what it stores.</summary>
public sealed class GroupMappingEditorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Adding_editing_and_removing_a_mapping_tells_the_page_so_its_unsaved_changes_bar_shows()
    {
        List<GroupMappingRow> rows = [.. GroupMappingRows.From(new Dictionary<string, int> { ["Family"] = GroupLevels.User })];
        // What the single sign-on pages compare: the mapping rows are part of the form.
        object Form() => new { _mappingRows = rows };
        var saved = new HomePort.Web.Components.Admin.FormSnapshot();
        saved.Take(Form());
        var changes = 0;
#pragma warning disable BL0005 // Set directly: the test calls the editor's handlers without rendering it.
        var editor = new GroupMappingEditor { Rows = rows, RowsChanged = EventCallback.Factory.Create(this, () => changes++) };
#pragma warning restore BL0005

        await editor.SetSourceAsync(rows[0], "Friends");
        Assert.Equal(1, changes);
        Assert.True(saved.IsDirty(Form()));

        await editor.SetSourceAsync(rows[0], "Family");
        Assert.False(saved.IsDirty(Form()));
        await editor.SetGroupAsync(rows[0], GroupLevels.PowerUser);
        Assert.True(saved.IsDirty(Form()));
        await editor.SetGroupAsync(rows[0], GroupLevels.User);

        await editor.AddAsync();
        Assert.True(saved.IsDirty(Form()));
        await editor.RemoveAsync(rows[^1]);
        Assert.False(saved.IsDirty(Form()));
        Assert.Equal(6, changes);
    }

    [Fact]
    public void Rows_and_stored_mappings_turn_into_each_other_in_order()
    {
        var stored = new Dictionary<string, int> { ["Staff"] = GroupLevels.PowerUser, ["HomePort Admins"] = GroupLevels.Admin, ["Family"] = 7 };

        var rows = GroupMappingRows.From(stored);
        rows.Insert(1, new GroupMappingRow());

        Assert.Equal(["Staff", "", "HomePort Admins", "Family"], rows.Select(r => r.Source));
        Assert.True(GroupMappingRows.TryBuild(rows, out var built, out var error), error);
        Assert.Equal(stored, built);
        Assert.Equal(stored.Keys, built.Keys);
    }

    [Theory]
    [InlineData("Family", null, "Pick a HomePort group")]
    [InlineData("  ", 4, "Enter the identity provider's group name or id")]
    [InlineData("family", 4, "Already mapped")]
    public void Incomplete_or_repeated_rows_are_refused(string source, int? groupId, string problem)
    {
        List<GroupMappingRow> rows = [new() { Source = "Family", GroupId = 7 }, new() { Source = source, GroupId = groupId }];

        Assert.Equal(problem, GroupMappingRows.Problem(rows[1], rows));
        Assert.False(GroupMappingRows.TryBuild(rows, out var built, out var error));
        Assert.Empty(built);
        Assert.Contains(problem, error, StringComparison.Ordinal);
    }

    // What the config API and the importer accept: keys differing only in case, blank, padded or very long.
    private static readonly Dictionary<string, int> Legacy = new()
    {
        ["Family"] = GroupLevels.User,
        ["family"] = GroupLevels.PowerUser,
        [" Staff "] = GroupLevels.SuperUser,
        [""] = GroupLevels.User,
        [new string('g', 250)] = GroupLevels.PowerUser,
    };

    [Fact]
    public void Loaded_rows_go_back_as_stored_and_only_edited_rows_are_checked()
    {
        var rows = GroupMappingRows.From(Legacy);
        Assert.All(rows, row => Assert.Null(GroupMappingRows.Problem(row, rows)));
        Assert.True(GroupMappingRows.TryBuild(rows, out var built, out _));
        Assert.Equal(Legacy.ToList(), built.ToList());

        rows.Add(new GroupMappingRow { Source = " staff", GroupId = GroupLevels.User });
        Assert.Equal("Already mapped", GroupMappingRows.Problem(rows[^1], rows));

        rows[^1].Source = " Kids ";
        rows[2].GroupId = GroupLevels.User;
        Assert.True(GroupMappingRows.TryBuild(rows, out built, out _));
        Assert.Equal(["Family", "family", "Staff", "", new string('g', 250), "Kids"], built.Keys);
    }

    [Fact]
    public void The_preview_maps_with_what_sign_in_uses()
    {
        var stored = new Dictionary<string, int> { ["Staff"] = GroupLevels.User, [" Staff "] = GroupLevels.Admin };
        var global = new Dictionary<string, int> { ["Family"] = 7 };

        var legacy = GroupMappingRows.Effective(GroupMappingRows.From(stored), null);
        Assert.Equal(GroupMapper.Map(["Staff"], stored, OidcSettings.ModeFirst), GroupMapper.Map(["Staff"], legacy, OidcSettings.ModeFirst));
        Assert.Equal(GroupLevels.User, GroupMapper.Map(["Staff"], legacy, OidcSettings.ModeFirst));

        // A provider without mappings of its own uses the global ones; with its own, only those.
        Assert.Same(global, GroupMappingRows.Effective([new GroupMappingRow()], global));
        var own = GroupMappingRows.Effective([new GroupMappingRow { Source = "Staff", GroupId = GroupLevels.PowerUser }], global);
        Assert.Null(GroupMapper.Map(["Family"], own, OidcSettings.ModeFirst));
    }

    [Theory]
    [InlineData("Family", "family")]
    [InlineData(" Family", "Family")]
    public void Who_goes_where_agrees_with_sign_in_for_twin_keys(string first, string twin)
    {
        var stored = new Dictionary<string, int> { [first] = GroupLevels.User, [twin] = 7, ["Staff"] = 7 };

        var (destinations, ignored) = GroupMappingRows.Destinations(GroupMappingRows.Effective(GroupMappingRows.From(stored), null));

        Assert.Equal([twin.Trim()], ignored);
        Assert.Equal(["4: Family", "7: Staff"], destinations.Select(d => $"{d.GroupId}: {string.Join(", ", d.Sources)}"));
        foreach (var (groupId, sources) in destinations)
        {
            Assert.All(sources, source => Assert.Equal(groupId, GroupMapper.Map([source], stored, OidcSettings.ModeFirst)));
        }

        Assert.Equal(GroupLevels.User, GroupMapper.Map([twin], stored, OidcSettings.ModeFirst));
    }

    [Fact]
    public void The_directory_preview_lists_twin_keys_since_directory_sign_in_checks_every_key()
    {
        var stored = new Dictionary<string, int> { ["Family"] = GroupLevels.User, [" family "] = 7, ["Staff"] = 7 };
        var directory = new HomePort.Web.Auth.DirectoryGroups.DirectoryGroupSettings { Mappings = stored };

        var (destinations, ignored) = GroupMappingRows.Destinations(GroupMappingRows.Effective(GroupMappingRows.From(stored), null), firstKeyWins: false);
        var decision = HomePort.Web.Auth.DirectoryGroups.DirectoryGroupMapper.Decide(directory, new LdapGroups([new LdapGroup("CN=Family,DC=example,DC=com", ["Family"])]));

        Assert.Empty(ignored);
        Assert.Equal(["4: Family", "7: family, Staff"], destinations.Select(d => $"{d.GroupId}: {string.Join(", ", d.Sources)}"));
        Assert.Equal(["Family", " family "], decision.Matches.Select(m => m.Key));
    }

    [Fact]
    public async Task A_provider_page_previews_the_global_mappings_and_default_group_it_falls_back_to()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(global: g => (g.GroupMappings, g.DefaultGroupId) = (new() { ["Family"] = 7 }, 7));
        await test.WithDbAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 7, Name = "Kin" });
            return await db.SaveChangesAsync(Ct);
        });
        using var client = await test.SignedInClientAsync(await test.AddUserAsync("provider-preview", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);

        Assert.Contains("the global ones apply", html, StringComparison.Ordinal);
        Assert.Contains("New accounts for members of &quot;Family&quot; join <strong>Kin</strong>", html, StringComparison.Ordinal);
        Assert.Contains("new accounts join Kin", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mapping_that_waits_says_so_in_the_preview_and_when_tried()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(global: g => g.GroupMappings = new() { ["Crew"] = GroupLevels.Admin }, provider: p => p.HeldGroups = ["Crew"]);
        using var client = await test.SignedInClientAsync(await test.AddUserAsync("held-preview", GroupLevels.Admin));

        var own = await client.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);
        Assert.Contains("&quot;Crew&quot; waits for an Admin: it gives nobody its level yet", own, StringComparison.Ordinal);
        Assert.DoesNotContain("of &quot;Crew&quot; join", own, StringComparison.Ordinal);
        Assert.Contains("&quot;Crew&quot; waits for an Admin for people signing in with", await client.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct), StringComparison.Ordinal);

        // Another way to write it, for an ordinary group: saved without a question, and the page says why it gives nobody that group.
        await test.ConfigureAsync(global: g => g.GroupMappings = new() { ["/Crew"] = GroupLevels.User }, provider: p => p.HeldGroups = ["Crew", "/Crew"]);
        Assert.Contains("&quot;/Crew&quot; waits for an Admin together with &quot;Crew&quot;, the same name written another way: it gives nobody its level yet",
            await client.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct), StringComparison.Ordinal);

#pragma warning disable BL0005 // Not rendered: only what it says is looked at.
        var editor = new GroupMappingEditor
        {
            Rows = [new() { Source = "Crew", GroupId = GroupLevels.Admin }, new() { Source = "Family", GroupId = GroupLevels.PowerUser }],
            Groups = [new() { Id = GroupLevels.Admin, Name = "Admin" }, new() { Id = GroupLevels.PowerUser, Name = "Power User" }, new() { Id = GroupLevels.User, Name = "User", IsDefault = true }],
            Held = ["crew"],
            UpdateGroups = true,
            Sample = "Crew, Family",
        };
        Assert.Equal("\"Crew\" waits for an Admin and gives nothing yet. A new account would join Power User. An account they already have loses nothing.", editor.SampleResult);
        editor.HeldBy = [new("SHIP", ["crew"])];
        Assert.EndsWith("Anywhere else: They'd join Admin, also if they already have an account.", editor.SampleResult, StringComparison.Ordinal);
        editor.HeldBy = null;
        editor.Rows.Add(new() { Source = "Owners", GroupId = GroupLevels.User });
        editor.Sample = "Crew@example.test/Owners";
        Assert.StartsWith("\"Crew\" waits for an Admin and gives nothing yet.", editor.SampleResult, StringComparison.Ordinal);
        editor.Rows.RemoveAt(2);
        editor.HeldBy = [new("SHIP", ["crew"])];
#pragma warning restore BL0005
        editor.Sample = "Family";
        Assert.Equal("They'd join Power User, also if they already have an account.", editor.SampleResult);
    }

    [Fact]
    public void Each_provider_goes_by_what_waits_there()
    {
#pragma warning disable BL0005 // Not rendered: only what it says is looked at.
        var editor = new GroupMappingEditor
        {
            Rows = [new() { Source = "Crew", GroupId = GroupLevels.Admin }, new() { Source = "Owners", GroupId = GroupLevels.Admin }],
            Groups = [new() { Id = GroupLevels.Admin, Name = "Admin" }, new() { Id = GroupLevels.User, Name = "User", IsDefault = true }],
            HeldBy = [new("SHIP", ["Crew"]), new("Microsoft", ["Owners"])],
            UpdateGroups = true,
            Sample = "Crew, Owners",
        };
        // The other one of the two counts at each, so either way in gives Admin.
        Assert.Equal("With SHIP: \"Crew\" waits for an Admin and gives nothing yet. A new account would join Admin. An account they already have loses nothing. " +
            "With Microsoft: \"Owners\" waits for an Admin and gives nothing yet. A new account would join Admin. An account they already have loses nothing. " +
            "Anywhere else: They'd join Admin, also if they already have an account.", editor.SampleResult);

        editor.Sample = "Crew";
        Assert.StartsWith("With SHIP: \"Crew\" waits for an Admin and gives nothing yet. For a new account no other mapping matches:", editor.SampleResult, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft", editor.SampleResult, StringComparison.Ordinal);
        Assert.EndsWith("Anywhere else: They'd join Admin, also if they already have an account.", editor.SampleResult, StringComparison.Ordinal);

        editor.HeldBy = [new("SHIP", ["Crew"]), new("Microsoft", ["crew"])];
        Assert.StartsWith("With SHIP or Microsoft: \"Crew\" waits", editor.SampleResult, StringComparison.Ordinal);

        editor.HeldBy = [];
#pragma warning restore BL0005
        Assert.Equal("They'd join Admin, also if they already have an account.", editor.SampleResult);
    }

    [Fact]
    public void Blank_keys_are_kept_in_storage_but_never_listed()
    {
        var rows = GroupMappingRows.From(Legacy);

        var (destinations, ignored) = GroupMappingRows.Destinations(GroupMappingRows.Effective(rows, null));

        Assert.DoesNotContain(destinations.SelectMany(d => d.Sources), source => source.Length == 0);
        Assert.DoesNotContain(string.Empty, ignored);
        Assert.True(GroupMappingRows.TryBuild(rows, out var built, out _));
        Assert.Contains(string.Empty, built.Keys);
    }

    [Fact]
    public void A_mapping_to_a_deleted_group_previews_the_group_sign_in_falls_back_to()
    {
        Group[] groups = [new() { Id = GroupLevels.Admin, Name = "Admin" }, new() { Id = GroupLevels.User, Name = "User" }, new() { Id = 7, Name = "Kin", IsDefault = true }];
        var mappings = new Dictionary<string, int> { ["Old"] = 42, ["Admins"] = GroupLevels.Admin, [" "] = 42 };

        Assert.Equal(GroupLevels.Admin, GroupMappingRows.GroupSignInGives(GroupLevels.Admin, GroupLevels.User, groups));
        Assert.Equal(GroupLevels.User, GroupMappingRows.GroupSignInGives(42, GroupLevels.User, groups));
        Assert.Equal(7, GroupMappingRows.GroupSignInGives(42, 43, groups));
        Assert.Equal(7, GroupMappingRows.GroupSignInGives(null, null, groups));
        Assert.Equal(["Old"], GroupMappingRows.Stale(mappings, groups));
        // Sign-in takes the first of keys that differ only in case or spaces: a later twin's deleted group never counts.
        Assert.Empty(GroupMappingRows.Stale(new Dictionary<string, int> { ["Family"] = 7, [" family "] = 42 }, groups));
        Assert.Equal(["Gone"], GroupMappingRows.Stale(new Dictionary<string, int> { [" Gone"] = 42, ["gone"] = 7 }, groups));
        // The directory mapping checks every key, so there a twin's deleted group still counts.
        Assert.Equal(["family"], GroupMappingRows.Stale(new Dictionary<string, int> { ["Family"] = 7, [" family "] = 42 }, groups, firstKeyWins: false));
        Assert.Equal("new accounts join the default group, Kin, and people who already have an account keep their group.", GroupMappingRows.Fallback(43, groups));
    }

    [Fact]
    public async Task The_preview_shows_stale_mappings_and_whether_existing_accounts_move()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(
            global: g => (g.GroupMappings, g.DefaultGroupId, g.UpdateGroupsOnLogin) = (new() { ["Family"] = 7, ["Old"] = 42 }, 7, false),
            provider: p => p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn);
        await test.WithDbAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 7, Name = "Kin" });
            return await db.SaveChangesAsync(Ct);
        });
        using var client = await test.SignedInClientAsync(await test.AddUserAsync("stale-preview", GroupLevels.Admin));

        var global = await client.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct);
        var provider = await client.GetStringAsync(new Uri("/admin/oidc/keycloak", UriKind.Relative), Ct);

        Assert.Contains("New accounts for members of &quot;Old&quot; join <strong>Kin</strong>, since the group they&#x27;re mapped to no longer exists", global, StringComparison.Ordinal);
        Assert.Contains("&quot;Old&quot; points at a group that no longer exists", global, StringComparison.Ordinal);
        Assert.Contains("People who already have an account keep their group", global, StringComparison.Ordinal);
        // The provider turns updating on for itself.
        Assert.Contains("Members of &quot;Family&quot; join <strong>Kin</strong>", provider, StringComparison.Ordinal);
        Assert.Contains("People who already have an account move to their mapped group when they next sign in", provider, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_co_admin_saves_the_auto_redirect_whatever_mappings_are_stored()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(global: g => (g.GroupMappings, g.GroupClaim) = (new(Legacy), " groups "));
        var caller = await CallerAsync(test, await test.AddUserAsync("co", GroupLevels.CoAdmin));
        var before = await StoredMappingsAsync(test);

        var form = await GlobalAsync(test);
        var rows = GroupMappingRows.From(form.GroupMappings);
        rows.Add(new GroupMappingRow { Source = "Ignored", GroupId = GroupLevels.Admin });
        Assert.Null(HomePort.Web.Components.Admin.Oidc.OidcAdmin.PrepareSave(form, rows, isAdmin: false));
        (form.AutoRedirect, form.AutoRedirectProvider) = (true, "keycloak");

        Assert.Null(await OidcAdminActions.SaveGlobalAsync(test.Scopes, caller, form, new Confirmation(null), Ct));
        Assert.True((await GlobalAsync(test)).AutoRedirect);
        Assert.Equal(before, await StoredMappingsAsync(test));
    }

    [Fact]
    public async Task An_admin_saving_another_setting_keeps_stored_mappings_byte_for_byte()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(global: g => g.GroupMappings = new(Legacy));
        var caller = await CallerAsync(test, await test.AddUserAsync("root", GroupLevels.Admin));
        var before = await StoredMappingsAsync(test);

        var form = await GlobalAsync(test);
        Assert.Null(HomePort.Web.Components.Admin.Oidc.OidcAdmin.PrepareSave(form, GroupMappingRows.From(form.GroupMappings), isAdmin: true));
        form.UpdateGroupsOnLogin = true;

        Assert.Null(await OidcAdminActions.SaveGlobalAsync(test.Scopes, caller, form, new Confirmation(null), Ct));
        Assert.True((await GlobalAsync(test)).UpdateGroupsOnLogin);
        Assert.Equal(before, await StoredMappingsAsync(test));
    }

    [Fact]
    public async Task What_the_editor_saves_is_what_the_config_api_reads_and_writes()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync();
        var admin = await test.AddUserAsync("mapper", GroupLevels.Admin);
        var caller = await CallerAsync(test, admin);
        List<GroupMappingRow> rows = [new() { Source = "Family", GroupId = GroupLevels.User }, new() { Source = "HomePort Admins", GroupId = GroupLevels.Admin }];
        Assert.True(GroupMappingRows.TryBuild(rows, out var mappings, out _));

        var global = await GlobalAsync(test);
        global.GroupMappings = mappings;
        Assert.Equal(OidcAdminActions.HeldChanged, await OidcAdminActions.SaveGlobalAsync(test.Scopes, caller, global, new Confirmation(null), Ct));
        Assert.Null(await Asked.SaveGlobalAsync(test.Scopes, caller, global, new Confirmation(null), Ct));

        using var client = await Confirmed.ClientAsync(test.App, admin);
        Assert.Equal("""{"Family":4,"HomePort Admins":0}""", (await GetAsync(client, "/api/v2/config/oidcGroupMappings")).Data.GetString());

        // And what the config API writes comes back into the editor as rows.
        (await PutAsync(client, "/api/v2/config", new { oidcGroupMappings = """{"Staff":"3","Family":4}""" })).AssertSuccess("Config items updated");
        var back = GroupMappingRows.From((await GlobalAsync(test)).GroupMappings);
        Assert.Equal([("Staff", (int?)GroupLevels.PowerUser), ("Family", GroupLevels.User)], back.Select(r => (r.Source, r.GroupId)));
    }

    [Fact]
    public async Task The_page_names_groups_and_never_shows_their_numbers()
    {
        using var test = new OidcTestApp();
        await test.ConfigureAsync(global: g =>
        {
            g.GroupMappings = new() { ["Family"] = 7, ["Owners"] = GroupLevels.Admin };
            g.DefaultGroupId = 7;
        });
        await test.WithDbAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 7, Name = "Kin" });
            return await db.SaveChangesAsync(Ct);
        });
        using var client = await test.SignedInClientAsync(await test.AddUserAsync("names", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/oidc", UriKind.Relative), Ct);

        Assert.Contains("New accounts for members of &quot;Family&quot; join <strong>Kin</strong>", html, StringComparison.Ordinal);
        Assert.Contains("new accounts join Kin", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"(Kin|Admin|User|Guest) \(\d+\)"), html);
        Assert.DoesNotContain("\"Family\": 7", html, StringComparison.Ordinal);
    }

    // These tests are about the settings, not confirming them.
    private static async Task<CurrentUser> CallerAsync(OidcTestApp test, User user)
    {
        await test.NoSecondFactorAsync();
        var sessionId = Guid.NewGuid().ToString("N");
        await test.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private static Task<string> StoredMappingsAsync(OidcTestApp test) => test.WithDbAsync(async db =>
        System.Text.Json.Nodes.JsonNode.Parse(await db.Settings.Where(s => s.Name == OidcSettings.Section).Select(s => s.Json).SingleAsync(Ct))!["groupMappings"]!.ToJsonString());

    private static async Task<OidcSettings> GlobalAsync(OidcTestApp test)
    {
        await using var scope = test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Ct);
    }
}
