using System.Text.Json;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.ShuckStop;

/// <summary>
/// The ShuckStop plugin's settings section <c>shuckstop</c> (docs/import.md): which external drives to watch for and
/// who hears about deals. Organizr compared a deal list it bundled; HomePort doesn't ship one, so the deals come from
/// a feed address the admin sets (<see cref="FeedUrl"/>, format in docs/plugins.md).
/// </summary>
internal sealed class ShuckStopSettings
{
    public const string Section = "shuckstop";

    public const string DefaultSchedule = "*/5 * * * *";

    public static readonly int[] Capacities = [8, 10, 12, 14, 16, 18, 20];

    public static readonly (string Key, string Label)[] Families =
    [
        ("easystore", "WD easystore"),
        ("my-book", "WD My Book"),
        ("elements", "WD Elements"),
    ];

    public bool Enabled { get; set; }

    public bool CronEnabled { get; set; }

    public string CronSchedule { get; set; } = DefaultSchedule;

    /// <summary><c>SHUCKSTOP-emails</c>: who gets the deals, separated by commas.</summary>
    public string Emails { get; set; } = string.Empty;

    public bool Easystore { get; set; }

    public bool MyBook { get; set; }

    public bool Elements { get; set; }

    public bool Tb8 { get; set; }

    public bool Tb10 { get; set; }

    public bool Tb12 { get; set; }

    public bool Tb14 { get; set; }

    public bool Tb16 { get; set; }

    public bool Tb18 { get; set; }

    public bool Tb20 { get; set; }

    /// <summary>HomePort's own: where the deal list is read from (http or https JSON).</summary>
    public string FeedUrl { get; set; } = string.Empty;

    public bool Watches(string family) => family switch
    {
        "easystore" => Easystore,
        "my-book" => MyBook,
        "elements" => Elements,
        _ => false,
    };

    public bool Watches(int capacityTb) => capacityTb switch
    {
        8 => Tb8,
        10 => Tb10,
        12 => Tb12,
        14 => Tb14,
        16 => Tb16,
        18 => Tb18,
        20 => Tb20,
        _ => false,
    };

    public List<string> EmailList() =>
        (Emails ?? string.Empty).Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static async Task<ShuckStopSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<ShuckStopSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new ShuckStopSettings();
        }
    }
}

/// <summary>
/// Deals already emailed, per recipient, so each goes to each address once (settings section <c>shuckstop.sent</c>).
/// Ids still in the feed are always remembered; of the ones the feed no longer lists, the newest <see cref="Keep"/>
/// per recipient (a deal that comes back later isn't sent again too soon). Every change is one write transaction, so
/// a run and the deliveries it queued never lose each other's ids.
/// </summary>
internal sealed class ShuckStopSent
{
    public const string Section = "shuckstop.sent";

    public const int Keep = 500;

    /// <summary>Recipient (<see cref="KeyOf"/>) to the ids sent to them, oldest first.</summary>
    public Dictionary<string, List<string>> Recipients { get; set; } = [];

    public static string KeyOf(string address) => address.Trim().ToLowerInvariant();

    public bool Has(string recipient, string id) => Recipients.TryGetValue(recipient, out var ids) && ids.Contains(id, StringComparer.Ordinal);

    /// <summary>The ids to keep of <paramref name="ids"/> (oldest first): all still <paramref name="listed"/>, and the newest <see cref="Keep"/> others.</summary>
    public static List<string> Prune(IReadOnlyList<string> ids, IReadOnlySet<string> listed)
    {
        var unlisted = ids.Where(id => !listed.Contains(id)).ToList();
        var keepUnlisted = unlisted.Skip(Math.Max(0, unlisted.Count - Keep)).ToHashSet(StringComparer.Ordinal);
        return ids.Where(id => listed.Contains(id) || keepUnlisted.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Drops recipients no longer configured and old ids (<see cref="Prune"/>); returns what's left.</summary>
    public static Task<ShuckStopSent> PruneAsync(
        HomePortDb db, TimeProvider time, IReadOnlyCollection<string> recipients, IReadOnlySet<string> listed, CancellationToken cancellationToken) =>
        ChangeAsync(db, time, sent => sent.Recipients = sent.Recipients
            .Where(pair => recipients.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => Prune(pair.Value, listed), StringComparer.Ordinal), cancellationToken);

    /// <summary>Remembers <paramref name="ids"/> as delivered to <paramref name="recipient"/>.</summary>
    public static Task RecordAsync(HomePortDb db, TimeProvider time, string recipient, IEnumerable<string> ids, CancellationToken cancellationToken) =>
        ChangeAsync(db, time, sent =>
        {
            var list = sent.Recipients.TryGetValue(recipient, out var known) ? known : sent.Recipients[recipient] = [];
            list.AddRange(ids.Where(id => !list.Contains(id, StringComparer.Ordinal)));
        }, cancellationToken);

    private static async Task<ShuckStopSent> ChangeAsync(HomePortDb db, TimeProvider time, Action<ShuckStopSent> change, CancellationToken cancellationToken)
    {
        var store = new SettingsStore(db, time);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var sent = await ReadAsync(store, cancellationToken);
        change(sent);
        await store.SaveAsync(Section, sent, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return sent;
    }

    /// <summary>What's recorded; a section that can't be read counts as nothing sent.</summary>
    public static async Task<ShuckStopSent> ReadAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        try
        {
            return await store.GetAsync<ShuckStopSent>(Section, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return new ShuckStopSent();
        }
    }
}
