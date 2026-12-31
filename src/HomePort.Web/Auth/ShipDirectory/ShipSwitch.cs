using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>Where the button of a step that isn't done goes. The ones without an address are on the page itself.</summary>
internal enum ShipStepKind
{
    SignIn,
    Read,
    Levels,
    LocalAccount,
    Sort,
    Ticks,
    Admins,
    You,
}

/// <summary>One thing that must be right before HomePort can follow SHIP. <paramref name="Todo"/> is null when it is.</summary>
internal sealed record ShipStep(ShipStepKind Kind, string Title, string? Todo)
{
    /// <summary>The people it's about, each with what's wrong and what to do.</summary>
    public IReadOnlyList<string> Who { get; init; } = [];

    /// <summary>A line above <see cref="Who"/>, when the names alone don't say why they're there.</summary>
    public string? WhoTitle { get; init; }
}

/// <summary>What the steps are judged on: the page's own state, or the one read again when turning it on.</summary>
internal sealed record ShipReadiness(string? SetupProblem, string? ReadProblem, ShipSnapshot? Snapshot, bool LevelsSaved, bool HasLocalAccount, ShipPlan? Plan, IReadOnlySet<int> Ticks, int? CallerId, bool CallerIsLocal);

/// <summary>What turning it off with "Put back as before" does to one account. <paramref name="Choice"/>: it stays disabled unless ticked.</summary>
internal sealed record ShipUndoRow(int UserId, string Name, string What, bool Choice = false)
{
    public bool Disables { get; init; }
}

/// <summary>Turning "Users and groups from SHIP" on and off, and approving what waits. Only ever an Admin's own click.</summary>
internal static partial class ShipSwitch
{
    public const string OnAction = "oidc.ship-on";
    public const string OffAction = "oidc.ship-off";
    public const string ApprovedAction = "oidc.ship-approved";

    public const string LooksDifferent = "Something changed since this preview, so nothing was done. Look at it again: it's up to date now.";

    /// <summary>What a step says while an earlier one has to be done first.</summary>
    public const string First = "First finish the steps above.";

