using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>What the preview compares SHIP with: HomePort's accounts and the ways people sign in with a typed password.</summary>
internal sealed record ShipLocalState(IReadOnlyList<ShipPlanAccount> Accounts, bool DirectoryPasswords, bool Jellyfin, bool JellyfinQuickConnect, bool Seerr);

/// <summary>
/// A level link as the page has it. <paramref name="Accepted"/>: the missing groups the Admin was shown and says were
/// taken out on purpose. Any other one that's missing still freezes the level.
/// </summary>
internal sealed record ShipLinkChoice(int GroupId, Guid ShipGroupId, IReadOnlyList<Guid>? Accepted = null);

/// <summary>Reading for and saving on Admin, "Users and groups from SHIP". Only the level links are ever written, never an account.</summary>
internal static class ShipDirectoryAdmin
{
    public const string LinksAction = "oidc.ship-levels";

    public static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only Admins can choose which SHIP groups give a HomePort level.");

    /// <summary>The HomePort groups a SHIP group can stand for. "Anyone signed in" isn't a level somebody has.</summary>
    public static bool CanLink(int groupId) => groupId != GroupLevels.AnySignedIn;

    /// <summary>Reads SHIP for an Admin, or says why not.</summary>
    public static async Task<(ShipSnapshot? Snapshot, string? Issuer, string? Problem, ShipFeedFailure? Failure)> ReadShipAsync(IServiceScopeFactory scopes, CurrentUser caller, CancellationToken cancellationToken, string? ship = null)
    {
        // Asked again here: a page stays open for as long as its connection.
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return (null, null, OnlyAdmins.Message, null);
        }

        await using var scope = scopes.CreateAsyncScope();
        var (target, missing) = await ShipFeedTarget.FindAsync(scope.ServiceProvider, cancellationToken, ship);
        if (target is null)
        {
            return (null, null, missing, null);
        }

