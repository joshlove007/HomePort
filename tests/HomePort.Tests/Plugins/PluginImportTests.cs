using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.Invites;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>The importer's part of the Chat, HealthChecks, Invites and ShuckStop plugins: their keys and tables.</summary>
public sealed class PluginImportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Plugin_keys_invites_and_chat_messages_are_imported()
    {
        using var factory = new HomePortFactory();
        using var organizr = new OrganizrFixture();
        organizr.EditConfig("\t'BOOKMARK-enabled' => true,", """
            	'BOOKMARK-enabled' => true,
            	'CHAT-enabled' => true,
            	'CHAT-Auth-include' => '4',
            	'CHAT-authKey-include' => 'made-up-pusher-key',
            	'INVITES-enabled' => true,
            	'INVITES-maximum-invites' => '3',
            	'INVITES-plexLibraries' => '1,2',
            	'HEALTHCHECKS-enabled' => true,
            	'HEALTHCHECKS-all-items' => [
            		'0' => ['name' => 'Plex', 'uuid' => '0b1c2d3e-0000-4000-8000-000000000001', 'internalURL' => 'http://plex.example.test:32400', 'enabled' => 'true'],
            	],
            	'SHUCKSTOP-14' => true,
            	'SHUCKSTOP-emails' => 'deals@example.test',
            """);
        organizr.Execute("""
            CREATE TABLE invites (id INTEGER PRIMARY KEY, code TEXT UNIQUE, date DATETIME, email TEXT, username TEXT, dateused DATETIME,
                usedby TEXT, ip TEXT, valid TEXT, type TEXT, invitedby TEXT);
            INSERT INTO invites VALUES (1, 'FAKEOPEN01', '2026-01-02 03:04:05', 'friend@example.test', 'O&#039;Brien', NULL, NULL, NULL, 'Yes', 'plex', 'admin'),
                (2, 'FAKEUSED02', '2026-01-03 03:04:05', NULL, 'Dana', '2026-01-04 05:06:07', 'dana', '198.51.100.7', 'No', 'emby', 'admin');
            CREATE TABLE chatroom (id INTEGER PRIMARY KEY, username TEXT, gravatar TEXT, uid TEXT, date DATETIME, ip TEXT, message TEXT);
            INSERT INTO chatroom VALUES (7, 'alice', NULL, 'u1', '2026-02-01 10:00:00', '198.51.100.8', 'Hi &lt;b&gt;all&lt;/b&gt;'),
                (8, 'mallory', NULL, 'u9', '2026-02-01 10:01:00', '198.51.100.9', 'Who am I?');
            """);

        var report = await RunAsync(factory, organizr);
        // Between the imports: a newer use in HomePort (kept), an older one than Organizr's (replaced).
        await factory.UpdateAsync(async db =>
        {
            await db.Invites.Where(i => i.CodeHash == Invite.HashOf("FAKEOPEN01")).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.LastUsed, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)).SetProperty(i => i.LastUsedBy, "local-person"), Cancel);
            await db.Invites.Where(i => i.CodeHash == Invite.HashOf("FAKEUSED02")).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.LastUsed, new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc)).SetProperty(i => i.LastUsedBy, "older-use"), Cancel);
        });
        var again = await RunAsync(factory, organizr);

        Assert.Equal(2, report.Count("Invites").Created);
        Assert.Equal(2, again.Count("Invites").Updated);
        Assert.Equal(2, report.Count("Chat messages").Created);
        // Pusher's key is kept as a secret for a later Pusher option; Plex sharing's keys wait in the unmapped bag.
        Assert.Contains("unmapped.CHAT-authKey-include", report.Secrets);
        Assert.Contains("INVITES-plexLibraries", report.UnmappedKeys);
        await factory.UpdateAsync(async db =>
        {
            var invites = await db.Invites.OrderBy(i => i.Created).ToListAsync(Cancel);
            Assert.Equal(2, invites.Count);
            Assert.Equal(Invite.HashOf("FAKEOPEN01"), invites[0].CodeHash);
            Assert.Equal("O'Brien", invites[0].Name);
            Assert.Equal(GroupLevels.User, invites[0].GroupId);
            Assert.False(invites[0].IsUsedUp);
            Assert.Null(invites[0].Expires);
            Assert.True(invites[1].IsUsedUp);
            Assert.Equal("dana", invites[1].LastUsedBy);
            Assert.Equal(("local-person", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)), (invites[0].LastUsedBy, invites[0].LastUsed));
            Assert.Equal("emby", invites[1].Type);
            Assert.NotNull(await InviteRules.FindUsableAsync(db, "fake-open-01", DateTime.UtcNow, Cancel));
            Assert.Null(await InviteRules.FindUsableAsync(db, "FAKEUSED02", DateTime.UtcNow, Cancel));

            var messages = await db.ChatMessages.OrderBy(m => m.Id).ToListAsync(Cancel);
            Assert.Equal([7L, 8L], messages.Select(m => m.Id));
            Assert.Equal("Hi <b>all</b>", messages[0].Text);
            Assert.Equal(2, messages[0].UserId);
            Assert.Null(messages[1].UserId);
        });

        var chat = await SectionAsync(factory, "chat");
        Assert.True(chat["enabled"]!.GetValue<bool>());
        Assert.Equal(GroupLevels.User, chat["groupId"]!.GetValue<int>());
        Assert.Equal(3, (await SectionAsync(factory, "invites"))["maximumInvites"]!.GetValue<int>());
        Assert.True((await SectionAsync(factory, "shuckstop"))["tb14"]!.GetValue<bool>());
        var items = HealthCheckItem.Parse((await SectionAsync(factory, "healthchecks"))["items"]!.GetValue<string>());
        var plex = Assert.Single(items);
        Assert.Equal(("Plex", "http://plex.example.test:32400", true), (plex.Name, plex.InternalUrl, plex.Enabled));
        Assert.Null(plex.Problem());
    }

    private static async Task<ImportReport> RunAsync(HomePortFactory factory, OrganizrFixture organizr)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
        return await importer.ApplyAsync(organizr.DatabasePath, organizr.ConfigPath, factory.DataPath, null, Cancel);
    }

    private static async Task<JsonObject> SectionAsync(HomePortFactory factory, string name)
    {
        JsonObject? section = null;
        await factory.UpdateAsync(async db =>
            section = JsonNode.Parse((await db.Settings.SingleAsync(s => s.Name == name, Cancel)).Json)!.AsObject());
        return section!;
    }
}
