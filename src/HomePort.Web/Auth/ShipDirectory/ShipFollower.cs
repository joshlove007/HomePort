using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>What an Admin looked at and said yes to: losses beyond the limits, and Admins matched by user name only.</summary>
internal sealed record ShipApproval(IReadOnlyCollection<ShipHeldLoss> Losses, IReadOnlyCollection<int> Matches)
{
    public static ShipApproval None { get; } = new([], []);

    /// <summary>Turning it on: the whole preview was on the page.</summary>
    public bool AllLosses { get; init; }
}

/// <summary>What following SHIP comes to right now. <paramref name="Held"/> and <paramref name="Matches"/> wait for an Admin.</summary>
internal sealed record ShipFollowing(ShipPlan Plan, IReadOnlyList<ShipPlanRow> Held, IReadOnlyList<ShipPlanRow> Matches)
{
    /// <summary>The rows that change something and wait for nobody.</summary>
    public IReadOnlyList<ShipPlanRow> Work { get; init; } = [];

    /// <summary>Whether <see cref="Held"/> isn't what was noted last time.</summary>
    public bool HeldChanged { get; init; }
}

/// <summary>
/// Makes HomePort's accounts what SHIP says, from the copy. Losing access or a level has limits: too many at once look
/// like a mistake in SHIP, so then they all wait for an Admin. New people and better levels go through. The Local account
/// is never touched. Runs in the caller's write transaction.
/// </summary>
internal static class ShipFollower
{
    public const string AuthSource = "ship";
    public const string HeldAction = "oidc.ship-held";

