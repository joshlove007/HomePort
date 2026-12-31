using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Hosting;
using HomePort.Web.Https;

namespace HomePort.Web.Certificates;

/// <summary>
/// While HomePort's own https is on: says so once when a certificate that's used runs out soon (30, 14, 7 and 1 days before),
/// and when a name doesn't get the certificate it should. As audit entries, which the security alerts turn into alerts.
/// Rigging renews its own certificates, so only the second kind is said about those.
/// </summary>
internal static class CertificateWatch
{
    /// <summary>The settings section with what was said already.</summary>
    public const string Section = "certificate-alerts";

    public const string ExpiringAction = "certificate.expiring";
    public const string UnusableAction = "certificate.unusable";

    private const int MostAtOnce = 8;
    private static readonly int[] Days = [30, 14, 7, 1];

    // Something that's gone for this long is said again when it's back. Longer than HomePort takes to know its apps after a start.
    private static readonly TimeSpan Remember = TimeSpan.FromDays(2);

    // About one certificate and a number of days, so there's nothing to say again, also after HomePort was off for a while.
    private static readonly TimeSpan RememberDays = TimeSpan.FromDays(100);
    private static readonly TimeSpan NoteAgain = TimeSpan.FromHours(12);

    private sealed record Finding(string Action, string Key, string Text);

    private sealed class Told
    {
        public Dictionary<string, DateTime> Seen { get; set; } = [];
    }

    public static async Task RunAsync(IServiceProvider services, DateTime now, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        if (HttpsSettings.Parse((await db.Settings.FindAsync([HttpsSettings.Section], cancellationToken))?.Json)?.State != HttpsState.On)
        {
            return;
        }

        var options = services.GetRequiredService<HomePortOptions>();
        var found = Find(await CertificateOverview.ReadAsync(services, cancellationToken), options, now);
        if (found.Count == 0)
        {
            return;
        }

        await AdminWrite.RunAsync(db, async () =>
        {
            var told = await store.GetAsync<Told>(Section, cancellationToken);
            var recent = told.Seen.Where(one => (now - one.Value).Duration() < (one.Key.StartsWith("expiring|", StringComparison.Ordinal) ? RememberDays : Remember)).ToDictionary(StringComparer.Ordinal);
            var fresh = found.Where(one => !recent.ContainsKey(one.Key)).ToList();
            if (fresh.Count == 0 && found.TrueForAll(one => now - recent[one.Key] < NoteAgain))
            {
                return null;
            }

            found.ForEach(one => recent[one.Key] = now);
            await store.SaveAsync(Section, new Told { Seen = recent }, cancellationToken);
            foreach (var kind in fresh.GroupBy(one => one.Action))
            {
                var texts = kind.Select(one => one.Text).ToList();
                db.AuditLog.Add(new AuditEntry
                {
                    Time = now, Action = kind.Key,
                    Detail = string.Join(". ", texts.Take(MostAtOnce)) + (texts.Count > MostAtOnce ? string.Create(CultureInfo.InvariantCulture, $". And {texts.Count - MostAtOnce} more") : string.Empty),
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    private static List<Finding> Find(CertificateOverview overview, HomePortOptions options, DateTime now)
    {
        // Extra names are often ones no authority signs for, such as the server's name at home.
        var extra = options.AdditionalHosts.Select(CertificateNames.Normalize).OfType<string>().ToHashSet(StringComparer.Ordinal);
        extra.Remove(CertificateNames.Normalize(options.Address.PortalHost) ?? string.Empty);
        var found = new List<Finding>();
        foreach (var name in overview.Names.Where(choice => choice.Id is null && !extra.Contains(choice.Name)))
        {
            found.Add(new(UnusableAction, $"none|{name.Name}", $"There's no certificate for {name.Name}, so browsers warn"));
        }

        foreach (var used in overview.Names.Where(choice => choice.Id is not null).GroupBy(choice => (choice.Id, choice.Version!.Fingerprint, choice.Overruled, choice.IsPrevious)))
        {
            var (id, version, names) = (used.Key.Id!, used.First().Version!, CertificateNames.Shorten([.. used.Select(choice => choice.Name)]));
            var item = overview.Settings.Find(id)!;
            if (!CertificateChooser.IsValid(version, now))
            {
                found.Add(new(UnusableAction, $"invalid|{version.Fingerprint}", $"The certificate '{id}' for {names} {Validity(version, now)}, and there's no valid one, so browsers warn"));
                continue;
            }

            if (used.Key.IsPrevious)
            {
                found.Add(new(UnusableAction, $"previous|{item.Current?.Fingerprint}", $"The certificate '{id}' for {names} can't be used, so HomePort uses the one before it, valid until {Day(version.NotAfter)}"));
            }

            foreach (var choice in used.Where(choice => choice.Overruled))
            {
                var chosen = overview.Settings.Choices.GetValueOrDefault(choice.Name);
                found.Add(new(UnusableAction, $"overruled|{choice.Name}|{chosen}|{id}", $"{choice.Name} uses the certificate '{id}', because '{chosen}', which an Admin chose for it, can't be used now"));
            }

            // Steps longer than a third of its life are skipped: it was never far from that.
            var life = version.NotAfter - version.NotBefore;
            if (ItemOwners.Parse(item.Owner) != ItemOwner.Rigging &&
                Days.Where(days => TimeSpan.FromDays(days) <= life / 3 && version.NotAfter - now <= TimeSpan.FromDays(days)).DefaultIfEmpty().Min() is var step and > 0)
            {
                found.Add(new(ExpiringAction, string.Create(CultureInfo.InvariantCulture, $"expiring|{version.Fingerprint}|{step}"),
                    $"The certificate '{id}' for {names} is valid until {Day(version.NotAfter)}"));
            }
        }

        return [.. found.DistinctBy(one => one.Key, StringComparer.Ordinal)];
    }

    private static string Validity(CertificateVersion version, DateTime now) =>
        version.NotAfter <= now ? $"expired on {Day(version.NotAfter)}" : $"isn't valid before {Day(version.NotBefore)}";

    private static string Day(DateTime time) => time.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
}
