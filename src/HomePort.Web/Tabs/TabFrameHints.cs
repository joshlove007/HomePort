using System.Data;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// Tabs the frame check (<see cref="FrameCheck"/>) found can't be shown inside HomePort, kept in the settings section
/// <see cref="Section"/> so the portal can say so on the tab's pane (<c>data-frame-hint="blocked"</c>). Each entry is
/// the tab id and a short hash of the address that was checked and of HomePort's origin it was checked for, never the
/// address itself: a hint stops applying as soon as the tab's <see cref="Tab.Url"/> changes, until it's checked again,
/// and only applies to people who open HomePort on that same origin (an app may allow one of HomePort's addresses and
/// not another, and an http:// app is only blocked under an https:// portal). Addresses with variables aren't kept at
/// all: they open a different address for each person (or each address HomePort is opened on).
/// </summary>
public sealed class TabFrameHints
{
    public const string Section = "tabs.frameHints";

    /// <summary>Tab id to the hash of the portal origin and address found blocked.</summary>
    public Dictionary<int, string> Blocked { get; set; } = [];

    /// <summary>
    /// For the portal: read once per page, then ask <see cref="IsBlocked"/> per tab. Hints that can't be read are none: they're only
    /// what the last checks found, and the next one starts them again.
    /// </summary>
    public static async Task<TabFrameHints> LoadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetCheckedAsync<TabFrameHints>(Section, cancellationToken);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return new TabFrameHints();
        }
    }

    /// <summary>The tab's current address was checked for a portal on <paramref name="portal"/> and can't be framed there.</summary>
    public bool IsBlocked(Tab tab, Uri portal) => Blocked.TryGetValue(tab.Id, out var hash) && hash == Hash(portal, tab.Url);

    /// <summary>
    /// Remembers a check of <paramref name="url"/> for a portal on <paramref name="portal"/>: blocked sets the hint,
    /// allowed clears it, and a check that couldn't tell leaves whatever was known. Only while the tab's saved address
    /// is still <paramref name="url"/> (checked inside the write, so a save that changed it meanwhile wins), and never
    /// for an address with variables.
    /// </summary>
    internal static Task RecordAsync(HomePortDb db, SettingsStore settings, int tabId, string? url, Uri portal, FrameVerdict verdict, CancellationToken cancellationToken)
    {
        if (verdict == FrameVerdict.Unknown || !Rememberable(url))
        {
            return Task.CompletedTask;
        }

        return UpdateAsync(db, settings, async hints =>
        {
            var saved = await db.Tabs.AsNoTracking().Where(t => t.Id == tabId).Select(t => t.Url).FirstOrDefaultAsync(cancellationToken);
            if (saved?.Trim() != url?.Trim())
            {
                return false;
            }

            if (verdict == FrameVerdict.Allowed)
            {
                return hints.Blocked.Remove(tabId);
            }

            var hash = Hash(portal, url);
            var changed = !hints.Blocked.TryGetValue(tabId, out var old) || old != hash;
            hints.Blocked[tabId] = hash;
            return changed;
        }, cancellationToken);
    }

    /// <summary>Drops a deleted tab's hint.</summary>
    internal static Task ForgetAsync(HomePortDb db, SettingsStore settings, int tabId, CancellationToken cancellationToken) =>
        UpdateAsync(db, settings, hints => Task.FromResult(hints.Blocked.Remove(tabId)), cancellationToken);

    /// <summary>An address that's the same for everyone: no URL variables (<c>{username}</c>, <c>{domain}</c>...).</summary>
    internal static bool Rememberable(string? url) => !string.IsNullOrWhiteSpace(url) && !url.Contains('{', StringComparison.Ordinal);

    /// <summary>
    /// Reads the hints, applies <paramref name="change"/> (true when it changed something), drops tabs that no longer
    /// exist (so a hint can't outlive its tab, however it was deleted) and saves when anything changed. The section is
    /// saved whole, so every change runs in a write transaction taken before the read (Serializable, which SQLite starts
    /// with BEGIN IMMEDIATE): writers take turns on SQLite's one write lock, in this process and outside it, and a caller
    /// that already holds one (an admin page's change) simply keeps it. No lock of HomePort's own, so there's no second
    /// lock to take in the wrong order.
    /// </summary>
    private static async Task UpdateAsync(HomePortDb db, SettingsStore settings, Func<TabFrameHints, Task<bool>> change, CancellationToken cancellationToken)
    {
        var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        await using (own)
        {
            var hints = await LoadAsync(settings, cancellationToken);
            var changed = await change(hints);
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

            if (own is not null)
            {
                await own.CommitAsync(cancellationToken);
            }
        }
    }

    internal static string Hash(Uri portal, string? url) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Origin(portal)}\n{url?.Trim()}")))[..16];

    /// <summary>scheme://host[:port], lowercase, default port left out: the same however the portal's address was written.</summary>
    internal static string Origin(Uri portal) => portal.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
}
