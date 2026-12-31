using HomePort.Data;
using HomePort.Web.Users.Identity;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Works out what following SHIP would do to HomePort's accounts, from a snapshot, the level links and the accounts as
/// they are. The objectGUID always decides who somebody is, whatever SHIP's address; a user name only ever ties an
/// account that has no SHIP id yet. Disabled in SHIP wins over any trouble with a name.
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
        int[] frozen = [.. levels.Where(l => l.Frozen).Select(l => l.GroupId)];
        var directory = new Accounts(accounts, snapshot);
        var sameName = snapshot.People.Values.GroupBy(p => UserIdentity.Key(p.Username)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var rows = new List<ShipPlanRow>();
        var handled = new HashSet<int>();
        var ended = new HashSet<int>();
        foreach (var person in snapshot.People.Values.OrderBy(p => p.Username, StringComparer.OrdinalIgnoreCase))
        {
            int? target = person.Enabled && levelOf.TryGetValue(person.Id, out var level) ? level : null;
            var nameUsedTwice = sameName.Contains(UserIdentity.Key(person.Username));
            var match = directory.Match(person, nameUsedTwice);
            handled.UnionWith(match.Accounts.Select(a => a.Id));
            if (match.Problem is { } problem)
            {
                // Whoever the account turns out to be, it ends: by id it's only tied to disabled people, and by name it's
                // either this disabled person or nobody.
                List<ShipPlanAccount> active = [.. match.Accounts.Where(a => !a.Disabled)];
                List<ShipPlanAccount> ending = person.Enabled ? [] : [.. active.Where(a => match.ById ? directory.OnlyDisabledPeople(a) : !nameUsedTwice)];
                foreach (var account in ending.Where(a => ended.Add(a.Id)))
                {
                    var row = new ShipPlanRow(ShipOutcome.LosesAccess, account.Username, account.Id, person.Id, account.GroupId, null)
                    {
                        ByName = !match.ById,
                        Detail = $"Disabled in SHIP. {problem}",
                    };
                    rows.Add(match.ById ? row : Keep(row, frozen));
                }

                if (active.Count > 0 && ending.Count == active.Count)
                {
                    continue;
                }

                // Somebody without access whose name happens to be taken is nothing to sort out.
                if (match.ById || target is not null || match.Accounts.Any(a => !a.Disabled))
                {
                    var one = match.Accounts.Count == 1 ? match.Accounts[0] : null;
                    rows.Add(new ShipPlanRow(ShipOutcome.Conflict, person.Username, one?.Id, person.Id, Level(one), Level(one)) { Detail = problem });
                }
            }
            else if (match.Accounts.Count == 0)
            {
                rows.AddRange(NewPerson(person, target, frozen, directory));
            }
            else
            {
                rows.Add(Known(person, match, target, frozen));
            }
        }

        foreach (var account in accounts.Where(a => !a.Disabled && !a.IsLocal && !handled.Contains(a.Id)).OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase))
        {
            var row = new ShipPlanRow(ShipOutcome.LosesAccess, account.Username, account.Id, null, account.GroupId, null) { Detail = "No one in SHIP matches this account. It would be disabled, not deleted." };
            rows.Add(Keep(row, frozen));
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
        // still listed but no longer inside was taken out on purpose.
        foreach (var gone in known.Values.Where(n => !snapshot.Groups.ContainsKey(n.Id)))
        {
            missing.TryAdd(gone.Id, gone);
        }

        var found = snapshot.Groups.GetValueOrDefault(link.ShipGroupId);
        return (new ShipLevelState(link.GroupId, link.ShipGroupId, found?.Name ?? link.Name, found is null, [.. missing.Values],
            people.Count(id => snapshot.People[id].Enabled), nested), people);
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
                MaybeNotAPerson = string.IsNullOrWhiteSpace(person.Email),
            }
            : new ShipPlanRow(ShipOutcome.NotInLinkedGroup, person.Username, null, person.Id, null, null)
            {
                Detail = frozen.Length > 0 ? "They may be in the missing group." : hint,
            };
    }

    private static ShipPlanRow Known(ShipPerson person, ShipMatch match, int? target, int[] frozen)
    {
        var account = match.Accounts[0];
        // A taken name only stops the rename. Whether they have access, and which level, doesn't depend on it.
        var row = new ShipPlanRow(ShipOutcome.NoChange, account.Username, account.Id, person.Id, account.GroupId, target) { ByName = !match.ById, NameTaken = match.NameTaken is not null };
        var rename = match.NameTaken ?? (account.Username == person.Username ? null : $"The user name becomes \"{person.Username}\". Apps that know people by user name may see a new person.");
        var moved = match.ById && !account.ShipIds.Contains(person.Id) ? "SHIP's address has changed since they last signed in with it. Their id is the same." : null;
        var note = Join(Join(rename, moved), person.Locked ? LockedNote : null);
        if (account.Disabled)
        {
            return row with { Outcome = ShipOutcome.StaysDisabled, Before = null, After = null, Detail = "Disabled in HomePort, and it stays that way." };
        }

        // Disabled is SHIP's own word about this person, so a missing group doesn't matter.
        if (!person.Enabled)
        {
            return row with { Outcome = ShipOutcome.LosesAccess, After = null, Detail = Join("Disabled in SHIP.", Join(match.NameTaken, moved)) };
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
            : row with { Outcome = ShipOutcome.CantTell, After = Math.Max(better.Min(), row.Before!.Value), Detail = Join("Can't tell while a group is missing from SHIP's answer. Fix that first.", row.NameTaken ? row.Detail : null) };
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
            _byShipId = accounts.SelectMany(a => a.ShipIds.Union(a.OldShipIds).Select(id => (id, a))).ToLookup(x => x.id, x => x.a);
            UnknownIds = _byShipId.Any(known => snapshot.People.ContainsKey(known.Key)) ? 0 : accounts.Count(a => !a.Disabled && HasShipId(a));
            _byAnyName = accounts
                .SelectMany(a => new[] { a.Username, a.PrincipalName, a.Email }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => UserIdentity.Key(n!)).Distinct().Select(key => (key, a)))
                .ToLookup(x => x.key, x => x.a, StringComparer.Ordinal);
            _byEmail = accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToLookup(a => UserIdentity.Key(a.Email!), StringComparer.Ordinal);
        }

        public int UnknownIds { get; }

        /// <summary>Whether everybody in SHIP this account is tied to is disabled there.</summary>
        public bool OnlyDisabledPeople(ShipPlanAccount account) =>
            Ids(account).All(id => _snapshot.People.TryGetValue(id, out var person) && !person.Enabled);

        private static bool HasShipId(ShipPlanAccount account) => account.ShipIds.Count > 0 || account.OldShipIds.Count > 0;

        // An id from an old address that isn't in the feed is from another directory and says nothing about today's.
        private IEnumerable<Guid> Ids(ShipPlanAccount account) => account.ShipIds.Union(account.OldShipIds.Where(_snapshot.People.ContainsKey));

        public IReadOnlyList<ShipPlanAccount> SameEmail(ShipPerson person) =>
            string.IsNullOrWhiteSpace(person.Email) ? [] : [.. _byEmail[UserIdentity.Key(person.Email)].Take(3)];

        public ShipMatch Match(ShipPerson person, bool nameUsedTwice)
        {
            var key = UserIdentity.Key(person.Username);
            var known = _byShipId[person.Id].ToList();
            if (known.Count > 1)
            {
                return new(known, true, $"Tied to more than one HomePort account: {string.Join(", ", known.Select(a => $"\"{a.Username}\""))}. Unlink SHIP from the wrong one.");
            }

            if (known.Count == 1)
            {
                var account = known[0];
                return Ids(account).Count() > 1
                    ? new(known, true, $"\"{account.Username}\" is tied to two different people in SHIP. Unlink SHIP from it and let them sign in again.")
                    : person.Username.Length > IdentityValues.UsernameLimit ? new(known, true, NameTaken: $"{TooLong} They keep the old one until then.")
                    : UserIdentity.Key(account.Username) != key && (nameUsedTwice || _byAnyName[key].Any(a => a.Id != account.Id))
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

            var same = named.FirstOrDefault(a => UserIdentity.Key(a.Username) == key);
            var problem =
                nameUsedTwice ? "Two people in SHIP have this user name."
                : named.Any(a => a.IsLocal) ? "This is the name of HomePort's Local account, which nobody in SHIP may take. Rename one of the two."
                : same is null ? $"The user name is already the email or sign-in name of \"{named[0].Username}\"."
                : named.Count > 1 ? "More than one HomePort account uses this name."
                : HasShipId(same) ? "The account with this user name is tied to a different person's SHIP id. SHIP may have given the name to somebody new, who must not get the old account."
                : !same.NameTrusted ? "HomePort can't be sure this account is theirs, because nobody vouched for its user name. Check who it is, then link it to SHIP."
                : null;
            // An account that already belongs to another person isn't this one's to report on.
            return new(same is null || same.IsLocal || HasShipId(same) ? [] : [same], false, problem);
        }
    }
}
