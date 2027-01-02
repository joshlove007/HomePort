using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Monitorr;
using HomePort.Integrations.Plex;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Monitorr;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.Plugins.ShuckStop;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Pwa;
using HomePort.Web.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Whichever way somebody saves settings that can't be read: only an Admin may, and the audit log says so.</summary>
public sealed class RepairByAnyRoadTests : IDisposable
{
    private readonly SigninFixture _fixture = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    /// <summary>A change that looks at nothing itself, for every section there is.</summary>
    [Fact]
    public async Task No_change_writes_over_any_section_it_cant_read_unless_an_Admin_makes_it()
    {
        var wrong = new List<string>();
        var admin = new CurrentUser(null, "alex", GroupLevels.Admin, null);
        foreach (var (section, type) in SettingsCheck.KnownSections.Select(s => (s.Key, s.First())).Append((OidcProviderSettings.SectionFor("generic"), typeof(OidcProviderSettings))))
        {
            await StoreAsync(section, "[]");
            foreach (var (who, caller) in new[] { ("a Co-Admin", admin with { GroupId = GroupLevels.CoAdmin }), ("a token", admin with { IsScopedToken = true }), ("nobody", null) })
            {
                if (await SaveAsync(caller) != AdminWrite.Damaged || await StoredAsync(section) != "[]")
                {
                    wrong.Add($"{section}: saved by {who}");
                }
            }

            if (await SaveAsync(admin) is not null || !SettingsCheck.CanBeRead(section, (await StoredAsync(section))!) || await RepairsAsync(section) != 1)
            {
                wrong.Add($"{section}: not repaired by an Admin, or not logged once");
            }

            // What can be read is anybody's again, as far as this goes.
            if (await SaveAsync(admin with { GroupId = GroupLevels.CoAdmin }) is not null || await RepairsAsync(section) != 1)
            {
                wrong.Add($"{section}: still counts as unreadable");
            }

            Task<AdminError?> SaveAsync(CurrentUser? caller) => _fixture.WithScopeAsync(services =>
            {
                var db = services.GetRequiredService<HomePortDb>();
                return AdminWrite.RunAsync(db, async () =>
                {
                    var store = services.GetRequiredService<SettingsStore>();
                    await store.SaveWholeAsync(section, JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, JsonSerializerOptions.Web)!, Ct);
                    if (caller is not null)
                    {
                        // After the save, as some pages do.
                        AdminAudit.Add(db, caller, TimeProvider.System, "test.save", "Saved");
                        await db.SaveChangesAsync(Ct);
                    }

                    return null;
                }, Ct);
            });
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>The pages and routes that read such a section as the defaults, and so would save over it.</summary>
    [Theory]
    [InlineData("speedtest")]
    [InlineData("chat")]
    [InlineData("healthchecks")]
    [InlineData("shuckstop")]
    [InlineData("bookmarks")]
    [InlineData("config API: bookmarks")]
    [InlineData("config API: speedtest")]
    [InlineData("a widget's page")]
    public async Task A_Co_Admins_page_or_route_leaves_it_and_an_Admins_is_logged(string road)
    {
        var (section, json, save) = Road(road);
        var coAdmin = await SessionAsync("helper", GroupLevels.CoAdmin);
        var admin = await SessionAsync("alex", GroupLevels.Admin);
        await StoreAsync(section, json);

        Assert.Equal(StatusCodes.Status409Conflict, (await save(coAdmin))?.Status);
        Assert.Equal((json, 0), (await StoredAsync(section), await RepairsAsync(section)));

        Assert.Null(await save(admin));
        Assert.True(SettingsCheck.CanBeRead(section, (await StoredAsync(section))!));
        Assert.Equal(1, await RepairsAsync(section));
    }

    /// <summary>The Installable app switch writes nothing in the audit log when it stays as it's shown.</summary>
    [Fact]
    public async Task An_Admin_repairs_a_switch_that_stays_as_it_is()
    {
        var admin = await SessionAsync("alex", GroupLevels.Admin);
        await StoreAsync(PwaSettings.Section, "[]");
        Assert.Null(await PageAsync(admin, (services, caller) => PwaSettings.SaveAsync(services, caller, TimeProvider.System, new PwaSettings().Enabled)));
        Assert.Equal(1, await RepairsAsync(PwaSettings.Section));
    }

    /// <summary>A switch changes one field, so what was lost stays lost. That's no repair, whoever does it.</summary>
    [Fact]
    public async Task A_change_that_leaves_it_unreadable_is_no_repair()
    {
        var admin = await SessionAsync("alex", GroupLevels.Admin);
        foreach (var plugin in PluginList.All)
        {
            foreach (var json in Damages(plugin.SettingsType, plugin.Section).ToList())
            {
                await StoreAsync(plugin.Section, json);
                var refused = await PageAsync(admin, (services, caller) => PluginList.SetEnabledAsync(services, caller, plugin, "It", true, Ct));
                Assert.Equal((StatusCodes.Status409Conflict, json), (refused?.Status, await StoredAsync(plugin.Section)));
                Assert.Equal(0, await RepairsAsync(plugin.Section));
            }
        }
    }

    /// <summary>A null where HomePort needs a text can't be read, so clearing that text by its key writes it.</summary>
    [Fact]
    public async Task Clearing_a_text_that_cant_be_read_writes_it()
    {
        var admin = await SessionAsync("alex", GroupLevels.Admin);
        const string json = """{"url":null}""";
        await StoreAsync(PlexSettings.Section, json);
        Assert.False(SettingsCheck.CanBeRead(PlexSettings.Section, json));
        Assert.Equal(["url"], SettingsCheck.LostFields(PlexSettings.Section, json)!);
        Assert.Null(await ApplyAsync(admin, "plexURL", ""));
        var stored = (await StoredAsync(PlexSettings.Section))!;
        Assert.True(SettingsCheck.CanBeRead(PlexSettings.Section, stored));
        Assert.Equal("", JsonNode.Parse(stored)!["url"]!.GetValue<string>());
        Assert.Equal(1, await RepairsAsync(PlexSettings.Section));
    }

    /// <summary>For every section: whenever it can't be read, some field is named or nobody can tell which, and never one while it can.</summary>
    [Fact]
    public void What_was_lost_follows_the_rules_for_reading()
    {
        var wrong = new List<string>();
        foreach (var (section, type) in SettingsCheck.KnownSections.SelectMany(s => s.Select(type => (s.Key, type))))
        {
            var defaults = JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, JsonSerializerOptions.Web)!.AsObject();
            foreach (var field in defaults.Select(f => f.Key).ToList())
            {
                foreach (var value in new[] { "null", "[[[]]]", "\"text\"", "7" })
                {
                    var stored = (JsonObject)defaults.DeepClone();
                    stored[field] = JsonNode.Parse(value);
                    var json = stored.ToJsonString();
                    var lost = SettingsCheck.LostFields(section, json);
                    if (SettingsCheck.CanBeRead(section, json) != (lost is { Count: 0 }))
                    {
                        wrong.Add($"{section}.{field} = {value}: {(lost is null ? "nothing" : string.Join(", ", lost))}");
                    }
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// Whoever saves settings in a transaction of their own opens a <see cref="RepairWatch"/>, as <see cref="AdminWrite"/> does for
    /// everybody else, or says here why nobody's rights matter.
    /// </summary>
    [Fact]
    public void Every_transaction_that_saves_settings_is_watched()
    {
        string[] unattended =
        [
            // Cleans up in it, and saves its setting in an AdminWrite.
            "AuditRetention.cs",
            // What it reminded of, and what it sent: HomePort's own notes.
            "CredentialReminders.cs", "ShuckStopSettings.cs",
            // Docked apps that can't be read are never saved over there. The hints about frames are HomePort's own, and start again.
            "DockApps.cs", "TabFrameHints.cs",
            // Only tries the import, and never commits.
            "GateImport.cs",
            // Gives the logbook its id. What can't be read stops it before it saves.
            "LogbookSources.cs",
        ];
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "HomePort.slnx")))
        {
            root = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
        }

        var found = Directory.EnumerateFiles(Path.Combine(root, "src", "HomePort.Web"), "*.*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".cs" or ".razor" && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(file => (Name: Path.GetFileName(file), Text: File.ReadAllText(file)))
            .Where(file => file.Text.Contains("BeginTransactionAsync(", StringComparison.Ordinal) && !file.Text.Contains("new RepairWatch(", StringComparison.Ordinal) &&
                (file.Text.Contains("SaveWholeAsync(", StringComparison.Ordinal) || System.Text.RegularExpressions.Regex.IsMatch(file.Text, @"(?i)(settings|store|settingsStore)\.SaveAsync\(")))
            .Select(file => file.Name).Except(unattended).Order(StringComparer.Ordinal);
        Assert.Equal("", string.Join(", ", found));
    }

    private (string Section, string Json, Func<CurrentUser, Task<AdminError?>> Save) Road(string road) => road switch
    {
        "speedtest" => (SpeedtestSettings.Section, "[]", who => PageAsync(who, (services, caller) =>
            SpeedtestAdmin.SaveAsync(AdminCall.ForPage(services, caller), new SpeedtestSettings(), Ct))),
        "chat" => (ChatSettings.Section, "[]", who => PageAsync(who, (services, caller) => ChatAdmin.SaveAsync(AdminCall.ForPage(services, caller), new ChatSettings(), Ct))),
        "healthchecks" => (HealthChecksPluginSettings.Section, "[]", who => PageAsync(who, (services, caller) =>
            HealthChecksPluginAdmin.SaveAsync(services, caller, new HealthChecksPluginSettings(), [], Ct))),
        "shuckstop" => (ShuckStopSettings.Section, "[]", who => PageAsync(who, (services, caller) => ShuckStopAdmin.SaveAsync(services, caller, new ShuckStopSettings(), Ct))),
        "bookmarks" => (BookmarksSettings.Section, """{"header":[]}""", who => PageAsync(who, (services, _) =>
            BookmarkRules.SaveSettingsAsync(services.GetRequiredService<SettingsStore>(), true, "Links", true, Ct))),
        "config API: bookmarks" => (BookmarksSettings.Section, """{"header":[]}""", who => ApplyAsync(who, "homepageBookmarksHeader", "Links")),
        "config API: speedtest" => (SpeedtestSettings.Section, """{"enabled":[]}""", who => ApplyAsync(who, "SPEEDTEST-enabled", "true")),
        "a widget's page" => (MonitorrSettings.Section, """{"header":null}""", who => PageAsync(who, (services, caller) => MonitorrAdmin.SaveAsync(
            services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>(), TimeProvider.System, caller, new MonitorrSettings(), Ct))),
        _ => throw new ArgumentOutOfRangeException(nameof(road)),
    };

    private static IEnumerable<string> Damages(Type type, string section) =>
        JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, JsonSerializerOptions.Web)!.AsObject()
            .SelectMany(field => Enumerable.Select(["null", "[[[]]]"], (string value) => $$"""{"{{field.Key}}":{{value}}}"""))
            .Where(json => !json.Contains("nabled\"", StringComparison.Ordinal) && !SettingsCheck.CanBeRead(section, json));

    private Task<AdminError?> PageAsync(CurrentUser caller, Func<IServiceProvider, CurrentUser, Task<AdminError?>> change) =>
        AdminPage.RunAsCallerAsync(_fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, change);

    private Task<AdminError?> ApplyAsync(CurrentUser caller, string key, string value) => _fixture.WithScopeAsync(services =>
        ConfigUpdate.ApplyAsync(new DefaultHttpContext { RequestServices = services }, caller, new Dictionary<string, JsonNode?> { [key] = value }, Ct));

    private async Task<CurrentUser> SessionAsync(string name, int group)
    {
        var user = await _fixture.AddUserAsync(name, "Correct-horse-1", group);
        var session = new Session { Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) };
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(session);
            await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, group, session.Id);
    }

    private Task StoreAsync(string section, string json) => _fixture.Factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    });

    private Task<string?> StoredAsync(string section) => _fixture.WithScopeAsync(services =>
        services.GetRequiredService<HomePortDb>().Settings.Where(s => s.Name == section).Select(s => (string?)s.Json).SingleOrDefaultAsync(Ct));

    private Task<int> RepairsAsync(string section) => _fixture.WithScopeAsync(services =>
    {
        var start = string.Create(CultureInfo.InvariantCulture, $"Saved '{section}' again");
        return services.GetRequiredService<HomePortDb>().AuditLog.CountAsync(a => a.Action == SettingsRepair.Action && a.Detail!.StartsWith(start), Ct);
    });
}
