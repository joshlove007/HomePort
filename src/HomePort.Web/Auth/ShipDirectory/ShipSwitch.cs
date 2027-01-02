using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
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
    Blocked,
    Admins,
    SecondStep,
    You,
}

/// <summary>One thing that must be right before HomePort can follow SHIP. <paramref name="Todo"/> is null when it is.</summary>
internal sealed record ShipStep(ShipStepKind Kind, string Title, string? Todo)
{
    /// <summary>The people it's about, each with what's wrong and what to do.</summary>
    public IReadOnlyList<string> Who { get; init; } = [];

    /// <summary>A line above <see cref="Who"/>, when the names alone don't say why they're there.</summary>
    public string? WhoTitle { get; init; }

    /// <summary>It's allowed, but whoever turns it on has to say that they know this (<see cref="ShipReadiness.Known"/>).</summary>
    public string? Warning { get; init; }

    /// <summary>What was on the page when somebody said they know it. With other people in it, it has to be said again.</summary>
    public string Key => string.Join('\n', [Kind.ToString(), Warning, .. Who]);
}

/// <summary>Who needs a second step (<paramref name="Rule"/>, the provider's setting), and the accounts that have a HomePort code.</summary>
internal sealed record ShipOnlyByCode(string Rule, IReadOnlySet<int> Codes);

/// <summary>The accounts somebody is signed in to at all, and those where that's in another way than with this SHIP.</summary>
internal sealed record ShipSignedIn(IReadOnlySet<int> Any, IReadOnlySet<int> Otherwise);

/// <summary>What the steps are judged on: the page's own state, or the one read again when turning it on.</summary>
internal sealed record ShipReadiness(string? SetupProblem, string? ReadProblem, ShipSnapshot? Snapshot, bool LevelsSaved, bool HasLocalAccount, ShipPlan? Plan, IReadOnlySet<int> Ticks, int? CallerId, bool CallerIsLocal)
{
    /// <summary>The warnings the caller said they know, each by its <see cref="ShipStep.Key"/>.</summary>
    public IReadOnlySet<string> Known { get; init; } = new HashSet<string>();

    /// <summary>Set when people need a second step and this SHIP can't be asked for one (<see cref="ShipMode.OnlyByCodeAsync"/>).</summary>
    public ShipOnlyByCode? OnlyByCode { get; init; }