    /// <summary>How many may lose access or a level within an hour without anybody looking, or a fifth of the accounts if that's more.</summary>
    public const int FreeLosses = 2;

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
        async Task<bool> IsOnAsync() => (await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On;
        var now = time.GetUtcNow().UtcDateTime;
        if (!await IsOnAsync() || await LookAsync(db, store, now, ShipApproval.None, cancellationToken) is { Work.Count: 0, HeldChanged: false })
        {
            return;
        }

        await AdminWrite.RunAsync(db, async () =>
        {
            if (!await IsOnAsync())
            {
                return AdminError.NotAuthorized;
            }

            await ApplyAsync(db, store, now, ShipApproval.None, cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>Works out what would happen and what waits, without changing anything.</summary>
    public static async Task<ShipFollowing> LookAsync(HomePortDb db, SettingsStore store, DateTime now, ShipApproval approval, CancellationToken cancellationToken)
    {
        var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
        var state = await store.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var groups = await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken);
        if (settings.Links.Any(l => !groups.Contains(l.GroupId)))
        {
            throw new ShipFeedException(ShipFeedFailure.BadAnswer, "A HomePort group that a SHIP group gives was deleted. Check the levels and save them again. Until then nobody's access changes.");
        }

        var copy = await ShipCopy.ReadAsync(db, cancellationToken);
        var local = await ShipDirectoryAdmin.LocalStateAsync(db, store, state.Issuer ?? settings.Issuer ?? string.Empty, now, cancellationToken);
        var plan = ShipPlanner.Plan(copy, settings.Links, local.Accounts);

        var active = local.Accounts.Count(a => a is { Disabled: false, IsLocal: false });
        var losses = plan.Rows.Where(r => r.IsLoss && !approval.AllLosses && !approval.Losses.Contains(new ShipHeldLoss(r.AccountId!.Value, r.After))).ToList();
        var hourAgo = now.AddHours(-1);
        var recent = await db.ShipAccounts.CountAsync(a => a.LastLossAt > hourAgo, cancellationToken);
        var tooMany = losses.Count > 0 && (
            recent + losses.Count > Math.Max(FreeLosses, active / 5) ||
            losses.Count >= active ||
            // Somebody SHIP names must stay an Admin, or only the Local account could run HomePort.
            (local.Accounts.Any(a => a is { Disabled: false, IsLocal: false, GroupId: GroupLevels.Admin }) && !plan.Rows.Any(r => r.IsWorkingAdmin && Applies(r, approval))));
        List<ShipPlanRow> held = [.. losses.Where(r => tooMany || state.Held.Any(h => h.UserId == r.AccountId))];
        List<ShipPlanRow> matches = [.. plan.Rows.Where(r => r.NeedsTick && !Applies(r, approval))];
        return new ShipFollowing(plan, held, matches)
        {
            Work = await WorkAsync(db, plan.Rows.Except(held).Except(matches), copy, cancellationToken),
            HeldChanged = !AsNoted(held).SequenceEqual(state.Held),
        };
    }

    private static async Task<List<ShipPlanRow>> WorkAsync(HomePortDb db, IEnumerable<ShipPlanRow> rows, ShipSnapshot copy, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().Where(u => !u.IsLocalAccount)
            .Select(u => new { u.Id, u.Username, u.DisplayName, u.Email, u.GroupId, u.Disabled }).ToDictionaryAsync(u => u.Id, cancellationToken);
        var followed = await db.ShipAccounts.AsNoTracking().ToDictionaryAsync(a => a.UserId, cancellationToken);
        var removed = await db.ShipPeople.AsNoTracking().Where(p => p.RemovedReason != null).ToDictionaryAsync(p => p.Id, p => p.RemovedReason, cancellationToken);
        return [.. rows.Where(row =>
        {
            if (row.Outcome == ShipOutcome.NewAccount)
            {
                return true;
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

            if (row.IsMatched && known.ShipId != row.ShipId)
            {
                return true;
            }

            if (row.After is null)
            {
                return !user.Disabled || (known.BlockedReason is not null && row.IsMatched && known.BlockedReason != ReasonFor(known, person?.Enabled, person is null, removed.GetValueOrDefault(row.ShipId!.Value)));
            }

            return row.Outcome == ShipOutcome.GetsAccessBack || (!user.Disabled && (row.After != user.GroupId || (row.IsMatched && person is not null && (
                (!row.NameTaken && user.Username != person.Username) ||
                IdentityValues.CleanDisplayName(person.DisplayName) != user.DisplayName ||
                (string.IsNullOrWhiteSpace(person.Email) ? null : person.Email.Trim()) != user.Email))));
        })];
    }

    private static string ReasonFor(ShipAccount followed, bool? enabled, bool nobody, string? removed) =>
        nobody ? followed.ShipId is null ? ShipReasons.Unmatched : ShipReasons.Missing
        : removed ?? (enabled == true ? ShipReasons.NoGroup : ShipReasons.Disabled);

    private static List<ShipHeldLoss> AsNoted(IEnumerable<ShipPlanRow> held) => [.. held.Select(r => new ShipHeldLoss(r.AccountId!.Value, r.After)).OrderBy(h => h.UserId)];

    /// <summary>Brings the accounts up to date and returns what waits.</summary>
    public static async Task<ShipFollowing> ApplyAsync(HomePortDb db, SettingsStore store, DateTime now, ShipApproval approval, CancellationToken cancellationToken)
    {
        var following = await LookAsync(db, store, now, approval, cancellationToken);
        var people = await db.ShipPeople.AsNoTracking().ToDictionaryAsync(p => p.Id, cancellationToken);
        var approved = approval.Losses.Select(l => l.UserId).ToHashSet();
        foreach (var row in following.Work)
        {
            if (row.Outcome == ShipOutcome.NewAccount)
            {
                await AddAsync(db, row, people[row.ShipId!.Value], now, cancellationToken);
            }
            else if (row.AccountId is { } id)
            {
                await ApplyAsync(db, id, row, row.ShipId is { } ship ? people.GetValueOrDefault(ship) : null, !approval.AllLosses && !approved.Contains(id), now, cancellationToken);
            }
        }

        await NoteHeldAsync(db, store, following.Held, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return following;
    }

    private static bool Applies(ShipPlanRow row, ShipApproval approval) => !row.NeedsTick || approval.Matches.Contains(row.AccountId!.Value);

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
            else if (followed.BlockedReason is not null && row.IsMatched)
            {
                followed.BlockedReason = reason;
            }

            return;
        }

        var level = row.After.Value;
        if (row.Outcome == ShipOutcome.GetsAccessBack)
        {
            (user.Disabled, followed.BlockedReason) = (false, null);
            Audit(db, user, now, "enabled");
        }

        if (user.Disabled)
        {
            return;
        }

        if (level != user.GroupId)
        {
            var from = user.GroupId;
            user.GroupId = level;
            followed.LastLossAt = level > from && counts ? now : followed.LastLossAt;
            db.AuditLog.Add(AdminAudit.MappedGroup(user, from, level, Source, now));
            if (level < from && level <= GroupLevels.CoAdmin)
            {
                // They sign in again, so the second step for their new level is asked for.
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
        var changed = new List<string>();
        var before = user.Username;
        if (!nameTaken && user.Username != person.Username && person.Username.Length <= IdentityValues.UsernameLimit &&
            await UserIdentity.TakenByAsync(db, person.Username, user.Id, cancellationToken) is null)
        {
            user.Username = person.Username;
            changed.Add("username");
        }

        // One that's too long keeps the old value: cut short it would be wrong.
        var shown = IdentityValues.CleanDisplayName(person.DisplayName);
        if (person.DisplayName is null || person.DisplayName.Trim().Length <= IdentityValues.DisplayNameLimit)
        {
            if (shown != user.DisplayName)
            {
                user.DisplayName = shown;
                changed.Add("display name");
            }
        }

        var email = string.IsNullOrWhiteSpace(person.Email) ? null : person.Email.Trim();
        if (email != user.Email && (email is null || await IsUsableAsync(db, email, user.Id, cancellationToken)))
        {
            await UserRules.SetEmailAsync(db, user, email, cancellationToken);
            changed.Add("email");
        }

        if (changed.Count > 0)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                Action = "user.attributes",
                Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, changed)} from {Source}{(before == user.Username ? null : $"; was '{before}'")}",
            });
        }
    }

