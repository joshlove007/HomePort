using HomePort.Data;
using HomePort.Web.Users.Identity;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Works out what following SHIP would do to HomePort's accounts, from a snapshot, the level links and the accounts as
/// they are. The objectGUID always decides who somebody is; a user name only ever ties an account that has no SHIP id yet.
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
        var directory = new Accounts(accounts);
        var sameName = snapshot.People.Values.GroupBy(p => UserIdentity.Key(p.Username)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        var rows = new List<ShipPlanRow>();
        var handled = new HashSet<int>();
        foreach (var person in snapshot.People.Values.OrderBy(p => p.Username, StringComparer.OrdinalIgnoreCase))
        {
            int? target = person.Enabled && levelOf.TryGetValue(person.Id, out var level) ? level : null;
            var match = directory.Match(person, sameName.Contains(UserIdentity.Key(person.Username)));
            handled.UnionWith(match.Accounts.Select(a => a.Id));
            if (match.Problem is { } problem)
            {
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
                rows.Add(Known(person, match.Accounts[0], match.ById, target, frozen));
            }
        }

        foreach (var account in accounts.Where(a => !a.Disabled && !a.IsLocal && !handled.Contains(a.Id)).OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase))
        {
            var row = new ShipPlanRow(ShipOutcome.LosesAccess, account.Username, account.Id, null, account.GroupId, null) { Detail = "No one in SHIP matches this account. It would be disabled, not deleted." };
            rows.Add(Keep(row, frozen));
        }

        return Finish(rows, levels, accounts);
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

    private static ShipPlanRow Known(ShipPerson person, ShipPlanAccount account, bool byId, int? target, int[] frozen)
    {
        var row = new ShipPlanRow(ShipOutcome.NoChange, account.Username, account.Id, person.Id, account.GroupId, target) { ByName = !byId };
        var rename = account.Username == person.Username ? null : $"The user name becomes \"{person.Username}\". Apps that know people by user name may see a new person.";
        var note = Join(rename, person.Locked ? LockedNote : null);
        if (account.Disabled)
        {
            return row with { Outcome = ShipOutcome.StaysDisabled, Before = null, After = null, Detail = "Disabled in HomePort, and it stays that way." };
        }

        // Disabled is SHIP's own word about this person, so a missing group doesn't matter.
        if (!person.Enabled)
        {
            return row with { Outcome = ShipOutcome.LosesAccess, After = null, Detail = "Disabled in SHIP." };
        }

        return target is null ? Keep(row with { Outcome = ShipOutcome.NotInLinkedGroup, Detail = note }, frozen)
            : target > account.GroupId ? Keep(row with { Outcome = ShipOutcome.LevelChange, Detail = note }, frozen)
            : row with { Outcome = target == account.GroupId ? ShipOutcome.NoChange : ShipOutcome.LevelChange, Detail = note };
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
            : row with { Outcome = ShipOutcome.CantTell, After = Math.Max(better.Min(), row.Before!.Value), Detail = "Can't tell while a group is missing from SHIP's answer. Fix that first." };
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

            if (account.HasOwnPassword && row is { After: not null, Outcome: not ShipOutcome.Conflict })
            {
                passwords.Add(account.Username);
            }
        }

        return new ShipPlan(rows, levels, stopped, passwords, rows.Any(r => r is { ShipId: not null, After: GroupLevels.Admin, Outcome: not (ShipOutcome.Conflict or ShipOutcome.CantTell) }));
    }

    private static readonly string TooLong = $"The user name is longer than the {IdentityValues.UsernameLimit} characters HomePort allows. Shorten it in SHIP.";

    private const string LockedNote = "Locked in SHIP: they can't sign in until that ends.";

    private static int? Level(ShipPlanAccount? account) => account is null or { Disabled: true } ? null : account.GroupId;

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first} {second}";

    /// <summary>Finds the account a SHIP person is, or why HomePort can't say.</summary>
    private sealed class Accounts
    {
        private readonly ILookup<Guid, ShipPlanAccount> _byShipId;
        private readonly ILookup<string, ShipPlanAccount> _byAnyName;
        private readonly ILookup<string, ShipPlanAccount> _byEmail;

        public Accounts(IReadOnlyList<ShipPlanAccount> accounts)
        {
            _byShipId = accounts.SelectMany(a => a.ShipIds.Distinct().Select(id => (id, a))).ToLookup(x => x.id, x => x.a);
            _byAnyName = accounts
                .SelectMany(a => new[] { a.Username, a.PrincipalName, a.Email }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => UserIdentity.Key(n!)).Distinct().Select(key => (key, a)))
                .ToLookup(x => x.key, x => x.a, StringComparer.Ordinal);
            _byEmail = accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToLookup(a => UserIdentity.Key(a.Email!), StringComparer.Ordinal);
        }

        public IReadOnlyList<ShipPlanAccount> SameEmail(ShipPerson person) =>
            string.IsNullOrWhiteSpace(person.Email) ? [] : [.. _byEmail[UserIdentity.Key(person.Email)].Take(3)];

        public (IReadOnlyList<ShipPlanAccount> Accounts, bool ById, string? Problem) Match(ShipPerson person, bool nameUsedTwice)
        {
            var key = UserIdentity.Key(person.Username);
            var known = _byShipId[person.Id].ToList();
            if (known.Count > 1)
            {
                return (known, true, $"Tied to more than one HomePort account: {string.Join(", ", known.Select(a => $"\"{a.Username}\""))}. Unlink SHIP from the wrong one.");
            }

            if (known.Count == 1)
            {
                var account = known[0];
                return account.ShipIds.Distinct().Count() > 1
                    ? (known, true, $"\"{account.Username}\" is tied to two different people in SHIP. Unlink SHIP from it and let them sign in again.")
                    : person.Username.Length > IdentityValues.UsernameLimit ? (known, true, $"{TooLong} They keep the old one until then.")
                    : UserIdentity.Key(account.Username) != key && (nameUsedTwice || _byAnyName[key].Any(a => a.Id != account.Id))
                        ? (known, true, $"Their new user name \"{person.Username}\" already belongs to somebody else in HomePort, so they keep the old one. Change one of the two.")
                        : (known, true, null);
            }

            // Never shortened: two long names could end up the same.
            if (person.Username.Length > IdentityValues.UsernameLimit)
            {
                return ([], false, TooLong);
            }

            // From here only the user name could tie them to an account.
            var named = _byAnyName[key].ToList();
            if (named.Count == 0)
            {
                return nameUsedTwice ? ([], false, "Two people in SHIP have this user name.") : ([], false, null);
            }

            var same = named.FirstOrDefault(a => UserIdentity.Key(a.Username) == key);
            var problem =
                nameUsedTwice ? "Two people in SHIP have this user name."
                : named.Any(a => a.IsLocal) ? "This is the name of HomePort's Local account, which nobody in SHIP may take. Rename one of the two."
                : same is null ? $"The user name is already the email or sign-in name of \"{named[0].Username}\"."
                : named.Count > 1 ? "More than one HomePort account uses this name."
                : same.ShipIds.Count > 0 ? "The account with this user name belongs to somebody else in SHIP. SHIP gave the name to a new person, who must not get the old account."
                : !same.NameTrusted ? "HomePort can't be sure this account is theirs, because nobody vouched for its user name. Check who it is, then link it to SHIP."
                : null;
            // An account that already belongs to another person isn't this one's to report on.
            return (same is null || same.IsLocal || same.ShipIds.Count > 0 ? [] : [same], false, problem);
        }
    }
}
