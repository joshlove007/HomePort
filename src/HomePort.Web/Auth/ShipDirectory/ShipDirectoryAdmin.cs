using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>What the preview compares SHIP with: HomePort's accounts and the ways people sign in with a typed password.</summary>
internal sealed record ShipLocalState(IReadOnlyList<ShipPlanAccount> Accounts, bool DirectoryPasswords, bool Jellyfin, bool JellyfinQuickConnect, bool Seerr);

/// <summary>A level link as the page has it. <paramref name="AcceptMissing"/>: the Admin says the missing groups inside it were taken out on purpose.</summary>
internal sealed record ShipLinkChoice(int GroupId, Guid ShipGroupId, bool AcceptMissing = false);

/// <summary>Reading for and saving on Admin, "Users and groups from SHIP". Only the level links are ever written, never an account.</summary>
internal static class ShipDirectoryAdmin
{
    public const string LinksAction = "oidc.ship-levels";

    public static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only Admins can choose which SHIP groups give a HomePort level.");

    /// <summary>The HomePort groups a SHIP group can stand for. "Anyone signed in" isn't a level somebody has.</summary>
    public static bool CanLink(int groupId) => groupId != GroupLevels.AnySignedIn;

    /// <summary>Reads SHIP for an Admin, or says why not.</summary>
    public static async Task<(ShipSnapshot? Snapshot, string? Issuer, string? Problem)> ReadShipAsync(IServiceScopeFactory scopes, CurrentUser caller, CancellationToken cancellationToken)
    {
        // Asked again here: a page stays open for as long as its connection.
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return (null, null, OnlyAdmins.Message);
        }

        await using var scope = scopes.CreateAsyncScope();
        var (target, missing) = await ShipFeedTarget.FindAsync(scope.ServiceProvider, cancellationToken);
        if (target is null)
        {
            return (null, null, missing);
        }

        try
        {
            return (await scope.ServiceProvider.GetRequiredService<ShipFeed>().ReadSnapshotAsync(target, cancellationToken), target.Issuer, null);
        }
        catch (ShipFeedException exception)
        {
            return (null, target.Issuer, exception.Message);
        }
    }

    public static async Task<ShipLocalState> LocalStateAsync(HomePortDb db, SettingsStore store, string issuer, DateTime now, CancellationToken cancellationToken)
    {
        var links = (await db.ExternalLogins.AsNoTracking().Where(l => l.Issuer == issuer).Select(l => new { l.UserId, l.Subject }).ToListAsync(cancellationToken))
            .ToLookup(l => l.UserId, l => l.Subject);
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
                u.IdentifiersTrusted,
                u.DirectoryObjectId,
                u.IsLocalAccount,
                OwnPassword = u.PasswordHash != null && u.PasswordFromDirectory != true,
            })
            .ToListAsync(cancellationToken);
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var jellyfin = await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        var seerr = await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
        return new ShipLocalState(
            [
                .. users.Select(u => new ShipPlanAccount(u.Id, u.Username, u.PrincipalName, u.Email, u.GroupId, u.Disabled, u.IdentifiersTrusted, u.OwnPassword,
                    ShipIds(u.DirectoryObjectId, links[u.Id]), [.. tokens[u.Id]], u.IsLocalAccount)),
            ],
            ldap.UsedForSignIn, jellyfin.Enabled, jellyfin.QuickConnectForOidc, seerr.Enabled);
    }

    /// <summary>
    /// The links to plan with: what's chosen on the page, with the groups that were inside each when it was saved. A
    /// link to another group starts afresh, and so does one whose missing groups the Admin accepts.
    /// </summary>
    public static List<ShipLevelLink> Draft(ShipDirectorySettings saved, IEnumerable<ShipLinkChoice> choices, ShipSnapshot snapshot) =>
        [
            .. choices.Select(choice =>
            {
                var before = saved.Links.FirstOrDefault(l => l.GroupId == choice.GroupId && l.ShipGroupId == choice.ShipGroupId);
                var known = before?.Nested ?? [];
                return new ShipLevelLink
                {
                    GroupId = choice.GroupId,
                    ShipGroupId = choice.ShipGroupId,
                    Name = before?.Name,
                    Nested = choice.AcceptMissing ? [.. known.Where(n => snapshot.Groups.ContainsKey(n.Id))] : known,
                };
            }),
        ];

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
        var groupIds = (await db.Groups.AsNoTracking().Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet();
        if (choices.Any(c => !groupIds.Contains(c.GroupId) || !CanLink(c.GroupId)) || choices.DistinctBy(c => c.GroupId).Count() != choices.Count)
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

        if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), "ship-levels-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        var next = new ShipDirectorySettings { Issuer = issuer };
        foreach (var draft in Draft(saved, choices, snapshot).OrderBy(l => l.GroupId))
        {
            var (state, _) = ShipPlanner.Resolve(snapshot, draft);
            // Without its own group nothing inside can be seen, so what was saved stays as it is.
            draft.Nested = state.GroupMissing ? draft.Nested : [.. state.Nested, .. state.MissingInside];
            draft.Name = state.Name;
            next.Links.Add(draft);
        }

        await store.SaveAsync(ShipDirectorySettings.Section, next, cancellationToken);
        AdminAudit.Add(db, caller, time, LinksAction, next.Links.Count == 1 ? "1 level linked to a SHIP group" : $"{next.Links.Count} levels linked to SHIP groups");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);

    // SHIP's subject is the directory's objectGUID, the same id a directory sign-in stores.
    private static List<Guid> ShipIds(Guid? directoryId, IEnumerable<string> subjects) =>
        [.. subjects.Select(s => Guid.TryParse(s, out var id) ? id : (Guid?)null).Append(directoryId).OfType<Guid>().Distinct()];
}
