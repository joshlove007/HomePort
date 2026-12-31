using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// An account's four identity attributes (display name, short user name = <see cref="User.Username"/>, principal name,
/// primary and other email addresses): which ones a directory or single sign-on provider manages, how a typed sign-in
/// name finds an account, and whether a value already belongs to another account.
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

    /// <summary>
    /// The account a password sign-in means by <paramref name="name"/> (already normalised): the one with that user
    /// name, else the only one with it as user name, principal name or primary email under <see cref="Key"/>.
    /// Several such accounts mean none, so the sign-in fails like an unknown name. Other email addresses are only where
    /// mail is delivered, never a sign-in name.
    /// </summary>
    public static async Task<User?> FindForSignInAsync(HomePortDb db, string name, CancellationToken cancellationToken)
    {
        if (name.Length == 0)
        {
            return null;
        }

        // The user name column is unique (ignoring ASCII case), so this finds at most one account.
        if (await db.Users.FirstOrDefaultAsync(u => u.Username == name, cancellationToken) is { } byName)
        {
            return byName;
        }

        var ids = await HoldersAsync(db, name, 2, cancellationToken);
        if (ids.Count > 1)
        {
            // Accounts can have names or addresses that only differ in how an accent is written (é as one character, or
            // e and an accent; see WrittenDifferentlyAsync): the one written like this then.
            var written = UserIdentifier.AsWritten(name);
            var named = await NamesAsync(db, Key(name), cancellationToken);
            ids = [.. named.Where(account => account.Names.Any(other => UserIdentifier.AsWritten(other) == written)).Select(account => account.Id)];
        }

        return ids.Count == 1 ? await db.Users.FirstOrDefaultAsync(u => u.Id == ids[0], cancellationToken) : null;
    }

    /// <summary>
    /// The id of another account (not <paramref name="exceptUserId"/>) that already has <paramref name="value"/> as its
    /// user name, principal name or primary email, compared under <see cref="Key"/>, or null. Other email addresses
    /// don't count: any number of accounts may list one, and they never keep it from anyone.
    /// </summary>
    public static async Task<int?> TakenByAsync(HomePortDb db, string value, int exceptUserId, CancellationToken cancellationToken)
    {
        var key = Key(value);
        return await db.UserIdentifiers.AsNoTracking()
            .Where(row => row.Key == key && row.Kind != UserIdentifier.OtherEmailKind && row.UserId != exceptUserId)
            .OrderBy(row => row.UserId)
            .Select(row => (int?)row.UserId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The ids (lowest first, at most <paramref name="max"/>) of every account with <paramref name="value"/> as its user
    /// name, principal name or primary email, compared under <see cref="Key"/>. Imports can repeat a value, so there may
    /// be several.
    /// </summary>
    public static async Task<List<int>> HoldersAsync(HomePortDb db, string value, int max, CancellationToken cancellationToken)
    {
        var key = Key(value);
        return await db.UserIdentifiers.AsNoTracking()
            .Where(row => row.Key == key && row.Kind != UserIdentifier.OtherEmailKind)
            .Select(row => row.UserId)
            .Distinct()
            .OrderBy(id => id)
            .Take(max)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The accounts that share a name or address with another one under <see cref="Key"/> but don't write it the same way,
    /// a set for each. Accounts from an earlier version can, and imported ones, whose addresses an import doesn't compare
    /// with each other.
    /// </summary>
    public static async Task<List<List<(int Id, string Username)>>> WrittenDifferentlyAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var shared = db.UserIdentifiers.AsNoTracking().Where(row => row.Kind != UserIdentifier.OtherEmailKind)
            .GroupBy(row => row.Key).Where(rows => rows.Select(row => row.UserId).Distinct().Count() > 1).Select(rows => rows.Key);
        var found = new List<List<(int Id, string Username)>>();
        foreach (var key in await shared.OrderBy(key => key).ToListAsync(cancellationToken))
        {
            var named = await NamesAsync(db, key, cancellationToken);
            if (named.SelectMany(account => account.Names.Where(name => Key(name) == key)).Select(UserIdentifier.AsWritten).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                var users = named.Select(account => (account.Id, account.Names[0])).ToList();
                if (!found.Any(set => set.SequenceEqual(users)))
                {
                    found.Add(users);
                }
            }
        }

        return found;
    }

    /// <summary>The user name of every account with <paramref name="key"/>, then their principal name and primary email if they have them; lowest id first.</summary>
    private static async Task<List<(int Id, List<string> Names)>> NamesAsync(HomePortDb db, string key, CancellationToken cancellationToken) =>
        [.. (await db.Users.AsNoTracking()
            .Where(u => db.UserIdentifiers.Any(row => row.UserId == u.Id && row.Key == key && row.Kind != UserIdentifier.OtherEmailKind))
            .OrderBy(u => u.Id).Select(u => new { u.Id, u.Username, u.PrincipalName, u.Email }).ToListAsync(cancellationToken))
            .Select(u => (u.Id, new[] { u.Username, u.PrincipalName, u.Email }.OfType<string>().ToList()))];

    /// <summary>
    /// The ids (lowest first, at most <paramref name="max"/>, none of <paramref name="except"/>) of accounts that list
    /// <paramref name="value"/> as an other email address. Only for finding whom to email, never for signing in or linking.
    /// </summary>
    public static async Task<List<int>> ListingAsync(HomePortDb db, string value, IReadOnlyCollection<int> except, int max, CancellationToken cancellationToken)
    {
        var key = Key(value);
        return await db.UserIdentifiers.AsNoTracking()
            .Where(row => row.Key == key && row.Kind == UserIdentifier.OtherEmailKind && !except.Contains(row.UserId))
            .Select(row => row.UserId)
            .Distinct()
            .OrderBy(id => id)
            .Take(max)
            .ToListAsync(cancellationToken);
    }

    /// <summary>How identifiers compare (<see cref="UserIdentifier.KeyOf"/>): trimmed, Unicode NFC, lower-cased.</summary>
    public static string Key(string value) => UserIdentifier.KeyOf(value);
}
