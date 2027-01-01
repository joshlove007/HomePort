using System.Globalization;
using HomePort.Data;
using HomePort.Web.Users.Identity;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Works out what following SHIP would do to HomePort's accounts, from a snapshot, the level links and the accounts as
/// they are. The objectGUID always decides who somebody is, whatever SHIP's address; a user name only ever ties an
/// account that has no SHIP id yet. Losing access or a level wins over any conflict, except when a doubtful user name is
/// all that ties an account to a person: that never takes access from what may be somebody else's account.
/// </summary>
internal static class ShipPlanner
{
    public static ShipPlan Plan(ShipSnapshot snapshot, IReadOnlyList<ShipLevelLink> links, IReadOnlyList<ShipPlanAccount> accounts)
    {
        var levels = new List<ShipLevelState>();
        var levelOf = new Dictionary<Guid, int>();
        // Best level last, so it wins.
        foreach (var link in links.OrderByDescending(l => l.GroupId))
        {
            var (state, members) = Resolve(snapshot, link);
            levels.Add(state);
            foreach (var member in members)
            {
                levelOf[member] = link.GroupId;
            }
        }

        levels.Reverse();
        var directory = new Accounts(accounts, snapshot);
        var sameName = snapshot.People.Values.Where(p => !p.Removed).GroupBy(p => AccountLookup.Key(p.Username)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var rows = new List<ShipPlanRow>();
        var handled = new HashSet<int>();
        foreach (var person in snapshot.People.Values.OrderBy(p => p.Username, StringComparer.OrdinalIgnoreCase))
        {
            // Somebody SHIP removed only counts for the account that's theirs. Their name may be somebody else's by now.
            if (person.Removed && !directory.Knows(person.Id))
            {
                continue;
            }

            var target = Target(person);
            var nameUsedTwice = sameName.Contains(AccountLookup.Key(person.Username));
            var match = directory.Match(person, nameUsedTwice);
            if (match is { ById: true, Problem: { } unclear })
            {
                rows.AddRange(match.Accounts.Where(a => handled.Add(a.Id)).Select(a => Unclear(person, a, directory, Target, unclear, Frozen(Accounts.Ids(a)))));
                continue;
            }

            handled.UnionWith(match.Accounts.Select(a => a.Id));
            if (match.Problem is { } problem)
            {
                // Somebody without access whose name happens to be taken is nothing to sort out.
                if (target is not null || match.Accounts.Any(a => !a.Disabled))
                {
                    var one = match.Accounts.Count == 1 ? match.Accounts[0] : null;
                    rows.Add(new ShipPlanRow(ShipOutcome.Conflict, person.Username, one?.Id, person.Id, Level(one), Level(one)) { ByName = true, DisplayName = person.DisplayName, Detail = problem });
                }
            }
            else if (match.Accounts.Count == 0)
            {
                rows.AddRange(NewPerson(person, target, Frozen([person.Id]), directory));
            }
            else
            {
                rows.Add(Known(person, match, target, Frozen([.. Accounts.Ids(match.Accounts[0]).Append(person.Id)])));
            }
        }

        // The levels a person could seem to lose only because SHIP didn't list a group they were in.
        int[] Frozen(IReadOnlyCollection<Guid> ids) => [.. levels.Where(l => l.FrozenFor(ids)).Select(l => l.GroupId)];

        int? Target(ShipPerson person) => person.Enabled && levelOf.TryGetValue(person.Id, out var level) ? level : null;

        foreach (var account in accounts.Where(a => !a.Disabled && !a.IsLocal && !handled.Contains(a.Id)).OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase))
        {
            var row = new ShipPlanRow(ShipOutcome.LosesAccess, account.Username, account.Id, null, account.GroupId, null) { Detail = "No one in SHIP matches this account. It would be disabled, not deleted." };
            rows.Add(Keep(row, Frozen(Accounts.Ids(account))));
        }

        return Finish(rows, levels, accounts) with { UnknownIds = directory.UnknownIds };
    }