    public static List<ShipStep> Steps(ShipReadiness ready)
    {
        // Without the Admins' group everybody would be somebody to look at, so nothing about people makes sense yet.
        var plan = ready.Plan?.Levels.Any(l => l.GroupId == GroupLevels.Admin) == true ? ready.Plan : null;
        var admin = plan?.Rows.Any(r => r.IsWorkingAdmin && (!r.NeedsTick || ready.Ticks.Contains(r.AccountId!.Value))) == true;
        var sort = plan?.Rows.Where(r => r.NeedsSorting || r.Outcome == ShipOutcome.CantTell).ToList() ?? [];
        var sorting = sort.Count;
        // Without a tick a blocked account just stays blocked, so that's no reason to wait.
        var unticked = plan?.Rows.Where(r => r is { NeedsTick: true, IsOldAccount: false } && !ready.Ticks.Contains(r.AccountId!.Value)).ToList() ?? [];
        var ticks = unticked.Count;
        var locked = plan?.Rows.Where(r => r is { IsAdmin: true, Locked: true }).Select(r => r.Name).ToList() ?? [];
        var leaving = plan?.Rows.Where(r => r.IsLoss && r.Before == GroupLevels.Admin).ToList() ?? [];
        var you = plan?.Rows.FirstOrDefault(r => r.AccountId == ready.CallerId);
        return
        [
            new(ShipStepKind.SignIn, "Sign in with SHIP", ready.SetupProblem),
            new(ShipStepKind.Read, "SHIP shares its people with HomePort",
                ready.SetupProblem is not null && ready.Snapshot is null ? First
                : ready.ReadProblem ?? (ready.Snapshot is null ? "Read SHIP's people and groups."
                    : !ready.Snapshot.HasTotals ? "SHIP needs an update before HomePort can follow it." : null)),
            new(ShipStepKind.Levels, "Choose which group gives which level",
                ready.Plan is null ? First
                : plan is null ? "Pick the SHIP group for Admins. HomePort doesn't guess that one."
                : plan.Levels.Any(l => l.Frozen) ? "A group is missing from SHIP's answer."
                : !ready.LevelsSaved ? "Save the levels." : null),
            new(ShipStepKind.LocalAccount, "A way in when SHIP is down", ready.HasLocalAccount ? null : "Make the Local account."),
            new(ShipStepKind.Sort, "Everybody matches one account",
                plan is null ? First : sorting > 0 ? $"{sorting} {(sorting == 1 ? "person needs" : "people need")} sorting out." : null)
            {
                Who = [.. sort.Select(r => $"{r.Name}: {r.Detail}{(r.Ambiguous ? " Until that's fixed, SHIP signs them in to no account." : null)}")],
            },
            new(ShipStepKind.Ticks, "Admins matched by user name are checked",
                plan is null ? First : ticks > 0 ? $"Tick {(ticks == 1 ? "the one Admin or Co-Admin" : $"the {ticks} Admins and Co-Admins")} you know to be the same person." : null)
            {
                Who = [.. unticked.Select(r => $"{r.Name} is {r.DisplayName ?? r.ShipName} in SHIP")],
            },
            new(ShipStepKind.Admins, "At least one Admin can sign in with SHIP",
                plan is null ? First
                : !admin && locked.Count > 0 ? $"The only Admins SHIP gives can't sign in now: {string.Join(", ", locked.Take(5))} {(locked.Count == 1 ? "is" : "are")} locked in SHIP or in HomePort. Unlock one, then read SHIP again."
                : !admin ? "Nobody in SHIP would be an Admin. Put somebody in the Admins' group in SHIP, or pick another group." : null)
            {
                WhoTitle = "These won't be an Admin any more:",
                Who = [.. leaving.Select(r => $"{r.Name}: {(r.After is null ? "loses access" : "gets a lower level")}{(r.Detail is null ? null : $". {r.Detail}")}")],
            },
            new(ShipStepKind.You, "You stay an Admin",
                ready.CallerIsLocal ? null : plan is null ? First
                : you?.After != GroupLevels.Admin ? "Your own account wouldn't be an Admin any more. Put yourself in the Admins' group in SHIP first." : null),
        ];
    }

    /// <summary>The same for the same preview, whatever order it came in.</summary>
    public static string Fingerprint(ShipPlan plan)
    {
        var text = string.Join('\n', plan.Rows
            .Select(r => $"{r.AccountId}|{r.ShipId}|{r.Outcome}|{r.Before}|{r.After}|{r.ByName}|{r.NameTaken}|{r.ShipName}")
            .Concat(plan.Levels.Select(l => $"{l.GroupId}|{l.ShipGroupId}|{l.Frozen}"))
            .Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Follows SHIP from now on. SHIP is read again and everything is checked again: only what was on the page
    /// (<paramref name="seen"/>, <paramref name="ticks"/>) happens. A backup is made first.
    /// </summary>
    public static async Task<AdminError?> TurnOnAsync(
        IServiceScopeFactory scopes, CurrentUser caller, TimeProvider time, string seen, IReadOnlySet<int> ticks, string? code, CancellationToken cancellationToken)
    {
        var (snapshot, issuer, problem) = await ShipDirectoryAdmin.ReadShipAsync(scopes, caller, cancellationToken);
        if (snapshot is null)
        {
            return new(StatusCodes.Status409Conflict, problem!);
        }

        async Task<AdminError?> CheckAsync(IServiceProvider services, CurrentUser admin)
        {
            if (admin.GroupId != GroupLevels.Admin || admin.IsScopedToken)
            {
                return ShipDirectoryAdmin.OnlyAdmins;
            }

            var db = services.GetRequiredService<HomePortDb>();
            var store = services.GetRequiredService<SettingsStore>();
            var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
            if (settings.On)
            {
                return new(StatusCodes.Status409Conflict, "HomePort already follows SHIP.");
            }

            var local = await ShipDirectoryAdmin.LocalStateAsync(db, store, issuer!, time.GetUtcNow().UtcDateTime, cancellationToken);
            var plan = ShipPlanner.Plan(snapshot, settings.Links, local.Accounts);
            if (Fingerprint(plan) != seen)
            {
                return new(StatusCodes.Status409Conflict, LooksDifferent);
            }

            var steps = Steps(new ShipReadiness(await ShipMode.SignInProblemAsync(db, issuer!, cancellationToken), null, snapshot, true, local.Accounts.Any(a => a.IsLocal), plan, ticks, admin.Id, local.Accounts.Any(a => a.Id == admin.Id && a.IsLocal)));
            return steps.Find(s => s.Todo is not null) is { } open ? new(StatusCodes.Status409Conflict, $"{open.Title}: {open.Todo}") : null;
        }

        // Confirmed before the backup: that can take a while, and a code typed by hand doesn't last.
        if (await AdminPage.RunAsCallerAsync(scopes, caller, time, async (services, admin) =>
                await CheckAsync(services, admin) ??
                await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, admin), "ship-on-code", cancellationToken)) is { } refused)
        {
            return refused;
        }

        string backup;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var (file, failed) = await BackupsAdmin.CreateBackupAsync(scope.ServiceProvider, caller, cancellationToken);
            if (failed is not null)
            {
                return failed;
            }

            backup = file!.Name;
        }

        // One write: the mode, the copy and everybody's level, so nobody signs in by the new rules with an old level. If any
        // of it fails, nothing happened.
        async Task<AdminError?> StartAsync() => await AdminPage.RunAsCallerAsync(scopes, caller, time, async (services, admin) =>
        {
            if (await CheckAsync(services, admin) is { } changed)
            {
                return changed;
            }

            var db = services.GetRequiredService<HomePortDb>();
            var store = services.GetRequiredService<SettingsStore>();
            var now = time.GetUtcNow().UtcDateTime;
            // From an earlier time it was on. "Before" is how things are now.
            foreach (var old in await db.ShipAccounts.ToListAsync(cancellationToken))
            {
                var user = await db.Users.FirstAsync(u => u.Id == old.UserId, cancellationToken);
                old.LastLossAt = null;
                // An account that works again isn't blocked by SHIP any more.
                old.BlockedReason = user.Disabled ? old.BlockedReason : null;
                // One SHIP had added, and that only turning it off had blocked, is still SHIP's.
                if (!old.Added || old.BlockedReason is null)
                {
                    ShipFollower.Remember(old, user);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            await ShipCopy.ClearAsync(db, cancellationToken);
            var copy = await ShipCopy.CompareAsync(db, snapshot, now, cancellationToken);
            await ShipCopy.WriteAsync(db, copy, cancellationToken);
            var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
            (settings.On, settings.Issuer) = (true, issuer);
            ShipCopy.RememberNested(settings, copy.Groups!);
            await store.SaveAsync(ShipDirectorySettings.Section, settings, cancellationToken);
            await store.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState { Issuer = issuer, Cursor = snapshot.Cursor, CursorAt = now, SnapshotAt = now }, cancellationToken);
            try
            {
                await ShipFollower.ApplyAsync(db, store, now, new ShipApproval([], ticks) { AllLosses = true }, cancellationToken);
            }
            catch (ShipFeedException exception)
            {
                return new(StatusCodes.Status409Conflict, exception.Message);
            }

            AdminAudit.Add(db, admin, time, OnAction, $"HomePort takes its users and groups from SHIP. Backup {backup} is from just before.");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        });

        try
        {
            return await StartAsync();
        }
        catch (Exception exception) when (exception is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await using var scope = scopes.CreateAsyncScope();
            LogNotStarted(scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ShipSwitch)), exception);
            return new(StatusCodes.Status500InternalServerError, "HomePort couldn't bring everybody up to date, so it still doesn't follow SHIP and nothing changed. HomePort's log says more.");
        }
    }

