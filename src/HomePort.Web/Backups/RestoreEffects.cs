using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Backups;

/// <summary>One thing a restore changes. <paramref name="Warn"/>: it can lock people out, or let people in again.</summary>
internal sealed record RestoreEffect(string Text, bool Warn = false);

/// <summary>What a restore takes away or brings back, compared with now, in words for the question before it's staged.</summary>
internal static class RestoreEffects
{
    public static async Task<IReadOnlyList<RestoreEffect>> ListAsync(
        HomePortDb db, RestorePreview preview, RehearsalReport report, DateTime now, CancellationToken cancellationToken)
    {
        var localAccount = (await LocalAccount.FindAsync(db, cancellationToken))?.Username;
        var followsShip = await ShipMode.IsOnAsync(db, cancellationToken);
        List<RestoreEffect> effects = [new($"It was made {Age(preview.Created, now)}. Everything changed since then is lost: people, passwords, tabs, settings and the audit log.")];

        (string Word, long Then, long Now)[] counts =
        [
            ("people", preview.Counts.GetValueOrDefault("Users"), await db.Users.CountAsync(cancellationToken)),
            ("groups", preview.Counts.GetValueOrDefault("Groups"), await db.Groups.CountAsync(cancellationToken)),
            ("tabs", preview.Counts.GetValueOrDefault("Tabs"), await db.Tabs.CountAsync(cancellationToken)),
            ("API tokens", preview.Counts.GetValueOrDefault("ApiTokens"), await db.ApiTokens.CountAsync(cancellationToken)),
        ];
        var different = counts.Where(count => count.Then != count.Now).Select(count => string.Create(CultureInfo.InvariantCulture, $"{count.Now} {count.Word} now, {count.Then} in it")).ToList();
        if (different.Count > 0)
        {
            effects.Add(new($"The numbers differ: {string.Join("; ", different)}."));
        }

        effects.Add(report.LocalAccount is { } name
            ? new($"The Local account \"{name}\" is in it, with the password and authenticator it had then.")
            : localAccount is null
                ? new("There's no Local account in it, and there's none now.")
                : new($"The Local account \"{localAccount}\" isn't in it, so you lose that way in. Set it up again afterwards.", Warn: true));

        effects.Add((report.FollowsShip, followsShip) switch
        {
            (true, true) => new("HomePort follows SHIP in it, as it does now: people and their levels come from SHIP."),
            (true, false) => new("HomePort follows SHIP in it, and doesn't now. After the restore, people come from SHIP and sign in with SHIP only, except the Local account.", Warn: true),
            (false, true) => new("HomePort doesn't follow SHIP in it, so it stops doing that. The accounts, levels and passwords in it count again, also for people SHIP has blocked since.", Warn: true),
            _ => new("HomePort doesn't follow SHIP in it, and doesn't now."),
        });
        if (report is { FollowsShip: true, LocalAccount: null })
        {
            effects.Add(new("Without a Local account, nobody gets in when SHIP can't be reached.", Warn: true));
        }

        return effects;
    }

    // Older than a week, HumanText gives only the date; here the age is the point.
    private static string Age(DateTime created, DateTime now) => (now - created).TotalDays < 7
        ? HumanText.Ago(created, now)
        : $"{HumanText.Count((int)(now - created).TotalDays, "day")} ago, on {created.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";
}