    private static async Task AddAsync(HomePortDb db, ShipPlanRow row, ShipPersonRow person, DateTime now, CancellationToken cancellationToken)
    {
        // The plan checked it against the accounts. Somebody added a moment ago in this same run may have it now.
        if (await UserIdentity.TakenByAsync(db, person.Username, 0, cancellationToken) is not null)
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
        email.Length <= 254 && UserRules.IsValidEmail(email) && !User.IsReservedEmail(email) && await UserIdentity.TakenByAsync(db, email, userId, cancellationToken) is null;

    // One entry, and so one alert, for the ones that weren't waiting yet.
    private static async Task NoteHeldAsync(HomePortDb db, SettingsStore store, IReadOnlyList<ShipPlanRow> held, DateTime now, CancellationToken cancellationToken)
    {
        var state = await store.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken);
        var next = AsNoted(held);
        if (next.SequenceEqual(state.Held))
        {
            return;
        }

        if (held.Any(r => state.Held.All(h => h.UserId != r.AccountId)))
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                Action = HeldAction,
                Detail = string.Create(CultureInfo.InvariantCulture, $"{held.Count} {(held.Count == 1 ? "person" : "people")} would lose access or a level: {string.Join(", ", held.Take(10).Select(r => $"'{r.Name}'"))}{(held.Count > 10 ? " and more" : null)}"),
            });
        }

        state.Held = next;
        await store.SaveAsync(ShipDirectoryState.Section, state, cancellationToken);
    }

    private static void Audit(HomePortDb db, User user, DateTime now, string what) =>
        db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.update", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, [what])}, from {Source}" });
}
