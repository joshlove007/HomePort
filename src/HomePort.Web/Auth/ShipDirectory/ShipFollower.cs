using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>An account and the person in SHIP shown with it. A tick stands for both.</summary>
internal sealed record ShipTick(int UserId, Guid ShipId)
{
    public static ShipTick? Of(ShipPlanRow row) => row is { AccountId: { } user, ShipId: { } person } ? new(user, person) : null;
}

/// <summary>What an Admin looked at and said yes to: losses beyond the limits, and accounts matched by user name only.</summary>
internal sealed record ShipApproval(IReadOnlyCollection<ShipHeldLoss> Losses, IReadOnlyCollection<ShipTick> Matches)
{
    /// <summary>Whether this account was ticked as this person's.</summary>
    public bool IsTicked(ShipPlanRow row) => ShipTick.Of(row) is { } tick && Matches.Contains(tick);

    public static ShipApproval None { get; } = new([], []);

    /// <summary>Turning it on: the whole preview was on the page.</summary>
    public bool AllLosses { get; init; }
}

/// <summary>
/// What enabling a disabled account comes to while HomePort follows SHIP. <paramref name="Why"/>: why it can't be, in one
/// line, or null. <paramref name="Level"/>: the level it gets then, never better than the one it has. <paramref name="Reason"/>:
/// SHIP's own (<see cref="ShipReasons"/>), when it's one of those.
/// </summary>
internal sealed record ShipEnable(int Level, string? Why = null, string? Reason = null)
{
    public AdminError? Refusal => Why is null ? null : new(StatusCodes.Status409Conflict, $"This account can't be enabled here. {Why}.", Code: ShipMode.Code);
}

/// <summary>What following SHIP comes to right now. <paramref name="Held"/> and <paramref name="Matches"/> wait for an Admin.</summary>
internal sealed record ShipFollowing(ShipPlan Plan, IReadOnlyList<ShipPlanRow> Held, IReadOnlyList<ShipPlanRow> Matches)
{
    /// <summary>The rows that change something now. Somebody SHIP itself disabled or deleted is among them, also while they're in <see cref="Held"/>.</summary>
    public IReadOnlyList<ShipPlanRow> Work { get; init; } = [];

    /// <summary>Whether <see cref="Held"/> or <see cref="Matches"/> isn't what was noted last time.</summary>
    public bool HeldChanged { get; init; }
}

/// <summary>
/// Makes HomePort's accounts what SHIP says, from the copy. Losing access or a level has limits: too many look like a
/// mistake in SHIP, so those wait for an Admin, each on their own, and never hold up what comes later. Whoever SHIP itself
/// disabled or deleted can't get in from the first moment, also while they wait. New people and better levels go through.
/// The Local account is never touched. Runs in the caller's write transaction.
/// </summary>
internal static class ShipFollower
{
    public const string AuthSource = "ship";
    public const string HeldAction = "oidc.ship-held";

    /// <summary>An account in HomePort has the user name of somebody in SHIP, and an Admin has to say whether that's the same person.</summary>
    public const string MatchAction = "oidc.ship-match";

    /// <summary>
    /// How many may lose access or a level within each period without anybody looking, or that share of the accounts if
    /// it's more. The longer ones are for a SHIP that takes people away slowly.
    /// </summary>
    private static readonly (TimeSpan Period, int Free, int Share)[] Limits = [(TimeSpan.FromHours(1), 2, 5), (TimeSpan.FromDays(1), 4, 3), (TimeSpan.FromDays(7), 8, 2)];

    private const string Source = "SHIP";

    /// <summary>
    /// Brings the accounts up to date with the copy, if HomePort follows SHIP and there's anything to do. That's looked at
    /// before the write lock is taken, and worked out again under it.
    /// </summary>
    public static async Task FollowAsync(IServiceScopeFactory scopes, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        async Task<bool> IsOnAsync() => (await ShipMode.StoredAsync(store, cancellationToken)).On;
        var now = time.GetUtcNow().UtcDateTime;
        if (!await IsOnAsync() || await LookAsync(db, store, now, ShipApproval.None, cancellationToken) is { Work.Count: 0, HeldChanged: false })
        {
            return;
        }

        await AdminWrite.RunUpkeepAsync(db, async () =>
        {
            if (!await IsOnAsync())
            {
                return AdminError.NotAuthorized;
            }

            await ApplyAsync(db, store, now, ShipApproval.None, cancellationToken);
            return null;
        }, cancellationToken);
    }