    /// <summary>Says yes to losses and matches that wait. Each only as it was on the page.</summary>
    public static async Task<AdminError?> ApproveAsync(IServiceProvider services, CurrentUser caller, TimeProvider time, ShipApproval approval, string? code, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return ShipDirectoryAdmin.OnlyAdmins;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        if (!await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return new(StatusCodes.Status409Conflict, "HomePort doesn't follow SHIP.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        ShipFollowing waiting;
        try
        {
            waiting = await ShipFollower.LookAsync(db, store, now, ShipApproval.None, cancellationToken);
        }
        catch (ShipFeedException exception)
        {
            return new(StatusCodes.Status409Conflict, exception.Message);
        }

        if (approval.Losses.Count + approval.Matches.Count == 0 ||
            approval.Losses.Any(l => !waiting.Held.Any(r => r.AccountId == l.UserId && r.After == l.After)) || approval.Matches.Any(m => !waiting.Matches.Any(r => r.AccountId == m)))
        {
            return new(StatusCodes.Status409Conflict, LooksDifferent);
        }

        if (approval.Losses.Any(l => l.UserId == caller.Id))
        {
            return new(StatusCodes.Status409Conflict, "One of these is your own account. Sign in with the Local account to do that.");
        }

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), "ship-approve-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        await ShipFollower.ApplyAsync(db, store, now, approval, cancellationToken);
        var names = waiting.Held.Where(r => approval.Losses.Any(l => l.UserId == r.AccountId)).Concat(waiting.Matches.Where(r => approval.Matches.Contains(r.AccountId!.Value))).Select(r => $"'{r.Name}'").ToList();
        AdminAudit.Add(db, caller, time, ApprovedAction, string.Join(", ", names.Take(30)) + (names.Count > 30 ? " and more" : null));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>What "Put back as before" would do. With <paramref name="apply"/>, it does it, for the ticked accounts too.</summary>
    public static async Task<List<ShipUndoRow>> UndoAsync(
        HomePortDb db, IReadOnlyList<Group> groups, IReadOnlySet<int> ticks, DateTime now, bool apply, CancellationToken cancellationToken)
    {
        var rows = new List<ShipUndoRow>();
        var followed = await db.ShipAccounts.ToListAsync(cancellationToken);
        var users = await db.Users.Where(u => !u.IsLocalAccount && db.ShipAccounts.Any(a => a.UserId == u.Id)).ToDictionaryAsync(u => u.Id, cancellationToken);
        foreach (var account in followed.Where(a => users.ContainsKey(a.UserId)).OrderBy(a => users[a.UserId].Username, StringComparer.OrdinalIgnoreCase))
        {
            var user = users[account.UserId];
            var name = user.Username;
            if (account.Added)
            {
                if (!user.Disabled)
                {
                    rows.Add(new ShipUndoRow(user.Id, name, "Came from SHIP, so it gets disabled.") { Disables = true });
                    if (apply)
                    {
                        (user.Disabled, account.BlockedReason) = (true, ShipReasons.TurnedOff);
                        await EndAsync(db, user, now, "disabled", cancellationToken);
                    }
                }

                continue;
            }

            var what = new List<string>();
            var level = account.BeforeGroupId is { } before && before != user.GroupId && groups.Any(g => g.Id == before) ? before : user.GroupId;
            if (level != user.GroupId)
            {
                what.Add($"{GroupLabels.Name(user.GroupId, groups)} becomes {GroupLabels.Name(level, groups)}");
                if (apply)
                {
                    db.AuditLog.Add(AdminAudit.MappedGroup(user, user.GroupId, level, "before SHIP", now));
                    (var from, user.GroupId) = (user.GroupId, level);
                    if (level < from && level <= GroupLevels.CoAdmin)
                    {
                        await db.SaveChangesAsync(cancellationToken);
                        await UserRules.RevokeSessionsAsync(db, user.Id, now, cancellationToken);
                        await db.Entry(user).ReloadAsync(cancellationToken);
                    }
                }
            }

            if (account.BeforeUsername is { } oldName && oldName != user.Username)
            {
                if (await UserIdentity.TakenByAsync(db, oldName, user.Id, cancellationToken) is not null)
                {
                    what.Add($"keeps this user name, because somebody else has \"{oldName}\" now");
                }
                else
                {
                    what.Add($"is called \"{oldName}\" again");
                    user.Username = apply ? oldName : user.Username;
                }
            }

            if (account.BeforeDisplayName != user.DisplayName)
            {
                what.Add("gets the old display name back");
                user.DisplayName = apply ? account.BeforeDisplayName : user.DisplayName;
            }

            if (account.BeforeEmail != user.Email)
            {
                if (account.BeforeEmail is { } oldEmail && await UserIdentity.TakenByAsync(db, oldEmail, user.Id, cancellationToken) is not null)
                {
                    what.Add("keeps this email address, because somebody else has the old one now");
                }
                else
                {
                    what.Add("gets the old email address back");
                    if (apply)
                    {
                        await UserRules.SetEmailAsync(db, user, account.BeforeEmail, cancellationToken);
                    }
                }
            }

            // Nobody matching at the start was HomePort's own doing. Every other reason is SHIP's word about the person.
            var blocked = user.Disabled && account is { BlockedReason: not null, BeforeDisabled: not true };
            var choice = blocked && account.BlockedReason != ShipReasons.Unmatched;
            if (blocked)
            {
                what.Add(!choice ? "can sign in again" : $"stays disabled: {ShipMode.Describe(account.BlockedReason!)}");
                if (apply && (!choice || ticks.Contains(user.Id)))
                {
                    (user.Disabled, account.BlockedReason) = (false, null);
                    db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.update", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, ["enabled"])}, as before SHIP" });
                }
            }

            // It didn't work when following SHIP was turned on.
            var disables = account.BeforeDisabled == true && !user.Disabled;
            if (disables)
            {
                what.Add("is disabled again");
            }

            if (what.Count > 0)
            {
                rows.Add(new ShipUndoRow(user.Id, name, $"{char.ToUpperInvariant(what[0][0])}{string.Join(", ", what)[1..]}.", choice) { Disables = disables });
            }

            if (apply)
            {
                await db.SaveChangesAsync(cancellationToken);
                if (disables)
                {
                    (user.Disabled, account.BlockedReason) = (true, ShipReasons.TurnedOff);
                    await EndAsync(db, user, now, "disabled", cancellationToken);
                }
            }
        }

        return rows;
    }