    /// <summary>
    /// Whether SHIP gives this one access, but they couldn't sign in: they need a second step, SHIP can't be asked for one
    /// and they have no HomePort code. Not the ones who only get in with a tick they don't have.
    /// </summary>
    public bool IsKeptOut(ShipPlanRow row) =>
        OnlyByCode is { } only && row is { ShipId: not null, After: { } level, NeedsSorting: false } && Oidc.OidcAssurance.Requires(only.Rule, level) &&
        !(row.AccountId is { } id && only.Codes.Contains(id)) && (!row.NeedsTick || row.MustTick || Ticks.Contains(row.AccountId!.Value));
}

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

    public const string SomebodyChanged = "Somebody on this list has changed in SHIP, please look again.";

    /// <summary>What a step says while an earlier one has to be done first.</summary>
    public const string First = "First finish the steps above.";

    public static List<ShipStep> Steps(ShipReadiness ready)
    {
        // Without the Admins' group everybody would be somebody to look at, so nothing about people makes sense yet.
        var plan = ready.Plan?.Levels.Any(l => l.GroupId == GroupLevels.Admin) == true ? ready.Plan : null;
        var admins = plan?.Rows.Where(r => r.IsWorkingAdmin && (!r.NeedsTick || ready.Ticks.Contains(r.AccountId!.Value))).ToList() ?? [];
        var admin = admins.Count > 0;
        var sort = plan?.Rows.Where(r => r.NeedsSorting || r.Outcome == ShipOutcome.CantTell).ToList() ?? [];
        var sorting = sort.Count;
        var unticked = plan?.Rows.Where(r => r.MustTick && !ready.Ticks.Contains(r.AccountId!.Value)).ToList() ?? [];
        var ticks = unticked.Count;
        var locked = plan?.Rows.Where(r => r is { IsAdmin: true, Locked: true }).Select(r => r.Name).ToList() ?? [];
        // Without a tick these just stay blocked, so they're no reason to wait.
        var blocked = plan?.Rows.Where(r => r.IsOldAccount || r.IsBlockedNow).ToList() ?? [];
        var leaving = plan?.Rows.Where(r => r.IsLoss && r.Before == GroupLevels.Admin).ToList() ?? [];
        var you = plan?.Rows.FirstOrDefault(r => r.AccountId == ready.CallerId);
        var keptOut = plan?.Rows.Where(ready.IsKeptOut).OrderBy(r => r.After).ThenBy(r => r.AccountId is null).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList() ?? [];

        ShipStep Known(ShipStep step, string todo) => step.Todo is not null || step.Warning is null || ready.Known.Contains(step.Key) ? step : step with { Todo = todo };
        var youLocked = !ready.CallerIsLocal && you is { IsAdmin: true, Locked: true };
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
            .. blocked.Count == 0 ? Array.Empty<ShipStep>() :
            [
                new(ShipStepKind.Blocked, "Blocked and old accounts stay blocked, unless you tick them", null)
                {
                    Who = [.. blocked.Select(r => r.Name)],
                },
            ],
            new(ShipStepKind.Admins, "At least one Admin can sign in with SHIP",
                plan is null ? First
                : !admin && locked.Count > 0 ? $"The only Admins SHIP gives can't sign in now: {string.Join(", ", locked.Take(5))} {(locked.Count == 1 ? "is" : "are")} locked in SHIP or in HomePort. Unlock one, then read SHIP again."
                : !admin ? "Nobody in SHIP would be an Admin. Put somebody in the Admins' group in SHIP, or pick another group."
                : admins.TrueForAll(ready.IsKeptOut) ? "HomePort asks Admins for a second sign-in step, and this SHIP is too old to be asked for one, so no Admin would get in. " +
                    (admins.Exists(r => r.AccountId is not null) ? "Update SHIP, or have an Admin set up two-factor sign-in in HomePort first, under Account › Security." : "Update SHIP first.") : null)
            {
                WhoTitle = "These won't be an Admin any more:",
                Who = [.. leaving.Select(r => $"{r.Name}: {(r.After is null ? "loses access" : "gets a lower level")}{(r.Detail is null ? null : $". {r.Detail}")}")],
            },
            .. keptOut.Count == 0 ? Array.Empty<ShipStep>() :
            [
                Known(new(ShipStepKind.SecondStep, "People who need a second step", null)
                {
                    Warning = "HomePort asks them for a second sign-in step, and this SHIP is too old to be asked for one. Update SHIP, or they set one up themselves: in HomePort under Account › Security, or in SHIP if they have no HomePort account yet.",
                    WhoTitle = "Until then these may not get in:",
                    Who = [.. keptOut.Select(r => r.AccountId is null ? $"{r.Name} (no HomePort account yet)" : r.Name)],
                }, "Update SHIP and read it again, or tick that you know."),
            ],
            Known(new(ShipStepKind.You, "You stay an Admin",
                ready.CallerIsLocal ? null : plan is null ? First
                : you is { NeedsTick: true } && !ready.Ticks.Contains(ready.CallerId!.Value) ? "Tick your own account, or you'd be locked out."
                : you?.After != GroupLevels.Admin ? "Your own account wouldn't be an Admin any more. Put yourself in the Admins' group in SHIP first."
                : null)
            {
                Warning = youLocked ? "You're locked in SHIP. Once your sign-in here ends, you can't sign in again until you're unlocked there. Another Admin or the Local account still gets in." : null,
            }, "Get unlocked in SHIP and read SHIP again, or tick that you know."),
        ];
    }

    /// <summary>The same for the same preview, whatever order it came in.</summary>
    public static string Fingerprint(ShipPlan plan)
    {
        var text = string.Join('\n', plan.Rows
            .Select(r => $"{r.AccountId}|{r.ShipId}|{r.Outcome}|{r.Before}|{r.After}|{r.ByName}|{r.NameTaken}|{r.ShipName}|{r.NeedsTick}|{r.OnlyPutBack}")
            .Concat(plan.Levels.Select(l => $"{l.GroupId}|{l.ShipGroupId}|{l.Frozen}"))
            .Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Follows SHIP from now on. SHIP is read again and everything is checked again: only what was on the page
    /// (<paramref name="seen"/>, <paramref name="ticks"/>) happens. A backup is made first.
    /// </summary>
    public static async Task<AdminError?> TurnOnAsync(
        IServiceScopeFactory scopes, CurrentUser caller, TimeProvider time, string seen, IReadOnlySet<int> ticks, IReadOnlySet<string> known, string? code, CancellationToken cancellationToken)
    {
        var (snapshot, issuer, problem, _) = await ShipDirectoryAdmin.ReadShipAsync(scopes, caller, cancellationToken);
        if (snapshot is null)
        {
            return new(StatusCodes.Status409Conflict, problem!);
        }

        bool canAsk;
        await using (var scope = scopes.CreateAsyncScope())
        {
            canAsk = await ShipMode.CanAskSecondStepAsync(scope.ServiceProvider.GetRequiredService<OidcHttp>(), issuer!, cancellationToken);
        }

        // The ticks that were really asked for.
        HashSet<int> allowed = [];
        ShipPlan? agreed = null;
        async Task<AdminError?> CheckAsync(IServiceProvider services, CurrentUser admin)
        {
            if (admin.GroupId != GroupLevels.Admin || admin.IsScopedToken)
            {
                return ShipDirectoryAdmin.OnlyAdmins;
            }

            var db = services.GetRequiredService<HomePortDb>();
            var store = services.GetRequiredService<SettingsStore>();
            var settings = await ShipMode.StoredAsync(store, cancellationToken);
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

            agreed = plan;
            allowed = [.. plan.Rows.Where(r => r.NeedsTick && ticks.Contains(r.AccountId!.Value)).Select(r => r.AccountId!.Value)];
            var steps = Steps(new ShipReadiness(await ShipMode.SignInProblemAsync(db, issuer!, cancellationToken), null, snapshot, true, local.Accounts.Any(a => a.IsLocal), plan, ticks, admin.Id, local.Accounts.Any(a => a.Id == admin.Id && a.IsLocal))
            {
                Known = known,
                OnlyByCode = canAsk ? null : await ShipMode.OnlyByCodeAsync(db, issuer!, cancellationToken),
            });
            return steps.Find(s => s.Todo is not null) is { } open ? new(StatusCodes.Status409Conflict, $"{open.Title}: {open.Todo}") : null;
        }

        // Said before anybody confirms and a backup is made. It's what the lock below decides that counts.
        string dataPath;
        await using (var scope = scopes.CreateAsyncScope())
        {
            dataPath = scope.ServiceProvider.GetRequiredService<Hosting.HomePortOptions>().ResolvedDataPath;
        }

        using (var free = HoldImports(dataPath))
        {
            if (free is null)
            {
                return ImportRunning;
            }
        }

        // Confirmed before the backup: that can take a while, and a code typed by hand doesn't last.
        if (await AdminPage.RunAsCallerAsync(scopes, caller, time, async (services, admin) =>
                await CheckAsync(services, admin) ??
                await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, admin), ConfirmGroup.SignIn, "ship-on-code", cancellationToken)) is { } refused)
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
            // One that's disabled now is remembered as well, so enabling it by hand later doesn't give it to whoever has its name.
            foreach (var user in await db.Users.Where(u => u.Disabled && !u.IsLocalAccount && !db.ShipAccounts.Any(a => a.UserId == u.Id)).ToListAsync(cancellationToken))
            {
                db.ShipAccounts.Add(ShipFollower.Remember(new ShipAccount { UserId = user.Id }, user));
            }

            await db.SaveChangesAsync(cancellationToken);
            // From an earlier time it was on. "Before" is how things are now.
            foreach (var old in await db.ShipAccounts.ToListAsync(cancellationToken))
            {
                var user = await db.Users.FirstAsync(u => u.Id == old.UserId, cancellationToken);
                old.LastLossAt = null;
                // Whoever is blocked now stays blocked, whatever blocked them, unless they were ticked. An old account that was
                // nobody's in SHIP goes on waiting for somebody to say whose it is.
                old.BlockedReason = !user.Disabled ? null
                    : allowed.Contains(user.Id) ? old.BlockedReason ?? ShipReasons.TurnedOff
                    : old.ShipId is null ? old.BlockedReason : null;
                // One SHIP had added, and that only turning it off had blocked, is still SHIP's.
                if (!old.Added || old.BlockedReason is null)
                {
                    ShipFollower.Remember(old, user);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            // Before anybody's level changes: a new Admin's sessions end by that already.
            var signedOut = SignedOut(agreed!, allowed, await SignedInAsync(db, issuer!, now, cancellationToken), caller.Id);
            await ShipCopy.ClearAsync(db, cancellationToken);
            var copy = await ShipCopy.CompareAsync(db, snapshot, now, cancellationToken);
            await ShipCopy.WriteAsync(db, copy, cancellationToken);
            var settings = await ShipMode.StoredAsync(store, cancellationToken);
            (settings.On, settings.Issuer) = (true, issuer);
            ShipCopy.RememberNested(settings, copy.Groups!);
            await store.SaveAsync(ShipDirectorySettings.Section, settings, cancellationToken);
            await store.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState { Issuer = issuer, Cursor = snapshot.Cursor, CursorAt = now, SnapshotAt = now }, cancellationToken);
            // The preview was checked with who each one is in SHIP (Fingerprint), and it's that person who was ticked.
            List<ShipTick> ticked = [.. agreed!.Rows.Where(r => r.NeedsTick && allowed.Contains(r.AccountId!.Value)).Select(ShipTick.Of).OfType<ShipTick>()];
            try
            {
                await ShipFollower.ApplyAsync(db, store, now, new ShipApproval([], ticked) { AllLosses = true }, cancellationToken);
            }
            catch (ShipFeedException exception)
            {
                return new(StatusCodes.Status409Conflict, exception.Message);
            }

            await EndOtherSignInsAsync(db, issuer!, caller.SessionId, now, cancellationToken);
            AdminAudit.Add(db, admin, time, OnAction, string.Create(CultureInfo.InvariantCulture,
                $"HomePort takes its users and groups from SHIP. {signedOut} {(signedOut == 1 ? "person has" : "people have")} to sign in again. Backup {backup} is from just before."));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        });

        // An import could still bring accounts and sessions in after this ended the old ones.
        using var imports = HoldImports(dataPath);
        if (imports is null)
        {
            return ImportRunning;
        }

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

    private static readonly AdminError ImportRunning =
        new(StatusCodes.Status409Conflict, "An import from Organizr is running, so nothing changed. Try again when it has finished.");

    /// <summary>Keeps imports, from the page and from the command, from running until it's disposed. Null when one runs now.</summary>
    private static FileStream? HoldImports(string dataPath)
    {
        try
        {
            return OrganizrImport.AcquireLock(dataPath);
        }
        catch (ImportException)
        {
            return null;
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

        // One that isn't right any more stops all of it: whoever ticked them looks at the whole list again.
        if (approval.Matches.Any(t => waiting.Matches.Any(r => r.AccountId == t.UserId && r.ShipId != t.ShipId)))
        {
            return new(StatusCodes.Status409Conflict, SomebodyChanged);
        }

        if (approval.Losses.Count + approval.Matches.Count == 0 ||
            approval.Losses.Any(l => !waiting.Held.Any(r => r.AccountId == l.UserId && r.After == l.After)) || approval.Matches.Any(t => !waiting.Matches.Any(r => ShipTick.Of(r) == t)))
        {
            return new(StatusCodes.Status409Conflict, LooksDifferent);
        }

        if (approval.Losses.Any(l => l.UserId == caller.Id))
        {
            return new(StatusCodes.Status409Conflict, "One of these is your own account. Sign in with the Local account to do that.");
        }

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), ConfirmGroup.SignIn, "ship-approve-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        await ShipFollower.ApplyAsync(db, store, now, approval, cancellationToken);
        var names = waiting.Held.Where(r => approval.Losses.Any(l => l.UserId == r.AccountId)).Select(r => $"'{r.Name}'")
            .Concat(waiting.Matches.Where(approval.IsTicked).Select(r => $"'{r.Name}' is {r.ShipId} in SHIP")).ToList();
        AdminAudit.Add(db, caller, time, ApprovedAction, string.Join(", ", names.Take(30)) + (names.Count > 30 ? " and more" : null));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>What "Put back as before" would do. With <paramref name="by"/>, the Admin who asked for it, it does it, for the ticked accounts too.</summary>
    public static async Task<List<ShipUndoRow>> UndoAsync(
        HomePortDb db, IReadOnlyList<Group> groups, IReadOnlySet<int> ticks, DateTime now, CurrentUser? by, CancellationToken cancellationToken)
    {
        var apply = by is not null;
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
                if (await AccountLookup.TakenByAsync(db, oldName, user.Id, cancellationToken) is not null)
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
                if (account.BeforeEmail is { } oldEmail && await AccountLookup.TakenByAsync(db, oldEmail, user.Id, cancellationToken) is not null)
                {
                    what.Add("keeps this email address, because somebody else has the old one now");
                }
                else
                {
                    what.Add("gets the old email address back");
                    if (apply)
                    {
                        var changed = AdminEmailChanges.InEntry(user.Email, account.BeforeEmail);
                        await UserRules.SetEmailAsync(db, user, account.BeforeEmail, by, cancellationToken);
                        db.AuditLog.Add(new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = "user.attributes", Detail = $"{AdminAudit.Describe("User", user.Id, user.Username, [changed])}, as before SHIP" });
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
        IServiceProvider services, CurrentUser caller, TimeProvider time, IReadOnlyList<ShipUndoRow>? seen, IReadOnlySet<int> ticks, string? code, CancellationToken cancellationToken,
        RightsQuestion? agreed = null)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return ShipDirectoryAdmin.OnlyAdmins;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var settings = await ShipMode.StoredAsync(store, cancellationToken);
        if (!settings.On)
        {
            return new(StatusCodes.Status409Conflict, "HomePort already doesn't follow SHIP.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        var groups = await db.Groups.AsNoTracking().ToListAsync(cancellationToken);
        if (seen is not null && !(await UndoAsync(db, groups, ticks, now, by: null, cancellationToken)).SequenceEqual(seen))
        {
            return new(StatusCodes.Status409Conflict, LooksDifferent);
        }

        if (await OidcAdminRights.AfterFollowingAsync(db, store, cancellationToken) is { } rights && rights.Effect != agreed?.Effect)
        {
            return new(StatusCodes.Status409Conflict, OidcAdminActions.HeldChanged);
        }

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), ConfirmGroup.SignIn, "ship-off-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        settings.On = false;
        await store.SaveAsync(ShipDirectorySettings.Section, settings, cancellationToken);
        await store.SaveAsync(ShipDirectoryState.Section, new ShipDirectoryState(), cancellationToken);
        await store.SaveAsync(ShipRoleSettings.Section, new ShipRoleSettings(), cancellationToken);
        await ShipCopy.ClearAsync(db, cancellationToken);
        if (seen is not null)
        {
            await UndoAsync(db, groups, ticks, now, caller, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            // Who stays blocked because of SHIP is remembered, so the page can say why. And an
            // account nobody in SHIP had, so it never goes by itself to somebody new with its user name.
            await db.ShipAccounts.Where(a => a.ShipId != null && (a.BlockedReason == null || !db.Users.Any(u => u.Id == a.UserId && u.Disabled))).ExecuteDeleteAsync(cancellationToken);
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

    /// <summary>How long the Admin who turns it on may stay signed in without SHIP.</summary>
    public static readonly TimeSpan CallerKeeps = TimeSpan.FromDays(1);

    // Sessions that are nobody's sign-in with this SHIP. A provider's address can be changed, so its name alone says nothing:
    // the person must have been linked at this address when the session began.
    private static async Task<IQueryable<Session>> NotFromShipAsync(HomePortDb db, string issuer, CancellationToken cancellationToken)
    {
        var methods = (await ShipMode.ProviderIdsAtAsync(db, issuer, cancellationToken)).Select(OidcSessionInfo.MethodFor).ToList();
        return db.Sessions.Where(s => !s.Revoked && !s.User!.IsLocalAccount &&
            (s.Method == null || !methods.Contains(s.Method) || !db.ExternalLogins.Any(l => l.UserId == s.UserId && l.Issuer == issuer && l.Linked.AddMinutes(-1) <= s.Created)));
    }

    /// <summary>The accounts somebody is signed in to, for <see cref="SignedOut"/>.</summary>
    public static async Task<ShipSignedIn> SignedInAsync(HomePortDb db, string issuer, DateTime now, CancellationToken cancellationToken) => new(
        await db.Sessions.Where(s => !s.Revoked && s.Expires > now).Select(s => s.UserId).Distinct().ToHashSetAsync(cancellationToken),
        await (await NotFromShipAsync(db, issuer, cancellationToken)).Where(s => s.Expires > now).Select(s => s.UserId).Distinct().ToHashSetAsync(cancellationToken));

    /// <summary>Whether <see cref="TurnOnAsync"/> cuts this session of whoever turns it on to <see cref="CallerKeeps"/>.</summary>
    public static async Task<bool> IsCutAsync(HomePortDb db, string issuer, string? sessionId, CancellationToken cancellationToken) =>
        await (await NotFromShipAsync(db, issuer, cancellationToken)).AnyAsync(s => s.Id == sessionId, cancellationToken);

    /// <summary>
    /// How many people have to sign in again, with SHIP, once it's on. Not whoever turns it on, and not who can't: they lose
    /// access or are locked, and the page says that by itself.
    /// </summary>
    public static int SignedOut(ShipPlan plan, IReadOnlySet<int> ticks, ShipSignedIn signedIn, int? callerId) =>
        plan.Rows.Count(r => r is { Before: { } before, After: { } after, Locked: false, AccountId: { } id } && id != callerId && (!r.IsOldAccount || ticks.Contains(id)) &&
            (signedIn.Otherwise.Contains(id) || (signedIn.Any.Contains(id) && ShipFollower.EndsSessions(before, after))));

    // Any other way in could go on for as long as a session lasts, which can be a year.
    private static async Task EndOtherSignInsAsync(HomePortDb db, string issuer, string? keep, DateTime now, CancellationToken cancellationToken)
    {
        var others = await NotFromShipAsync(db, issuer, cancellationToken);
        var last = now + CallerKeeps;
        await others.Where(s => s.Id == keep && s.Expires > last).ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, last), cancellationToken);
        await others.Where(s => s.Id != keep).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        db.AccessChanged();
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