        try
        {
            return (await scope.ServiceProvider.GetRequiredService<ShipFeed>().ReadSnapshotAsync(target, cancellationToken), target.Issuer, null, null);
        }
        catch (ShipFeedException exception)
        {
            return (null, target.Issuer, exception.Message, exception.Failure);
        }
    }

    public static async Task<ShipLocalState> LocalStateAsync(HomePortDb db, SettingsStore store, string issuer, DateTime now, CancellationToken cancellationToken)
    {
        // Links of SHIP's own provider count under any address: the ids are the directory's, not the address's.
        var provider = ShipSignIn.Find(await OidcConfig.LoadAsync(store, cancellationToken), await ShipSignIn.AddressesAsync(db, store, cancellationToken))?.Id ?? OidcPresets.Ship;
        var links = (await db.ExternalLogins.AsNoTracking()
                .Where(l => l.Issuer == issuer || l.Provider == provider || l.Provider == OidcPresets.Ship)
                .Select(l => new { l.UserId, l.Subject, Current = l.Issuer == issuer })
                .ToListAsync(cancellationToken))
            .ToLookup(l => (l.UserId, l.Current), l => l.Subject);
        var tokens = (await db.ApiTokens.AsNoTracking().Where(t => t.Revoked == null && t.Expires > now).Select(t => new { t.UserId, t.Name }).ToListAsync(cancellationToken))
            .ToLookup(t => t.UserId, t => t.Name);
        var users = await db.Users.AsNoTracking()
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.PrincipalName,
                u.Email,
                u.GroupId,
                u.Disabled,
                u.Locked,
                u.LastLogin,
                u.IdentifiersTrusted,
                u.DirectoryObjectId,
                u.IsLocalAccount,
                OwnPassword = u.PasswordHash != null && u.PasswordFromDirectory != true,
            })
            .ToListAsync(cancellationToken);
        var following = (await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On;
        var followed = await db.ShipAccounts.AsNoTracking().ToDictionaryAsync(a => a.UserId, cancellationToken);
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var jellyfin = await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        var seerr = await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
        return new ShipLocalState(
            [
                .. users.Select(u => new ShipPlanAccount(u.Id, u.Username, u.PrincipalName, u.Email, u.GroupId, u.Disabled, u.IdentifiersTrusted, u.OwnPassword,
                    ShipIds(links[(u.Id, true)]), [.. tokens[u.Id]], u.IsLocalAccount)
                {
                    DirectoryId = u.DirectoryObjectId,
                    // Who HomePort followed them as before counts like an earlier sign-in.
                    OldShipIds = followed.GetValueOrDefault(u.Id)?.ShipId is { } known ? [.. ShipIds(links[(u.Id, false)]).Append(known).Distinct()] : ShipIds(links[(u.Id, false)]),
                    FollowedAs = followed.GetValueOrDefault(u.Id)?.ShipId,
                    WasUnmatched = followed.TryGetValue(u.Id, out var before) && before.ShipId is null,
                    Locked = u.Locked,
                    LastSignIn = u.LastLogin,
                    AsksBack = u.Disabled && !following,
                    OnlyPutBack = u.Disabled && !following && followed.GetValueOrDefault(u.Id) is { Added: true, BlockedReason: ShipReasons.TurnedOff },
                    BlockedByShip = u.Disabled && followed.GetValueOrDefault(u.Id)?.BlockedReason is not null,
                }),
            ],
            ldap.UsedForSignIn, jellyfin.Enabled, jellyfin.QuickConnectForOidc, seerr.Enabled);
    }

    /// <summary>
    /// The links to plan with: what's chosen on the page, with the groups that were inside each when it was saved, also
    /// when it was saved for another level. A link to another group starts afresh. Only the missing groups the Admin accepted are left out.
    /// </summary>
    public static List<ShipLevelLink> Draft(ShipDirectorySettings saved, IEnumerable<ShipLinkChoice> choices, ShipSnapshot snapshot) =>
        [
            .. choices.Select(choice =>
            {
                var before = Saved(saved, choice.ShipGroupId);
                var known = before?.Nested ?? [];
                return new ShipLevelLink
                {
                    GroupId = choice.GroupId,
                    ShipGroupId = choice.ShipGroupId,
                    Name = before?.Name,
                    Nested = [.. known.Where(n => snapshot.Groups.ContainsKey(n.Id) || choice.Accepted?.Contains(n.Id) != true)],
                };
            }),
        ];

    /// <summary>
    /// The groups whose name says which level they're for, such as "HomePort Users", for the levels that have none. Never
    /// for Admins: an Admin picks that one.
    /// </summary>
    public static List<ShipLinkChoice> Suggest(ShipSnapshot snapshot, IReadOnlyCollection<int> openLevels, IReadOnlyCollection<Guid> used)
    {
        var names = snapshot.Groups.Values.Where(g => !g.Hidden && !used.Contains(g.Id))
            .ToLookup(g => string.Concat(g.Name!.Where(char.IsAsciiLetter)).ToLowerInvariant(), g => g.Id);
        return
        [
            .. new (int Level, string Name)[] { (GroupLevels.CoAdmin, "homeportcoadmin"), (GroupLevels.User, "homeportuser"), (GroupLevels.Guest, "homeportguest") }
                .Where(l => openLevels.Contains(l.Level))
                .Select(l => (l.Level, Ids: names[l.Name].Concat(names[l.Name + "s"]).ToList()))
                // Two with the same name: only a person can tell.
                .Where(l => l.Ids.Count == 1)
                .Select(l => new ShipLinkChoice(l.Level, l.Ids[0])),
        ];
    }

    /// <summary>
    /// The groups saved inside a level's group that SHIP no longer mentions, which an Admin may accept as taken out on
    /// purpose. None while the level's own group is missing, and none that SHIP itself still says is inside a group.
    /// </summary>
    public static List<ShipNestedGroup> CanAccept(ShipDirectorySettings saved, Guid shipGroupId, ShipSnapshot snapshot) =>
        Saved(saved, shipGroupId) is { } link && snapshot.Groups.ContainsKey(shipGroupId)
            ? [.. link.Nested.Where(n => !snapshot.Groups.ContainsKey(n.Id) && !snapshot.Groups.Values.Any(g => g.MemberGroups.Contains(n.Id))).DistinctBy(n => n.Id)]
            : [];

    // What was inside a group belongs to that group, whichever level it gave. A group is only ever linked to one level.
    private static ShipLevelLink? Saved(ShipDirectorySettings saved, Guid shipGroupId) => saved.Links.FirstOrDefault(l => l.ShipGroupId == shipGroupId);

    /// <summary>Whether <paramref name="accepted"/> is nothing, or exactly the groups that can be accepted now.</summary>
    public static bool StillAccepted(IReadOnlyCollection<Guid> accepted, IEnumerable<ShipNestedGroup> missing) =>
        accepted.Count == 0 || missing.Select(n => n.Id).ToHashSet().SetEquals(accepted);

    /// <summary>
    /// Saves the level links with the groups inside each, as <paramref name="snapshot"/> (what the Admin was looking at)
    /// has them. A group that has gone missing stays remembered until the Admin accepts it.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser caller, TimeProvider time, ShipSnapshot snapshot, string issuer, IReadOnlyList<ShipLinkChoice> choices, string? code,
        CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return OnlyAdmins;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var saved = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
        var groups = await db.Groups.AsNoTracking().ToListAsync(cancellationToken);
        if (choices.Any(c => !groups.Exists(g => g.Id == c.GroupId) || !CanLink(c.GroupId)) || choices.DistinctBy(c => c.GroupId).Count() != choices.Count)
        {
            return Invalid("Pick HomePort groups that exist, each once.");
        }

        if (choices.DistinctBy(c => c.ShipGroupId).Count() != choices.Count)
        {
            return Invalid("Each SHIP group can stand for only one level.");
        }

        // A link that was saved before stays, also while SHIP doesn't list its group: that's what freezes the level.
        if (choices.Any(c => !snapshot.Groups.ContainsKey(c.ShipGroupId) && !saved.Links.Any(l => l.GroupId == c.GroupId && l.ShipGroupId == c.ShipGroupId)))
        {
            return Invalid("SHIP doesn't list one of these groups any more. Read SHIP again and pick another.");
        }

        // The Admin's word covers the groups they were shown, not whatever is missing by now.
        if (choices.Any(c => c.Accepted is { } accepted && !StillAccepted(accepted, CanAccept(saved, c.ShipGroupId, snapshot))))
        {
            return new(StatusCodes.Status409Conflict, "The missing groups aren't the ones you ticked any more. Read SHIP again and check which ones are missing.");
        }

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), ConfirmGroup.SignIn, "ship-levels-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        var next = new ShipDirectorySettings { On = saved.On, Issuer = issuer };
        foreach (var draft in Draft(saved, choices, snapshot).OrderBy(l => l.GroupId))
        {
            var (state, _) = ShipPlanner.Resolve(snapshot, draft);
            // Without its own group nothing inside can be seen, so what was saved stays as it is.
            draft.Nested = state.GroupMissing ? draft.Nested : [.. state.Nested, .. state.MissingInside];
            draft.Name = state.Name;
            next.Links.Add(draft);
        }

        await store.SaveAsync(ShipDirectorySettings.Section, next, cancellationToken);
        foreach (var detail in AuditDetails(saved, next, choices, groups))
        {
            AdminAudit.Add(db, caller, time, LinksAction, detail);
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Every level with its group before and after, what changed first, over more than one entry when it doesn't fit in one.</summary>
    internal static List<string> AuditDetails(ShipDirectorySettings before, ShipDirectorySettings after, IReadOnlyList<ShipLinkChoice> choices, IReadOnlyList<Group> groups)
    {
        const int most = 2000;
        var lines = new List<(bool Changed, string Text)>();
        foreach (var level in before.Links.Concat(after.Links).Select(l => l.GroupId).Distinct().Order())
        {
            var (old, now) = (before.Links.FirstOrDefault(l => l.GroupId == level), after.Links.FirstOrDefault(l => l.GroupId == level));
            var accepted = now is null || Saved(before, now.ShipGroupId) is not { } inside ? []
                : inside.Nested.Where(n => choices.Any(c => c.GroupId == level && c.Accepted?.Contains(n.Id) == true)).Select(n => $"{Describe(n.Name, n.Id)} accepted as taken out").ToList();
            var same = old?.ShipGroupId == now?.ShipGroupId;
            var text = $"{Clip(GroupLabels.Name(level, groups))}: {(same ? $"still {Describe(now)}" : $"{Describe(old)} → {Describe(now)}")}";
            lines.Add((!same || accepted.Count > 0, text));
            lines.AddRange(accepted.Select(line => (true, $"{Clip(GroupLabels.Name(level, groups))}: {line}")));
        }

        var entries = new List<string>();
        foreach (var (_, text) in lines.OrderByDescending(l => l.Changed))
        {
            if (entries.Count > 0 && entries[^1].Length + text.Length + 2 <= most)
            {
                entries[^1] += "; " + text;
            }
            else
            {
                entries.Add(text);
            }
        }

        return entries.Count == 0 ? ["No level is linked"] : entries;
    }

    private static string Describe(ShipLevelLink? link) => link is null ? "no group" : Describe(link.Name, link.ShipGroupId);

    private static string Describe(string? name, Guid id) => name is null ? $"group {id}" : $"\"{Clip(name)}\" ({id})";

    // SHIP's own text, so one long or odd name can't push the rest out of the log.
    private static string Clip(string text)
    {
        var clean = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c == '"' ? '\'' : c));
        return clean.Length <= 64 ? clean : clean[..(char.IsHighSurrogate(clean[63]) ? 63 : 64)] + "…";
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);

    // SHIP's subject is the directory's objectGUID, the same id a directory sign-in stores.
    private static List<Guid> ShipIds(IEnumerable<string> subjects) =>
        [.. subjects.Select(s => Guid.TryParse(s, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct()];
}