    // What HomePort knows of both sides. Throws when a level can't be worked out.
    private static async Task<(ShipDirectorySettings Settings, ShipDirectoryState State, ShipSnapshot Copy, ShipLocalState Local)> KnownAsync(
        HomePortDb db, SettingsStore store, DateTime now, CancellationToken cancellationToken)
    {
        var settings = await ShipMode.StoredAsync(store, cancellationToken);
        var state = await store.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var groups = await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken);
        if (settings.Links.Any(l => !groups.Contains(l.GroupId)))
        {
            throw new ShipFeedException(ShipFeedFailure.BadAnswer, "A HomePort group that a SHIP group gives was deleted. Check the levels and save them again. Until then nobody's access changes.");
        }

        return (settings, state, await ShipCopy.ReadAsync(db, cancellationToken),
            await ShipDirectoryAdmin.LocalStateAsync(db, store, state.Issuer ?? settings.Issuer ?? string.Empty, now, cancellationToken));
    }

    /// <summary>
    /// The one answer to whether an Admin may enable a disabled account while HomePort follows SHIP, and with which level:
    /// the menu, the dialog and the save itself all ask here. It goes by the saved copy, so also while SHIP is down, and
    /// says no whenever that gives no clear answer. SHIP's better level, and its names, are left to the next
    /// <see cref="FollowAsync"/>. Empty while HomePort doesn't follow SHIP; the Local account is never in it.
    /// </summary>
    public static async Task<Dictionary<int, ShipEnable>> EnablesAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return [];
        }

        var disabled = await db.Users.AsNoTracking().Where(u => u.Disabled && !u.IsLocalAccount).ToDictionaryAsync(u => u.Id, u => u.GroupId, cancellationToken);
        if (disabled.Count == 0)
        {
            return [];
        }

        // BlockedReason stays empty for who an Admin had disabled first, or the Admin's own block would end with SHIP's. For
        // them, what SHIP last said counts.
        var reasons = await db.ShipAccounts.AsNoTracking().Where(a => a.BlockedReason != null).ToDictionaryAsync(a => a.UserId, a => a.BlockedReason!, cancellationToken);
        var ties = await ShipTies.LoadAsync(db, cancellationToken);
        Dictionary<int, ShipPlanRow> rows = [];
        string? problem = null;
        try
        {
            var (settings, _, copy, local) = await KnownAsync(db, new SettingsStore(db, time), time.GetUtcNow().UtcDateTime, cancellationToken);
            // As if they were enabled already: what would SHIP make of them?
            rows = ShipPlanner.Plan(copy, settings.Links, [.. local.Accounts.Select(a => a with { Disabled = false })]).Rows
                .Where(r => r.AccountId is not null).GroupBy(r => r.AccountId!.Value).ToDictionary(g => g.Key, g => g.First());
        }
        catch (ShipFeedException exception)
        {
            problem = exception.Message.TrimEnd('.');
        }
        catch (System.Text.Json.JsonException)
        {
            problem = "HomePort can't read what's saved about following SHIP";
        }

        return disabled.ToDictionary(u => u.Key, u =>
            (reasons.GetValueOrDefault(u.Key) ?? ties.OutReason(u.Key)) is { } reason ? Out(u.Value, reason)
            : problem is not null ? new ShipEnable(u.Value, problem)
            : Enable(u.Value, rows.GetValueOrDefault(u.Key)));

        static ShipEnable Out(int level, string reason) => new(level, ShipMode.Describe(reason), reason);

        ShipEnable Enable(int level, ShipPlanRow? row) =>
            row?.ShipId is null ? Out(level, ShipReasons.Unmatched)
            // A user name alone is no proof, also for somebody who'd be no Admin: nobody is there to say yes to it.
            : row.IsMatched && (row.ByName || row.NeedsTick) ? new(level, "Only the user name ties them to somebody in SHIP. If that's the same person, tick them under " +
                "Admin, Sign-in, Users and groups from SHIP, then enable them")
            : !row.IsMatched ? new(level, row.Detail?.TrimEnd('.') ?? "HomePort can't tell for sure who this is in SHIP")
            : row.Outcome == ShipOutcome.CantTell ? new(level, "A group is missing from SHIP's answer, so their level isn't clear")
            : row.After is { } given ? new(Math.Max(level, given))
            : Out(level, ShipReasons.NoGroup);
    }

    /// <summary>Works out what would happen and what waits, without changing anything.</summary>
    public static async Task<ShipFollowing> LookAsync(HomePortDb db, SettingsStore store, DateTime now, ShipApproval approval, CancellationToken cancellationToken)
    {
        var (settings, state, copy, local) = await KnownAsync(db, store, now, cancellationToken);
        var waiting = state.Held.Select(h => h.UserId).ToHashSet();
        // Shut out by SHIP while the change waits. To the plan they still have what they had, or the wait would end by itself.
        var shut = local.Accounts.Where(a => a.BlockedByShip && waiting.Contains(a.Id)).Select(a => a.Id).ToHashSet();
        List<ShipPlanAccount> accounts = [.. local.Accounts.Select(a => shut.Contains(a.Id) ? a with { Disabled = false, BlockedByShip = false } : a)];
        var plan = ShipPlanner.Plan(copy, settings.Links, accounts);
        // SHIP gives them something again. They have nothing now, so they get exactly that, and nothing waits any more.
        var back = plan.Rows.Where(r => r.After is not null && r.AccountId is { } id && shut.Contains(id)).Select(r => r.AccountId!.Value).ToHashSet();
        if (back.Count > 0)
        {
            accounts = [.. local.Accounts.Select(a => shut.Contains(a.Id) && !back.Contains(a.Id) ? a with { Disabled = false, BlockedByShip = false } : a)];
            plan = ShipPlanner.Plan(copy, settings.Links, accounts);
        }

        List<ShipPlanRow> matches = [.. plan.Rows.Where(r => !Applies(r, approval))];
        // An old account that works again, while nobody said whose it is, is nobody's in SHIP like any other.
        var unclaimed = matches.Where(r => r is { IsOldAccount: true, Before: not null }).Select(r => r with { Outcome = ShipOutcome.LosesAccess, ShipId = null, After = null });
        var losses = plan.Rows.Except(matches).Where(r => r.IsLoss && !approval.AllLosses && !approval.IsTicked(r) &&
            !approval.Losses.Contains(new ShipHeldLoss(r.AccountId!.Value, r.After))).ToList();
        // Only the new ones count against the limits. What already waits is looked at one by one.
        var fresh = losses.Where(r => !waiting.Contains(r.AccountId!.Value)).ToList();
        var tooMany = fresh.Count > 0 && await AreTooManyAsync(db, fresh.Count, accounts.Count(a => a is { Disabled: false, IsLocal: false }), now, cancellationToken);
        // Somebody SHIP names must stay an Admin, or only the Local account could run HomePort.
        var lastAdmin = !plan.Rows.Any(r => r.IsWorkingAdmin && Applies(r, approval));
        List<ShipPlanRow> held = [.. losses.Where(r => tooMany || waiting.Contains(r.AccountId!.Value) || (lastAdmin && r.Before == GroupLevels.Admin))];
        var kept = held.Where(r => !r.IsShutByShip).ToList();
        return new ShipFollowing(plan, held, matches)
        {
            // A disabled account somebody ticked is theirs now. It stays disabled: that was an Admin's, and so is enabling it.
            Work = await WorkAsync(db, plan.Rows.Except(kept).Except(matches).Select(r => r.IsNobodys ? r with { IsNobodys = false } : r).Concat(unclaimed), copy, cancellationToken),
            HeldChanged = !AsNoted(held).SequenceEqual(state.Held) || !Ids(matches).SequenceEqual(state.Matches) || !Ticks(matches).SequenceEqual(state.MatchedPeople),
        };
    }

    /// <summary>Whether going from one level to another ends somebody's sessions: they sign in again, so the second step for a new Admin or Co-Admin is asked for.</summary>
    public static bool EndsSessions(int from, int to) => to < from && to <= GroupLevels.CoAdmin;

    private static async Task<bool> AreTooManyAsync(HomePortDb db, int losses, int active, DateTime now, CancellationToken cancellationToken)
    {
        var longest = now - Limits[^1].Period;
        var earlier = await db.ShipAccounts.Where(a => a.LastLossAt > longest).Select(a => a.LastLossAt!.Value).ToListAsync(cancellationToken);
        return losses >= active || Limits.Any(limit =>
        {
            var recent = earlier.Count(at => at > now - limit.Period);
            return recent + losses > Math.Max(limit.Free, (active + recent) / limit.Share);
        });
    }

    private static async Task<List<ShipPlanRow>> WorkAsync(HomePortDb db, IEnumerable<ShipPlanRow> rows, ShipSnapshot copy, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().Where(u => !u.IsLocalAccount)
            .Select(u => new { u.Id, u.Username, u.DisplayName, u.Email, u.GroupId, u.Disabled }).ToDictionaryAsync(u => u.Id, cancellationToken);
        var followed = await db.ShipAccounts.AsNoTracking().ToDictionaryAsync(a => a.UserId, cancellationToken);
        var removed = await db.ShipPeople.AsNoTracking().Where(p => p.RemovedReason != null).ToDictionaryAsync(p => p.Id, p => p.RemovedReason, cancellationToken);
        // Disabled by an Admin before SHIP took their access away: only their sessions are left to end.
        var open = (await db.Sessions.Where(s => !s.Revoked && s.User!.Disabled).Select(s => s.UserId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var taken = followed.Values.Where(a => a.ShipId is not null).ToLookup(a => a.ShipId!.Value, a => a.UserId);
        // What can't be done now, such as a name somebody else has, isn't work: it would be tried again every minute.
        async Task<bool> IsWorkAsync(ShipPlanRow row)
        {
            if (row.Outcome == ShipOutcome.NewAccount)
            {
                return await AccountLookup.TakenByAsync(db, copy.People[row.ShipId!.Value].Username, 0, cancellationToken) is null;
            }

            if (row.AccountId is not { } id || !users.TryGetValue(id, out var user))
            {
                return false;
            }

            var person = row.ShipId is { } ship ? copy.People.GetValueOrDefault(ship) : null;
            if (followed.GetValueOrDefault(id) is not { } known)
            {
                return row.IsMatched || row.IsLoss;
            }

            if (row.IsMatched && known.ShipId != row.ShipId && !taken[row.ShipId!.Value].Any(other => other != id))
            {
                return true;
            }

            if (row.After is null)
            {
                return !user.Disabled || (open.Contains(id) && IsOut(row, person?.Enabled, removed.GetValueOrDefault(row.ShipId ?? Guid.Empty))) || (known.BlockedReason is not null && row.IsMatched && known.BlockedReason != ReasonFor(known, person?.Enabled, person is null, removed.GetValueOrDefault(row.ShipId!.Value)));
            }

            return user.Disabled ? known.BlockedReason is not null && row.ShipId is not null
                : row.After != user.GroupId || (row.IsMatched && person is not null &&
                    (await NewNamesAsync(db, id, new(user.Username, user.DisplayName, user.Email), new(person.Username, person.DisplayName, person.Email), row.NameTaken, cancellationToken)).Changed.Count > 0);
        }

        var work = new List<ShipPlanRow>();
        foreach (var row in rows)
        {
            if (await IsWorkAsync(row))
            {
                work.Add(row);
            }
        }

        return work;
    }

    // SHIP's own word about somebody HomePort knows the account of, not a level they don't have.
    private static bool IsOut(ShipPlanRow row, bool? enabled, string? removed) => row.IsMatched && (removed is not null || enabled == false);

    private static string ReasonFor(ShipAccount followed, bool? enabled, bool nobody, string? removed) =>
        nobody ? followed.ShipId is null ? ShipReasons.Unmatched : ShipReasons.Missing
        : removed ?? (enabled == true ? ShipReasons.NoGroup : ShipReasons.Disabled);

    private static List<int> Ids(IEnumerable<ShipPlanRow> rows) => [.. rows.Select(r => r.AccountId!.Value).Order()];

    private static List<ShipTick> Ticks(IEnumerable<ShipPlanRow> rows) => [.. rows.Select(ShipTick.Of).OfType<ShipTick>().OrderBy(t => t.UserId)];

    private static List<ShipHeldLoss> AsNoted(IEnumerable<ShipPlanRow> held) => [.. held.Select(r => new ShipHeldLoss(r.AccountId!.Value, r.After)).OrderBy(h => h.UserId)];

    /// <summary>Brings the accounts up to date and returns what waits.</summary>
    public static async Task<ShipFollowing> ApplyAsync(HomePortDb db, SettingsStore store, DateTime now, ShipApproval approval, CancellationToken cancellationToken)
    {
        var following = await LookAsync(db, store, now, approval, cancellationToken);
        var people = await db.ShipPeople.AsNoTracking().ToDictionaryAsync(p => p.Id, cancellationToken);
        // Somebody looked at these, or is about to, so they don't use up the limits.
        var seen = approval.Losses.Select(l => l.UserId).Concat(Ids(following.Held)).ToHashSet();
        foreach (var row in following.Work)
        {
            if (row.Outcome == ShipOutcome.NewAccount)
            {
                await AddAsync(db, row, people[row.ShipId!.Value], now, cancellationToken);
            }
            else if (row.AccountId is { } id)
            {
                await ApplyAsync(db, id, row, row.ShipId is { } ship ? people.GetValueOrDefault(ship) : null, !approval.AllLosses && !seen.Contains(id) && !approval.IsTicked(row), now, cancellationToken);
            }
        }

        await NoteWaitingAsync(db, store, following, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return following;
    }

    private static bool Applies(ShipPlanRow row, ShipApproval approval) => !(row.NeedsTick || row.IsNobodys) || approval.IsTicked(row);

    private static async Task ApplyAsync(HomePortDb db, int userId, ShipPlanRow row, ShipPersonRow? person, bool counts, DateTime now, CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstAsync(u => u.Id == userId, cancellationToken);
        // As it is under the write lock, whatever this context read before.
        await db.Entry(user).ReloadAsync(cancellationToken);
        if (user.IsLocalAccount)
        {
            return;
        }

        var followed = await db.ShipAccounts.FirstOrDefaultAsync(a => a.UserId == userId, cancellationToken);
        if (followed is null && !row.IsMatched && !row.IsLoss)
        {
            return;
        }

        if (followed is null)
        {
            followed = Remember(new ShipAccount { UserId = userId }, user);
            db.ShipAccounts.Add(followed);
        }

        if (row.IsMatched && followed.ShipId != row.ShipId && !await db.ShipAccounts.AnyAsync(a => a.ShipId == row.ShipId && a.UserId != userId, cancellationToken))
        {
            followed.ShipId = row.ShipId;
        }

        if (row.After is null)
        {
            var reason = ReasonFor(followed, person?.Enabled, person is null, person?.RemovedReason);
            if (!user.Disabled)
            {
                (user.Disabled, followed.BlockedReason) = (true, reason);
                followed.LastLossAt = counts ? now : followed.LastLossAt;
                Audit(db, user, now, $"disabled ({ShipMode.Describe(reason)})");
                await db.SaveChangesAsync(cancellationToken);
                // The stamp changes too, so nothing that was under way finishes.
                await UserRules.RevokeSessionsAsync(db, userId, now, cancellationToken);
                await db.Entry(user).ReloadAsync(cancellationToken);
            }
            else
            {
                if (followed.BlockedReason is not null && row.IsMatched)
                {
                    followed.BlockedReason = reason;
                }

                // What an Admin disabled stays theirs (EnablesAsync), but nothing from before comes back with it.
                if (IsOut(row, person?.Enabled, person?.RemovedReason) && await db.Sessions.AnyAsync(s => s.UserId == userId && !s.Revoked, cancellationToken))
                {
                    Audit(db, user, now, $"sessions ended ({ShipMode.Describe(reason)})");
                    await db.SaveChangesAsync(cancellationToken);
                    await UserRules.RevokeSessionsAsync(db, userId, now, cancellationToken);
                    await db.Entry(user).ReloadAsync(cancellationToken);
                }
            }

            return;
        }

        var level = row.After.Value;
        if (user.Disabled)
        {
            // Only what SHIP was the reason for, and once SHIP names them again. An Admin's own block stays.
            if (followed.BlockedReason is null || row.ShipId is null)
            {
                return;
            }

            (user.Disabled, followed.BlockedReason) = (false, null);
            // The level at the end is what the security alerts read: an Admin who's back is as good as a new one.
            db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.update", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, ["enabled"])}, from {Source}{AdminAudit.InGroup(level)}" });
        }

        if (level != user.GroupId)
        {
            var from = user.GroupId;
            user.GroupId = level;
            followed.LastLossAt = level > from && counts ? now : followed.LastLossAt;
            db.AuditLog.Add(AdminAudit.MappedGroup(user, from, level, Source, now));
            if (EndsSessions(from, level))
            {
                await db.SaveChangesAsync(cancellationToken);
                await UserRules.RevokeSessionsAsync(db, userId, now, cancellationToken);
                await db.Entry(user).ReloadAsync(cancellationToken);
            }
        }

        if (row.IsMatched && person is not null)
        {
            await NamesAsync(db, user, person, row.NameTaken, now, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task NamesAsync(HomePortDb db, User user, ShipPersonRow person, bool nameTaken, DateTime now, CancellationToken cancellationToken)
    {
        var before = user.Username;
        var (names, changed) = await NewNamesAsync(db, user.Id, new(user.Username, user.DisplayName, user.Email), new(person.Username, person.DisplayName, person.Email), nameTaken, cancellationToken);
        (user.Username, user.DisplayName) = (names.Username, names.DisplayName);
        if (names.Email != user.Email)
        {
            await UserRules.SetEmailAsync(db, user, names.Email, caller: null, cancellationToken);
        }

        if (changed.Count > 0)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                // As with every other source: the security alerts read the name from here (AdminHistory).
                UserId = user.Id,
                Username = user.Username,
                Action = "user.attributes",
                Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, changed)} from {Source}{(before == user.Username ? null : $"; was '{before}'")}",
            });
        }
    }

    private sealed record Names(string Username, string? DisplayName, string? Email);

    /// <summary>What the account's names become, and which of them change. One HomePort can't take keeps the old value.</summary>
    private static async Task<(Names Names, List<string> Changed)> NewNamesAsync(HomePortDb db, int userId, Names has, Names ship, bool nameTaken, CancellationToken cancellationToken)
    {
        var (names, changed) = (has, new List<string>());
        if (!nameTaken && has.Username != ship.Username && ship.Username.Length <= IdentityValues.UsernameLimit && await AccountLookup.TakenByAsync(db, ship.Username, userId, cancellationToken) is null)
        {
            names = names with { Username = ship.Username };
            changed.Add("username");
        }

        // One that's too long: cut short it would be wrong.
        var shown = IdentityValues.CleanDisplayName(ship.DisplayName);
        if ((ship.DisplayName is null || ship.DisplayName.Trim().Length <= IdentityValues.DisplayNameLimit) && shown != has.DisplayName)
        {
            names = names with { DisplayName = shown };
            changed.Add("display name");
        }

        var email = string.IsNullOrWhiteSpace(ship.Email) ? null : ship.Email.Trim();
        if (email != has.Email && (email is null || await IsUsableAsync(db, email, userId, cancellationToken)))
        {
            names = names with { Email = email };
            changed.Add(AdminEmailChanges.InEntry(has.Email, email));
        }

        return (names, changed);
    }

    private static async Task AddAsync(HomePortDb db, ShipPlanRow row, ShipPersonRow person, DateTime now, CancellationToken cancellationToken)
    {
        // The plan checked it against the accounts. Somebody added a moment ago in this same run may have it now.
        if (await AccountLookup.TakenByAsync(db, person.Username, 0, cancellationToken) is not null)
        {
            return;
        }

        var email = string.IsNullOrWhiteSpace(person.Email) ? null : person.Email.Trim();
        var user = new User
        {
            Username = person.Username,
            DisplayName = person.DisplayName?.Trim().Length <= IdentityValues.DisplayNameLimit ? IdentityValues.CleanDisplayName(person.DisplayName) : null,
            Email = email is not null && await IsUsableAsync(db, email, 0, cancellationToken) ? email : null,
            GroupId = row.After!.Value,
            Created = now,
            AuthSource = AuthSource,
            IdentifiersTrusted = true,
            DirectoryObjectId = person.Id,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        db.ShipAccounts.Add(new ShipAccount { UserId = user.Id, ShipId = person.Id, Added = true });
        // The level at the end is what the security alerts read.
        db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.create", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username)} added from {Source}{AdminAudit.InGroup(user.GroupId)}" });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Fills in how the account is now, which is what turning it off can put back.</summary>
    public static ShipAccount Remember(ShipAccount followed, User user)
    {
        (followed.Added, followed.BeforeGroupId, followed.BeforeDisabled) = (false, user.GroupId, user.Disabled);
        (followed.BeforeUsername, followed.BeforeDisplayName, followed.BeforeEmail) = (user.Username, user.DisplayName, user.Email);
        return followed;
    }

    private static async Task<bool> IsUsableAsync(HomePortDb db, string email, int userId, CancellationToken cancellationToken) =>
        email.Length <= 254 && UserRules.IsValidEmail(email) && !User.IsReservedEmail(email) && await AccountLookup.TakenByAsync(db, email, userId, cancellationToken) is null;

    // One entry, and so one alert, for the ones that weren't waiting yet.
    private static async Task NoteWaitingAsync(HomePortDb db, SettingsStore store, ShipFollowing following, DateTime now, CancellationToken cancellationToken)
    {
        var state = await store.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var (held, matches, people) = (AsNoted(following.Held), Ids(following.Matches), Ticks(following.Matches));
        if (held.SequenceEqual(state.Held) && matches.SequenceEqual(state.Matches) && people.SequenceEqual(state.MatchedPeople))
        {
            return;
        }

        void Note(string action, string what, IReadOnlyList<ShipPlanRow> rows, Func<ShipPlanRow, bool> isKnown)
        {
            if (!rows.All(isKnown))
            {
                var more = rows.Count > 10 ? string.Create(CultureInfo.InvariantCulture, $" and {rows.Count - 10} more") : null;
                db.AuditLog.Add(new AuditEntry { Time = now, Action = action, Detail = $"{what}: {string.Join(", ", rows.Take(10).Select(r => $"'{r.Name}'"))}{more}" });
            }
        }

        Note(HeldAction, "Would lose access or a level", following.Held, r => state.Held.Exists(h => h.UserId == r.AccountId));
        // Another person for the same account is new. What an earlier version noted only has the account.
        Note(MatchAction, "The same user name as somebody in SHIP", following.Matches, r =>
            state.MatchedPeople.Find(t => t.UserId == r.AccountId) is { } noted ? noted == ShipTick.Of(r) : state.Matches.Contains(r.AccountId!.Value));
        (state.Held, state.Matches, state.MatchedPeople) = (held, matches, people);
        await store.SaveAsync(ShipDirectoryState.Section, state, cancellationToken);
    }

    private static void Audit(HomePortDb db, User user, DateTime now, string what) =>
        db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.update", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, [what])}, from {Source}" });
}
