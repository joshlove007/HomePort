using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Which HomePort account belongs to which person in SHIP, by the same ids <see cref="ShipPlanner"/> goes by: a link SHIP
/// made (also at an old address: the id is the directory's, not the address's), the directory id, and what following SHIP
/// saved. Never a name. The one answer to "can this person get in": signing in, linking by hand, the commands and the
/// pages all ask here.
/// </summary>
internal sealed class ShipTies
{
    public const string SeveralAccounts = "More than one HomePort account is tied to you in SHIP. Ask an admin to sort that out.";

    public const string SomebodyElse = "Your HomePort account is also tied to somebody else in SHIP. Ask an admin to sort that out.";

    private readonly Dictionary<int, Account> _accounts;
    private readonly HashSet<Guid> _listed;
    private readonly HashSet<Guid> _allowed;
    private readonly Dictionary<Guid, string> _out;
    private readonly ILookup<Guid, int> _byPerson;

    private ShipTies(Dictionary<int, Account> accounts, HashSet<Guid> listed, HashSet<Guid> allowed, Dictionary<Guid, string> shutOut)
    {
        (_accounts, _listed, _allowed, _out) = (accounts, listed, allowed, shutOut);
        _byPerson = accounts.Where(a => !a.Value.IsLocal)
            .SelectMany(a => a.Value.Ties.Select(t => t.Person).OfType<Guid>().Distinct().Select(person => (Person: person, UserId: a.Key)))
            .ToLookup(t => t.Person, t => t.UserId);
    }

    /// <param name="now">When it was read just before.</param>
    public static async Task<ShipTies> LoadAsync(HomePortDb db, CancellationToken cancellationToken, ShipNow? now = null)
    {
        now ??= await ShipMode.NowAsync(db, cancellationToken);
        var issuer = now.Address;
        var providers = now.Providers.Append(OidcPresets.Ship).Distinct().ToList();
        var links = (await db.ExternalLogins.AsNoTracking().Where(l => l.Issuer == issuer || providers.Contains(l.Provider)).ToListAsync(cancellationToken)).ToLookup(l => l.UserId);
        var followed = await db.ShipAccounts.AsNoTracking().Where(a => a.ShipId != null).ToDictionaryAsync(a => a.UserId, a => a.ShipId, cancellationToken);
        var people = await db.ShipPeople.AsNoTracking().Select(p => new { p.Id, p.Enabled, p.RemovedReason }).ToListAsync(cancellationToken);
        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username, u.IsLocalAccount, u.DirectoryObjectId }).ToListAsync(cancellationToken);
        return new ShipTies(
            users.ToDictionary(u => u.Id, u => new Account(u.Username, u.IsLocalAccount,
            [
                .. links[u.Id].Select(l => new Tie(Guid.TryParse(l.Subject, out var person) ? person : null, l.Id, l.Issuer == issuer, false)),
                .. new[] { u.DirectoryObjectId }.OfType<Guid>().Select(person => new Tie(person, null, false, true)),
                .. new[] { followed.GetValueOrDefault(u.Id) }.OfType<Guid>().Select(person => new Tie(person, null, false, false)),
            ])),
            [.. people.Where(p => p.RemovedReason != ShipReasons.Missing).Select(p => p.Id)],
            [.. people.Where(p => p.RemovedReason is null && p.Enabled).Select(p => p.Id)],
            people.Where(p => p.RemovedReason is not null || !p.Enabled).ToDictionary(p => p.Id, p => p.RemovedReason ?? ShipReasons.Disabled));
    }

    /// <summary>How it would be without some of an account's links, and without its directory id.</summary>
    public ShipTies Without(int userId, IReadOnlyCollection<int> linkIds, bool directoryId)
    {
        if (!_accounts.TryGetValue(userId, out var account))
        {
            return this;
        }

        var left = account.Ties.Where(t => !(t.LinkId is { } link && linkIds.Contains(link)) && !(t.IsDirectoryId && directoryId)).ToList();
        return new ShipTies(new(_accounts) { [userId] = account with { Ties = left } }, _listed, _allowed, _out);
    }

    /// <summary>
    /// The one account of this person, or none, or why it isn't clear whose account it is: neither of two people may get
    /// into what could be the other's.
    /// </summary>
    public (int? UserId, string? Problem) AccountOf(Guid person)
    {
        var users = _byPerson[person].ToList();
        return users.Count == 0 ? (null, null)
            : users.Count > 1 ? (null, SeveralAccounts)
            : IsSomebodyElse(users[0], person) ? (null, SomebodyElse)
            : (users[0], null);
    }

    /// <summary>Whether SHIP lets somebody in whose account this is.</summary>
    public bool CanSignIn(int userId) =>
        _accounts.TryGetValue(userId, out var account) &&
        account.Ties.Select(t => t.Person).OfType<Guid>().Any(person => _allowed.Contains(person) && AccountOf(person).UserId == userId);

    /// <summary>
    /// Why SHIP itself keeps the account's person out (<see cref="ShipReasons"/>), by what it last said: disabled, deleted or
    /// not listed any more. Null when it doesn't, also for an account SHIP never knew, or when one of several people still gets in.
    /// </summary>
    public string? OutReason(int userId)
    {
        if (!_accounts.TryGetValue(userId, out var account) || account.IsLocal)
        {
            return null;
        }

        var people = account.Ties.Select(t => t.Person).OfType<Guid>().ToList();
        return people.Any(_allowed.Contains) ? null : people.Select(person => _out.GetValueOrDefault(person)).FirstOrDefault(reason => reason is not null);
    }

    /// <summary>
    /// Why this person's SHIP sign-in can't be linked to the account, or null. For Admins: it names the accounts.
    /// </summary>
    public string? CheckLink(Guid person, int userId)
    {
        var others = _byPerson[person].Where(id => id != userId).Select(id => $"{Printable(_accounts[id].Username)} (id {id.ToString(System.Globalization.CultureInfo.InvariantCulture)})").ToList();
        return others.Count > 0 ? $"That person in SHIP already belongs to {string.Join(" and ", others)}. With a second account neither would let them in."
            : IsSomebodyElse(userId, person) ? "That account is tied to somebody else in SHIP. With a second person neither could sign in to it."
            : null;
    }

    // An id nobody in SHIP has says nothing (an old address, another directory), except in a link SHIP made at today's address.
    private bool IsSomebodyElse(int userId, Guid person) =>
        _accounts.TryGetValue(userId, out var account) &&
        account.Ties.Any(t => t.Person != person && (t.IsToday || (t.Person is { } other && _listed.Contains(other))));

    private static string Printable(string value) => new([.. value.Select(c => char.IsControl(c) ? '?' : c)]);

    private sealed record Account(string Username, bool IsLocal, IReadOnlyList<Tie> Ties);

    private sealed record Tie(Guid? Person, int? LinkId, bool IsToday, bool IsDirectoryId);
}
