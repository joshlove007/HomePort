using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// An account's four identity attributes (display name, short user name = <see cref="User.Username"/>, principal name,
/// primary and other email addresses): which ones a directory or single sign-on provider manages. How a typed sign-in name
/// finds an account, and whether a value already belongs to another one, is <see cref="AccountLookup"/>.
/// </summary>
/// <remarks>
/// A field is managed when the account is linked to a source (the directory under the directory configured now, or a
/// single sign-on provider that is on) whose mapping reads that field. Managed fields are read-only in HomePort, for the
/// account's owner and for admins alike; the source is the truth, so a value it no longer has is cleared at the next
/// sign-in or refresh. Fields no source manages stay editable and syncing never touches them. The short user name is
/// managed but never renamed by a sync: it's what the account's directory link, Organizr-compatible cookies, forward
/// auth and app sign-ins match on.
/// </remarks>
internal static class UserIdentity
{
    /// <summary>
    /// Which fields of an account with <paramref name="links"/> are managed, and by which source: the first that maps the
    /// field and vouches for it through the account's link (a provider that doesn't vouch for names, or an Entra guest,
    /// only ever manages the display name).
    /// </summary>
    public static IReadOnlyDictionary<IdentityField, ManagedField> ManagedFields(IEnumerable<ExternalLogin> links, IdentitySources sources)
    {
        var all = links.ToList();
        var managed = new Dictionary<IdentityField, ManagedField>();
        foreach (var field in Enum.GetValues<IdentityField>())
        {
            if (sources.All.FirstOrDefault(source => source.Maps(field) && all.Any(link => source.Links(link) && source.Vouches(field, link))) is { } source)
            {
                managed[field] = new ManagedField(field, source.Key, source.Label);
            }
        }

        return managed;
    }

    /// <summary><see cref="ManagedFields(IEnumerable{ExternalLogin}, IdentitySources)"/> for the account <paramref name="userId"/>, read now.</summary>
    public static async Task<IReadOnlyDictionary<IdentityField, ManagedField>> ManagedFieldsAsync(HomePortDb db, int userId, CancellationToken cancellationToken)
    {
        // While HomePort follows SHIP, these three are SHIP's and nothing else is synced, linked or not.
        if (await ShipMode.IsOnAsync(db, cancellationToken) && !await db.Users.AnyAsync(u => u.Id == userId && u.IsLocalAccount, cancellationToken))
        {
            return new[] { IdentityField.DisplayName, IdentityField.Username, IdentityField.Email }
                .ToDictionary(field => field, field => new ManagedField(field, ShipMode.SourceKey, ShipMode.Label));
        }

        var links = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == userId).ToListAsync(cancellationToken);
        if (links.Count == 0)
        {
            return new Dictionary<IdentityField, ManagedField>();
        }

        var sources = await IdentitySources.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        return ManagedFields(links, sources);
    }

    /// <summary>
    /// The refusal for changing a managed field of account <paramref name="userId"/>, or null when it may change. Every
    /// save path for usernames and emails calls this (through <see cref="UserRules"/>), whoever the caller is.
    /// </summary>
    public static async Task<AdminError?> CheckEditableAsync(HomePortDb db, int userId, IdentityField field, CancellationToken cancellationToken) =>
        userId > 0 && (await ManagedFieldsAsync(db, userId, cancellationToken)).TryGetValue(field, out var managed)
            ? ReadOnly(managed)
            : null;

    public static AdminError ReadOnly(ManagedField managed) =>
        new(StatusCodes.Status409Conflict, $"{Describe(managed.Field)} comes from {managed.SourceLabel} and can't be changed in HomePort. Change it in {managed.SourceLabel}.");

    /// <summary>How pages and messages name a field.</summary>
    public static string Describe(IdentityField field) => field switch
    {
        IdentityField.DisplayName => "Display name",
        IdentityField.Username => "User name",
        IdentityField.PrincipalName => "Long sign-in name",
        IdentityField.Email => "Email",
        _ => "Other email addresses",
    };
}
