using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.Oidc;

/// <summary>The single sign-on page's table editor for group mappings, and what it stores.</summary>
public sealed class GroupMappingEditorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    [InlineData("family", 4, "Already mapped above")]
    public void Incomplete_or_repeated_rows_are_refused(string source, int? groupId, string problem)
    {
        List<GroupMappingRow> rows = [new() { Source = "Family", GroupId = 7 }, new() { Source = source, GroupId = groupId }];

        Assert.Equal(problem, GroupMappingRows.Problem(rows[1], rows));
        Assert.False(GroupMappingRows.TryBuild(rows, out var built, out var error));
        Assert.Empty(built);
        Assert.Contains(problem, error, StringComparison.Ordinal);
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
        Assert.Null(await OidcAdminActions.SaveGlobalAsync(test.Scopes, caller, global, Ct));

        using var client = await test.SignedInClientAsync(admin);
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

        Assert.Contains("Members of &quot;Family&quot; join <strong>Kin</strong>", html, StringComparison.Ordinal);
        Assert.Contains("they join Kin", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"(Kin|Admin|User|Guest) \(\d+\)"), html);
        Assert.DoesNotContain("\"Family\": 7", html, StringComparison.Ordinal);
    }

    private static async Task<CurrentUser> CallerAsync(OidcTestApp test, User user)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        await test.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    private static async Task<OidcSettings> GlobalAsync(OidcTestApp test)
    {
        await using var scope = test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, Ct);
    }
}