    /// <summary>The link as it stands in <paramref name="snapshot"/>, and everyone in its group, also through groups inside it.</summary>
    public static (ShipLevelState State, HashSet<Guid> People) Resolve(ShipSnapshot snapshot, ShipLevelLink link)
    {
        var people = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        var missing = new Dictionary<Guid, ShipNestedGroup>();
        var nested = new List<ShipNestedGroup>();
        var known = link.Nested.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First());
        var open = new Stack<Guid>([link.ShipGroupId]);
        // Groups can contain each other, so each is visited once.
        while (open.TryPop(out var id))
        {
            if (!seen.Add(id))
            {
                continue;
            }

            if (!snapshot.Groups.TryGetValue(id, out var group))
            {
                if (id != link.ShipGroupId)
                {
                    missing[id] = known.GetValueOrDefault(id) ?? new ShipNestedGroup { Id = id };
                }

                continue;
            }

            if (id != link.ShipGroupId)
            {
                nested.Add(new ShipNestedGroup { Id = id, Name = group.Name });
            }

            people.UnionWith(group.Members);
            foreach (var inside in group.MemberGroups)
            {
                open.Push(inside);
            }
        }

        // SHIP leaves a group it stops listing out of its parent as well, so only what was saved tells. A group that's
        // still listed but no longer inside was taken out on purpose, and so was one SHIP says is gone.
        foreach (var gone in known.Values.Where(n => !snapshot.Groups.ContainsKey(n.Id) && snapshot.Missing.GetValueOrDefault(n.Id) is not { TakenOut: true }))
        {
            missing.TryAdd(gone.Id, gone);
        }

