using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Portal;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.Plugins.ShuckStop;
using HomePort.Web.Plugins.Speedtest;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins;

/// <summary>
/// One plugin on the Plugins page (<c>/admin/plugins</c>): its settings page (a sub-page registered with
/// <c>[AdminNav(Parent = PluginsPage.Path)]</c>, which gives the name and icon), what it does in one line, and where its
/// on/off switch is kept.
/// </summary>
/// <param name="EnabledKey">The switch's property in the settings section (Organizr's names, docs/import.md).</param>
/// <param name="AuditAction">The action the plugin's own settings page writes, so the audit log reads the same.</param>
/// <param name="SettingsType">The class the plugin reads its section into; a switch it couldn't read isn't saved.</param>
internal sealed record PluginEntry(string Href, string Description, string Section, string EnabledKey, string AuditAction, Type SettingsType);

/// <summary>A plugin's line on the Plugins page: on or off, and a word about how it's doing.</summary>
internal sealed record PluginState(bool Enabled, AdminStatus Status, string? Label, string? Detail);

internal static class PluginList
{
    public static IReadOnlyList<PluginEntry> All { get; } =
    [
        new(BookmarksAdminPage.Route, "Links in categories, on a Bookmarks tab and a homepage widget.",
            BookmarksSettings.Section, "pluginEnabled", "bookmarks.settings", typeof(BookmarksSettings)),
        new(SpeedtestView.AdminPath, "Tests the speed between someone's device and HomePort, from their account menu.",
            SpeedtestSettings.Section, "enabled", "speedtest.settings", typeof(SpeedtestSettings)),
        new("/admin/plugins/invites", "Codes that let someone create their own account in a group you choose.",
            InvitesSettings.Section, "enabled", "invite.settings", typeof(InvitesSettings)),
        new("/admin/plugins/chat", "A shared chat room for signed-in people, in their account menu.",
            ChatSettings.Section, "enabled", "chat.settings", typeof(ChatSettings)),
        new("/admin/plugins/healthchecks", "Tells healthchecks.io (or your own server) whether each service answered.",
            HealthChecksPluginSettings.Section, "enabled", "healthchecks.settings", typeof(HealthChecksPluginSettings)),
        new("/admin/plugins/shuckstop", "Emails new deals on external drives worth taking apart for the disk inside.",
            ShuckStopSettings.Section, "enabled", "shuckstop.settings", typeof(ShuckStopSettings)),
    ];

    public static PluginEntry? Find(string href) =>
        All.FirstOrDefault(plugin => string.Equals(plugin.Href, href, StringComparison.OrdinalIgnoreCase));

    /// <summary>Each plugin's state, by settings page. Reads only the database: no plugin calls out to anything here.</summary>
    public static async Task<Dictionary<string, PluginState>> ReadAsync(HomePortDb db, SettingsStore store, DateTime now, CancellationToken cancellationToken)
    {
        var bookmarks = await BookmarksSettings.ReadAsync(store, cancellationToken);
        var speedtest = await ReadSpeedtestAsync(store, cancellationToken);
        var invites = await InviteRules.ReadSettingsAsync(store, cancellationToken);
        var chat = await ChatSettings.ReadAsync(store, cancellationToken);
        var healthChecks = await HealthChecksPluginSettings.ReadAsync(store, cancellationToken);
        var shuckStop = await ShuckStopSettings.ReadAsync(store, cancellationToken);
        var services = HealthCheckItem.Parse(healthChecks.Items).Count;
        var addresses = shuckStop.EmailList().Count;
        var openInvites = await db.Invites.CountAsync(invite => invite.UseCount < invite.MaxUses && (invite.Expires == null || invite.Expires > now), cancellationToken);

        return new Dictionary<string, PluginState>(StringComparer.OrdinalIgnoreCase)
        {
            [BookmarksAdminPage.Route] = On(bookmarks.PluginEnabled, Count(await db.Bookmarks.CountAsync(cancellationToken), "bookmark")),
            [SpeedtestView.AdminPath] = On(speedtest.Enabled, Count(await db.SpeedtestResults.CountAsync(cancellationToken), "test") + " run"),
            ["/admin/plugins/invites"] = On(invites.Enabled, Count(openInvites, "open invite")),
            ["/admin/plugins/chat"] = On(chat.Enabled, Count(await db.ChatMessages.CountAsync(cancellationToken), "message")),
            ["/admin/plugins/healthchecks"] = services == 0 && healthChecks.Enabled
                ? new PluginState(true, AdminStatus.NeedsSetup, "No services yet", null)
                : On(healthChecks.Enabled, Count(services, "service")),
            ["/admin/plugins/shuckstop"] = addresses == 0 && shuckStop.Enabled
                ? new PluginState(true, AdminStatus.NeedsSetup, "No email addresses", null)
                : On(shuckStop.Enabled, Count(addresses, "address", "addresses")),
        };
    }

    /// <summary>
    /// Turns <paramref name="plugin"/> on or off, keeping everything else in its section as it is (as its own settings
    /// page would; Co-Admins may, like there). A section that can't be read isn't touched.
    /// </summary>
    public static async Task<AdminError?> SetEnabledAsync(IServiceProvider services, CurrentUser caller, PluginEntry plugin, string name, bool enabled, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        Dictionary<string, JsonNode?> section;
        try
        {
            section = await store.GetAsync<Dictionary<string, JsonNode?>>(plugin.Section, cancellationToken);
        }
        catch (JsonException)
        {
            return Unreadable(name);
        }

        // Settings are read without regard to case, so an old "Enabled" would compete with the new value.
        foreach (var key in section.Keys.Where(key => string.Equals(key, plugin.EnabledKey, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            section.Remove(key);
        }

        section[plugin.EnabledKey] = JsonValue.Create(enabled);

        // The plugin reads the section into its own class; one it can't read (a value of the wrong type) counts as
        // never saved, so the switch wouldn't take. Leave it alone rather than record a change that does nothing.
        try
        {
            SettingsStore.Deserialize(JsonSerializer.Serialize(section), plugin.SettingsType);
        }
        catch (JsonException)
        {
            return Unreadable(name);
        }

        AdminAudit.Add(services.GetRequiredService<HomePortDb>(), caller, services.GetRequiredService<TimeProvider>(), plugin.AuditAction,
            $"{name}: turned {(enabled ? "on" : "off")}");
        await store.SaveAsync(plugin.Section, section, cancellationToken);
        return null;
    }

    private static AdminError Unreadable(string name) =>
        new(StatusCodes.Status409Conflict, $"The saved {name} settings can't be read, so they weren't changed.");

    // Speed test has no reader of its own that forgives a section it can't read; one bad section mustn't take the
    // whole Plugins page down, so it reads as never saved (off), as the other plugins' do.
    private static async Task<SpeedtestSettings> ReadSpeedtestAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        try
        {
            return await store.GetAsync<SpeedtestSettings>(SpeedtestSettings.Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new SpeedtestSettings();
        }
    }

    private static PluginState On(bool enabled, string detail) =>
        enabled ? new PluginState(true, AdminStatus.Ok, "On", detail) : new PluginState(false, AdminStatus.Off, null, null);

    private static string Count(int count, string noun, string? plural = null) =>
        count == 1 ? $"1 {noun}" : string.Create(CultureInfo.InvariantCulture, $"{count} {plural ?? noun + "s"}");
}