    /// <summary>Stops following SHIP. <paramref name="seen"/>: the accounts "Put back as before" listed, or null to keep everyone as they are.</summary>
    public static async Task<AdminError?> TurnOffAsync(
        IServiceProvider services, CurrentUser caller, TimeProvider time, IReadOnlyList<ShipUndoRow>? seen, IReadOnlySet<int> ticks, string? code, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return ShipDirectoryAdmin.OnlyAdmins;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
        if (!settings.On)
        {
            return new(StatusCodes.Status409Conflict, "HomePort already doesn't follow SHIP.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        var groups = await db.Groups.AsNoTracking().ToListAsync(cancellationToken);
        if (seen is not null && !(await UndoAsync(db, groups, ticks, now, false, cancellationToken)).SequenceEqual(seen))
        {
            return new(StatusCodes.Status409Conflict, LooksDifferent);
        }

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), "ship-off-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        settings.On = false;
        await store.SaveAsync(ShipDirectorySettings.Section, settings, cancellationToken);
        await store.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState(), cancellationToken);
        await ShipCopy.ClearAsync(db, cancellationToken);
        if (seen is not null)
        {
            await UndoAsync(db, groups, ticks, now, true, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            // Who stays blocked because of SHIP is remembered, so following it again brings them back when SHIP says so.
            await db.ShipAccounts.Where(a => a.BlockedReason == null || !db.Users.Any(u => u.Id == a.UserId && u.Disabled)).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            // Passwords count again, and an Admin's must never be a copy of a directory password.
            foreach (var account in await db.ShipAccounts.AsNoTracking().Where(a => a.BeforeGroupId != null).ToListAsync(cancellationToken))
            {
                var user = await db.Users.FirstAsync(u => u.Id == account.UserId, cancellationToken);
                if (user.GroupId <= GroupLevels.CoAdmin && user.GroupId < account.BeforeGroupId && user.PasswordFromDirectory == true)
                {
                    (user.PasswordHash, user.PasswordFromDirectory) = (null, null);
                }
            }
        }

        AdminAudit.Add(db, caller, time, OffAction, seen is null ? "Everyone stays as they are now" : "Everyone is put back as before");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static async Task EndAsync(HomePortDb db, User user, DateTime now, string what, CancellationToken cancellationToken)
    {
        db.AuditLog.Add(new AuditEntry { Time = now, Action = "user.update", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, [what])}, as before SHIP" });
        await db.SaveChangesAsync(cancellationToken);
        await UserRules.RevokeSessionsAsync(db, user.Id, now, cancellationToken);
        await db.Entry(user).ReloadAsync(cancellationToken);
    }

    [LoggerMessage(EventId = 788, Level = LogLevel.Error, Message = "SHIP directory: couldn't start following SHIP")]
    private static partial void LogNotStarted(ILogger logger, Exception exception);
}