        var found = snapshot.Groups.GetValueOrDefault(link.ShipGroupId);
        return (new ShipLevelState(link.GroupId, link.ShipGroupId, found?.Name ?? link.Name, found is null, [.. missing.Values],
            people.Count(id => snapshot.People[id].Enabled), nested)
        {
            Everyone = snapshot.People.Values.Count(p => p.Enabled),
            HadItThroughMissing = Behind(snapshot, found is null ? [link.ShipGroupId] : missing.Keys),
        }, people);
    }

    /// <summary>Everybody who was in these missing groups, also through groups inside them. Null when one of them was never seen from the inside.</summary>
    private static HashSet<Guid>? Behind(ShipSnapshot snapshot, IEnumerable<Guid> missing)
    {
        var people = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        var open = new Stack<Guid>(missing);
        while (open.TryPop(out var id))
        {
            if (!seen.Add(id))
            {
                continue;
            }

            if ((snapshot.Missing.GetValueOrDefault(id)?.Group ?? snapshot.Groups.GetValueOrDefault(id)) is not { } group)
            {
                return null;
            }

            people.UnionWith(group.Members);
            foreach (var inside in group.MemberGroups)
            {
                open.Push(inside);
            }
        }

        return people;
    }

    private static IEnumerable<ShipPlanRow> NewPerson(ShipPerson person, int? target, int[] frozen, Accounts directory)
    {
        if (!person.Enabled)
        {
            yield break;
        }

        var hint = directory.SameEmail(person) is { Count: > 0 } same
            ? $"Has the same email address as {string.Join(", ", same.Select(a => $"\"{a.Username}\""))}. If that's the same person, link that account to SHIP first."
            : null;
        yield return target is { } level
            ? new ShipPlanRow(ShipOutcome.NewAccount, person.Username, null, person.Id, null, level)
            {
                Detail = Join(hint, person.Locked ? LockedNote : null),
                DisplayName = person.DisplayName,
                Locked = person.Locked,
                MaybeNotAPerson = string.IsNullOrWhiteSpace(person.Email),
            }
            : new ShipPlanRow(ShipOutcome.NotInLinkedGroup, person.Username, null, person.Id, null, null)
            {
                Detail = frozen.Length > 0 ? "They may be in the missing group." : hint,
            };
    }

    /// <summary>
    /// An account tied by id to more than one person, or one of several accounts tied to the same person. Whoever it is, it
    /// can't have more than the best of the people it's tied to, so what all of them lose is lost. Otherwise it stays as it is.
    /// </summary>
    private static ShipPlanRow Unclear(ShipPerson person, ShipPlanAccount account, Accounts directory, Func<ShipPerson, int?> targetOf, string problem, int[] frozen)
    {
        var people = directory.People(account);
        var row = new ShipPlanRow(ShipOutcome.Conflict, account.Username, account.Id, person.Id, account.GroupId, account.GroupId)
        {
            Ambiguous = true,
            DisplayName = person.DisplayName,
            ShipName = person.Username,
            Detail = problem,
        };
        if (account.Disabled)
        {
            return row with { Outcome = ShipOutcome.StaysDisabled, Before = null, After = null };
        }

        if (people.All(p => !p.Enabled) && !directory.HasUnlistedLink(account))
        {
            return row with { Outcome = ShipOutcome.LosesAccess, After = null, IsShutByShip = people.All(p => !p.OutOfScope), Detail = $"{Gone(people[0])} {problem}" };
        }

        var best = people.Min(targetOf);
        return best is null ? Keep(row with { Outcome = people.All(p => !p.Enabled) ? ShipOutcome.LosesAccess : ShipOutcome.NotInLinkedGroup, After = null, IsShutByShip = people.All(p => p is { Enabled: false, OutOfScope: false }) }, frozen)
            : best > account.GroupId ? Keep(row with { Outcome = ShipOutcome.LevelChange, After = best }, frozen)
            : row;
    }

    private static ShipPlanRow Known(ShipPerson person, ShipMatch match, int? target, int[] frozen)
    {
        var account = match.Accounts[0];
        // A taken name only stops the rename. Whether they have access, and which level, doesn't depend on it.
        var row = new ShipPlanRow(ShipOutcome.NoChange, account.Username, account.Id, person.Id, account.GroupId, target)
        {
            ByName = !match.ById,
            NameTaken = match.NameTaken is not null,
            Locked = person.Locked || account.Locked,
            DisplayName = person.DisplayName,
            ShipName = person.Username,
            IsOldAccount = !match.ById && (account.BlockedByShip || (account.WasUnmatched && !account.Disabled) || (account.AsksBack && target is not null)),
            IsBlockedNow = account.AsksBack && target is not null,
            Compare = Compare(account, person),
        };
        row = row with
        {
            IsNobodys = !match.ById && account.Disabled && !row.IsOldAccount,
            OnlyPutBack = account.OnlyPutBack && match.ById && row.IsBlockedNow,
        };
        var rename = match.NameTaken ?? (account.Username == person.Username ? null : $"The user name becomes \"{person.Username}\". Apps that know people by user name may see a new person.");
        var moved = match.ById && !account.ShipIds.Contains(person.Id) && account.DirectoryId != person.Id && account.FollowedAs != person.Id ? "SHIP's address has changed since they last signed in with it. Their id is the same." : null;
        var noEmail = !string.IsNullOrWhiteSpace(account.Email) && string.IsNullOrWhiteSpace(person.Email)
            ? $"SHIP has no email address for them, so {account.Email} goes away here."
            : null;
        var note = Join(Join(Join(rename, moved), noEmail), person.Locked ? LockedNote : account.Locked ? LockedHereNote : null);
        if (row.IsOldAccount)
        {
            note = Join(OldAccount, note);
        }
        else if (row.IsBlockedNow)
        {
            note = Join(row.OnlyPutBack ? "Blocked only by \"Put back as before\". It stays that way unless you tick it." : "Blocked in HomePort now. It stays that way unless you tick it.", note);
        }

        if (account.Disabled)
        {
            row = row with { BlockedLevel = account.GroupId };
            return (account.BlockedByShip || account.AsksBack) && target is not null
                ? row with { Outcome = ShipOutcome.GetsAccessBack, Before = null, Detail = note }
                : row with
                {
                    Outcome = ShipOutcome.StaysDisabled,
                    Before = null,
                    After = null,
                    Detail = account.BlockedByShip ? Join("SHIP gives them no access.", row.IsOldAccount ? OldAccount : null) : "Disabled in HomePort, and it stays that way.",
                };
        }

        // Disabled is SHIP's own word about this person, so a missing group doesn't matter.
        if (!person.Enabled)
        {
            return row with { Outcome = ShipOutcome.LosesAccess, After = null, IsShutByShip = !person.OutOfScope, Detail = Join(Join(Gone(person), row.IsOldAccount ? OldAccount : null), Join(match.NameTaken, moved)) };
        }

        return target is null ? Keep(row with { Outcome = ShipOutcome.NotInLinkedGroup, Detail = note }, frozen)
            : target > account.GroupId ? Keep(row with { Outcome = ShipOutcome.LevelChange, Detail = note }, frozen)
            : row with { Outcome = target != account.GroupId ? ShipOutcome.LevelChange : row.NameTaken ? ShipOutcome.Conflict : ShipOutcome.NoChange, Detail = note };
    }

    /// <summary>
    /// A loss, unless a frozen level could have prevented it: SHIP didn't list a group, so nobody can say they aren't in
    /// it. They keep what they have, as far as that level could give it.
    /// </summary>
    private static ShipPlanRow Keep(ShipPlanRow row, int[] frozen)
    {
        var better = frozen.Where(level => row.After is null || level < row.After).ToList();
        return better.Count == 0
            ? row
            : row with { Outcome = ShipOutcome.CantTell, After = Math.Max(better.Min(), row.Before!.Value), Detail = Join("Can't tell while a group is missing from SHIP's answer. Fix that first.", row.NameTaken || row.Ambiguous ? row.Detail : null) };
    }

    private static ShipPlan Finish(List<ShipPlanRow> rows, List<ShipLevelState> levels, IReadOnlyList<ShipPlanAccount> accounts)
    {
        var after = rows.Where(r => r.AccountId is not null).GroupBy(r => r.AccountId!.Value).ToDictionary(g => g.Key, g => g.First());
        var stopped = new List<(string, string)>();
        var passwords = new List<string>();
        foreach (var account in accounts.Where(a => !a.Disabled && !a.IsLocal).OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase))
        {
            var row = after.GetValueOrDefault(account.Id);
            // A token works only while its owner is an active Admin.
            if (account.GroupId == GroupLevels.Admin && row is not null && row.After != GroupLevels.Admin)
            {
                stopped.AddRange(account.Tokens.Select(token => (token, account.Username)));
            }

            if (account.HasOwnPassword && row is { After: not null } && (row.Outcome != ShipOutcome.Conflict || row.NameTaken))
            {
                passwords.Add(account.Username);
            }
        }

        return new ShipPlan(rows, levels, stopped, passwords, rows.Any(r =>
            r is { ShipId: not null, After: GroupLevels.Admin } && (r.Outcome is not (ShipOutcome.Conflict or ShipOutcome.CantTell) || r is { Outcome: ShipOutcome.Conflict, NameTaken: true })));
    }

    private static readonly string TooLong = $"The user name is longer than the {IdentityValues.UsernameLimit} characters HomePort allows. Shorten it in SHIP.";

    private static string Compare(ShipPlanAccount account, ShipPerson person)
    {
        var last = account.LastSignIn is { } at ? $"last signed in on {at.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}" : "never signed in";
        return $"The account in HomePort: {Email(account.Email)}, {last}. The person in SHIP: {(string.IsNullOrWhiteSpace(person.DisplayName) || person.DisplayName == person.Username ? person.Username : $"{person.DisplayName} ({person.Username})")}, {Email(person.Email)}.";

        static string Email(string? value) => string.IsNullOrWhiteSpace(value) ? "no email address" : value.Trim();
    }

    private const string LockedHereNote = "Locked in HomePort: they can't sign in until an Admin unlocks the account.";

    private const string OldAccount = "Nobody in SHIP had this account before, and only its user name says it's theirs. Nobody gets in with it until an Admin ticks it. If it was somebody else's, delete it, and they get a new one.";

    private static string Gone(ShipPerson person) => person.OutOfScope ? "SHIP no longer shares them with HomePort." : person.Removed ? "Removed in SHIP." : "Disabled in SHIP.";

    private const string LockedNote = "Locked in SHIP: they can't sign in until that ends.";

    private static int? Level(ShipPlanAccount? account) => account is null or { Disabled: true } ? null : account.GroupId;

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first} {second}";

    /// <summary>Who a SHIP person is. <paramref name="Problem"/>: why HomePort can't say. <paramref name="NameTaken"/>: it can, but they can't have their new user name.</summary>
    private sealed record ShipMatch(IReadOnlyList<ShipPlanAccount> Accounts, bool ById, string? Problem = null, string? NameTaken = null);

    /// <summary>Finds the account a SHIP person is, or why HomePort can't say.</summary>
    private sealed class Accounts
    {
        private readonly ILookup<Guid, ShipPlanAccount> _byShipId;
        private readonly ILookup<string, ShipPlanAccount> _byAnyName;
        private readonly ILookup<string, ShipPlanAccount> _byEmail;

        private readonly ShipSnapshot _snapshot;

        public Accounts(IReadOnlyList<ShipPlanAccount> accounts, ShipSnapshot snapshot)
        {
            _snapshot = snapshot;
            _byShipId = accounts.Where(a => !a.IsLocal).SelectMany(a => AllIds(a).Select(id => (id, a))).ToLookup(x => x.id, x => x.a);
            UnknownIds = _byShipId.Any(known => snapshot.People.ContainsKey(known.Key)) ? 0 : accounts.Count(a => !a.Disabled && AllIds(a).Any());
            _byAnyName = accounts
                .SelectMany(a => new[] { a.Username, a.PrincipalName, a.Email }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => AccountLookup.Key(n!)).Distinct().Select(key => (key, a)))
                .ToLookup(x => x.key, x => x.a, StringComparer.Ordinal);
            _byEmail = accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToLookup(a => AccountLookup.Key(a.Email!), StringComparer.Ordinal);
        }

        public int UnknownIds { get; }

        public bool Knows(Guid shipId) => _byShipId.Contains(shipId);

        /// <summary>
        /// Everybody in SHIP's answer this account is tied to by an id. An id nobody has there says nothing, once another
        /// one is found: it's from an old address, or from a directory SHIP doesn't read.
        /// </summary>
        public IReadOnlyList<ShipPerson> People(ShipPlanAccount account) =>
            [.. AllIds(account).Where(_snapshot.People.ContainsKey).Select(id => _snapshot.People[id]).OrderBy(p => p.Username, StringComparer.OrdinalIgnoreCase)];

        /// <summary>Whether it signs in at today's SHIP as somebody who isn't in the answer. Unlike the other ids, that one was SHIP's own.</summary>
        public bool HasUnlistedLink(ShipPlanAccount account) => !account.ShipIds.All(_snapshot.People.ContainsKey);

        /// <summary>Every SHIP id the account is tied to, whether SHIP lists that person or not.</summary>
        public static IReadOnlyCollection<Guid> Ids(ShipPlanAccount account) => [.. AllIds(account)];

        private static IEnumerable<Guid> AllIds(ShipPlanAccount account) =>
            account.ShipIds.Concat(account.OldShipIds).Concat(account.DirectoryId is { } id ? [id] : []).Distinct();

        public IReadOnlyList<ShipPlanAccount> SameEmail(ShipPerson person) =>
            string.IsNullOrWhiteSpace(person.Email) ? [] : [.. _byEmail[AccountLookup.Key(person.Email)].Take(3)];

        public ShipMatch Match(ShipPerson person, bool nameUsedTwice)
        {
            var key = AccountLookup.Key(person.Username);
            var known = _byShipId[person.Id].ToList();
            if (known.Count > 1)
            {
                return new(known, true, $"Tied to more than one HomePort account: {string.Join(", ", known.Select(a => $"\"{a.Username}\""))}. Unlink SHIP from the wrong one.");
            }

            if (known.Count == 1)
            {
                var account = known[0];
                return People(account) is { Count: > 1 } people
                    ? new(known, true, $"\"{account.Username}\" is tied to different people in SHIP: {string.Join(", ", people.Select(p => $"\"{p.Username}\""))}. Unlink SHIP from it and let them sign in again.")
                    : HasUnlistedLink(account)
                    ? new(known, true, $"\"{account.Username}\" is \"{person.Username}\" by one id, but it also signs in as somebody SHIP doesn't list. Unlink SHIP from it and let them sign in again.")
                    : person.Username.Length > IdentityValues.UsernameLimit ? new(known, true, NameTaken: $"{TooLong} They keep the old one until then.")
                    : AccountLookup.Key(account.Username) != key && (nameUsedTwice || _byAnyName[key].Any(a => a.Id != account.Id))
                        ? new(known, true, NameTaken: $"Their new user name \"{person.Username}\" already belongs to somebody else in HomePort, so they keep the old one. Change one of the two.")
                        : new(known, true);
            }

            // Never shortened: two long names could end up the same.
            if (person.Username.Length > IdentityValues.UsernameLimit)
            {
                return new([], false, TooLong);
            }

            // From here only the user name could tie them to an account.
            var named = _byAnyName[key].ToList();
            if (named.Count == 0)
            {
                return new([], false, nameUsedTwice ? "Two people in SHIP have this user name." : null);
            }

            var same = named.FirstOrDefault(a => AccountLookup.Key(a.Username) == key);
            var problem =
                nameUsedTwice ? "Two people in SHIP have this user name."
                : named.Any(a => a.IsLocal) ? "This is the name of HomePort's Local account, which nobody in SHIP may take. Rename one of the two."
                : same is null ? $"The user name is already the email or sign-in name of \"{named[0].Username}\"."
                : named.Count > 1 ? "More than one HomePort account uses this name."
                : AllIds(same).Any() ? "The account with this user name is tied to a different person's SHIP id. SHIP may have given the name to somebody new, who must not get the old account."
                : !same.NameTrusted ? "HomePort can't be sure this account is theirs, because nobody vouched for its user name. Check who it is, then link it to SHIP."
                : null;
            // An account that already belongs to another person isn't this one's to report on.
            return new(same is null || same.IsLocal || AllIds(same).Any() ? [] : [same], false, problem);
        }
    }
}
