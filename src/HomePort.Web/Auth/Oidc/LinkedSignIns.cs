using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

internal sealed record LinkedSignIn(string Id, string Name, DateTime Since, bool Usable);

/// <summary>The single sign-on linked to an account, and what its owner hears about it.</summary>
internal static class LinkedSignIns
{
    public static async Task<List<LinkedSignIn>> OfAsync(HomePortDb db, SettingsStore settings, int userId, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(settings, cancellationToken);
        var links = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == userId).Select(l => new { l.Provider, l.Issuer, l.Linked }).ToListAsync(cancellationToken);
        // While HomePort follows SHIP, only that SHIP signs anyone in. A link to another one stays, unused.
        var ship = await ShipMode.AddressAsync(db, cancellationToken) is { } address ? (Issuer: address, Providers: await ShipMode.ProviderIdsAsync(db, cancellationToken)) : default;
        var following = await ShipMode.IsOnAsync(db, cancellationToken);
        return [.. links.Where(l => ExternalLoginKinds.IsSso(l.Provider))
            .Select(l => new LinkedSignIn(l.Provider, OidcPresets.Find(l.Provider) is { } preset ? preset.NameFor(config.GetProvider(preset.Id)) : l.Provider, l.Linked,
                config.IsUsable(l.Provider) && (!following || (l.Issuer == ship.Issuer && ship.Providers.Contains(l.Provider)))))
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Those to name after a password change or reset, since they still get in. One whose provider is off counts too, because
    /// it's back once that's turned on. While HomePort follows SHIP, only that SHIP gets anybody in.
    /// </summary>
    public static async Task<List<LinkedSignIn>> AfterPasswordAsync(HomePortDb db, SettingsStore settings, int userId, CancellationToken cancellationToken)
    {
        var following = await ShipMode.IsOnAsync(db, cancellationToken);
        return [.. (await OfAsync(db, settings, userId, cancellationToken)).Where(l => l.Usable || !following)];
    }

    /// <summary>"Keycloak", "Google and Keycloak", "Entra, Google and Keycloak".</summary>
    public static string Names(IReadOnlyList<LinkedSignIn> links) =>
        links.Count < 2 ? string.Concat(links.Select(l => l.Name)) : $"{string.Join(", ", links.SkipLast(1).Select(l => l.Name))} and {links[^1].Name}";

    /// <summary>
    /// Once the current transaction commits, emails the account's owner that a sign-in was linked: by them, by whoever
    /// holds their session, or by itself on a first sign-in.
    /// </summary>
    public static void Announce(HomePortDb db, MailOutbox outbox, User user, string providerName)
    {
        var addresses = MailAddresses.Of(user);
        if (addresses.Count == 0)
        {
            return;
        }

        var username = user.Username;
        db.OnCommit(() => outbox.TryQueue((services, ct) => AccountMail.SendAsync(
            services, addresses, to => SelfServiceEmails.SignInLinked(to, username, providerName), (_, _, _) => Task.CompletedTask, ct)));
    }

    /// <summary>Ends the account's sessions that were signed in with <paramref name="providerId"/>; how many.</summary>
    public static async Task<int> EndSessionsAsync(HomePortDb db, int userId, string providerId, CancellationToken cancellationToken)
    {
        var method = OidcSessionInfo.MethodFor(providerId);
        var ended = await db.Sessions.Where(s => s.UserId == userId && s.Method == method && !s.Revoked)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
        return ended;
    }
}
