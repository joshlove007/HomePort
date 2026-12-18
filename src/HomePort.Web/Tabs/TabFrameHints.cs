using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// Tabs the frame check (<see cref="FrameCheck"/>) found can't be shown inside HomePort, kept in the settings section
/// <see cref="Section"/> so the portal can say so on the tab's pane (<c>data-frame-hint="blocked"</c>). Each entry is
/// the tab id and a short hash of the address that was checked, never the address itself: a hint stops applying as
/// soon as the tab's <see cref="Tab.Url"/> changes, until it's checked again.
/// </summary>
public sealed class TabFrameHints
{
    public const string Section = "tabs.frameHints";

    /// <summary>Tab id to the hash of the address found blocked.</summary>
    public Dictionary<int, string> Blocked { get; set; } = [];

    /// <summary>For the portal: read once per page, then ask <see cref="IsBlocked"/> per tab.</summary>
    public static Task<TabFrameHints> LoadAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        settings.GetAsync<TabFrameHints>(Section, cancellationToken);

    /// <summary>The tab's current address was checked and can't be framed.</summary>
    public bool IsBlocked(Tab tab) => Blocked.TryGetValue(tab.Id, out var hash) && hash == Hash(tab.Url);

    /// <summary>
    /// Remembers a check of <paramref name="url"/> (the tab's saved address): blocked sets the hint, allowed clears it,
    /// and a check that couldn't tell leaves whatever was known.
    /// </summary>
    internal static async Task RecordAsync(HomePortDb db, SettingsStore settings, int tabId, string? url, FrameVerdict verdict, CancellationToken cancellationToken)
    {
        if (verdict == FrameVerdict.Unknown)
        {
            return;
        }

        var hints = await LoadAsync(settings, cancellationToken);
        var changed = verdict == FrameVerdict.Blocked
            ? !hints.Blocked.TryGetValue(tabId, out var old) || old != Hash(url)
            : hints.Blocked.Remove(tabId);
        if (verdict == FrameVerdict.Blocked)
        {
            hints.Blocked[tabId] = Hash(url);
        }

        await SaveAsync(db, settings, hints, changed, cancellationToken);
    }

    /// <summary>Drops a deleted tab's hint.</summary>
    internal static async Task ForgetAsync(HomePortDb db, SettingsStore settings, int tabId, CancellationToken cancellationToken)
    {
        var hints = await LoadAsync(settings, cancellationToken);
        await SaveAsync(db, settings, hints, hints.Blocked.Remove(tabId), cancellationToken);
    }

    /// <summary>Saves, leaving out tabs that no longer exist, so a hint can't outlive its tab whichever way it was deleted.</summary>
    private static async Task SaveAsync(HomePortDb db, SettingsStore settings, TabFrameHints hints, bool changed, CancellationToken cancellationToken)
    {
        var ids = hints.Blocked.Keys.ToList();
        var existing = await db.Tabs.Where(t => ids.Contains(t.Id)).Select(t => t.Id).ToListAsync(cancellationToken);
        foreach (var gone in ids.Except(existing))
        {
            changed |= hints.Blocked.Remove(gone);
        }

        if (changed)
        {
            await settings.SaveAsync(Section, hints, cancellationToken);
        }
    }
    internal static string Hash(string? url) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url?.Trim() ?? string.Empty)))[..16];
}
