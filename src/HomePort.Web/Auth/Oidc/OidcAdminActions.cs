using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The single sign-on admin pages' changes, checked on the server. Which providers HomePort trusts, who may sign in and
/// which group they get decide who becomes what in HomePort, so only Admins may change them. Co-Admins can view the
/// settings and choose the sign-in page's auto-redirect. An admin page stays open as long as its connection, so every
/// change first re-reads the caller from the database: their session must still be active (not revoked or expired,
/// the account not locked or disabled) and their current group high enough.
/// </summary>
internal static class OidcAdminActions
{
    public const string NotAllowed = "Your session has ended or you may no longer change these settings. Reload the page.";
    public const string AdminOnly = "Only Admins can change this.";
    public const string GlobalAdminOnly = "Only Admins can change who can sign in, which group people get and how groups are mapped.";
    public const string AdminGroupsAdminOnly = "Only Admins can map people to the Admin or Co-Admin group.";

    /// <summary>The caller's group as it is now, or null when their session is no longer active.</summary>
    public static async Task<int?> CurrentGroupAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken) =>
        caller.SessionId is { } sessionId && await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is { } session && session.UserId == caller.Id
            ? session.GroupId
            : null;

    public static async Task<bool> IsAdminAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken) =>
        await CurrentGroupAsync(db, caller, now, cancellationToken) == GroupLevels.Admin;

    /// <summary>Saves the global settings, or returns why not. Co-Admins may only change the auto-redirect choice.</summary>
    public static async Task<string?> SaveGlobalAsync(HomePortDb db, SettingsStore store, CurrentUser caller, DateTime now, OidcSettings submitted, CancellationToken cancellationToken)
    {
        var group = await CurrentGroupAsync(db, caller, now, cancellationToken);
        if (group is not { } current || !GroupLevels.Allows(current, GroupLevels.CoAdmin))
        {
            return NotAllowed;
        }

        if (current == GroupLevels.Admin)
        {
            await store.SaveAsync(OidcSettings.Section, submitted, cancellationToken);
            return null;
        }

        var stored = await store.GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken);
        if (GrantsAdminGroups(submitted) && !SameTargets(stored, submitted))
        {
            return AdminGroupsAdminOnly;
        }

        if (PrivilegeChanged(stored, submitted))
        {
            return GlobalAdminOnly;
        }

        stored.AutoRedirect = submitted.AutoRedirect;
        stored.AutoRedirectProvider = submitted.AutoRedirectProvider;
        await store.SaveAsync(OidcSettings.Section, stored, cancellationToken);
        return null;
    }

    /// <summary>Saves a provider's settings and client secret (as <see cref="SecretStore.ApplyAsync"/> takes it), Admins only.</summary>
    public static async Task<string?> SaveProviderAsync(
        HomePortDb db, SettingsStore store, SecretStore secrets, CurrentUser caller, DateTime now, string providerId, OidcProviderSettings submitted, string? secret, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(db, caller, now, cancellationToken))
        {
            return AdminOnly;
        }

        await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), submitted, cancellationToken);
        await secrets.ApplyAsync(OidcProviderSettings.SecretName(providerId), secret ?? string.Empty, cancellationToken);
        return null;
    }

    /// <summary>Makes a new Entra certificate (the old one stops working once Entra only knows the new one), Admins only.</summary>
    public static async Task<string?> CreateEntraCertificateAsync(HomePortDb db, EntraCertificate certificates, CurrentUser caller, DateTime now, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(db, caller, now, cancellationToken))
        {
            return AdminOnly;
        }

        certificates.Create();
        return null;
    }

    /// <summary>Removes a link. Anyone may remove their own; only Admins someone else's.</summary>
    public static async Task<string?> RemoveLinkAsync(HomePortDb db, CurrentUser caller, DateTime now, int linkId, CancellationToken cancellationToken)
    {
        if (await CurrentGroupAsync(db, caller, now, cancellationToken) is not { } group)
        {
            return NotAllowed;
        }

        var link = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Id == linkId, cancellationToken);
        if (link is null)
        {
            return null;
        }

        if (link.UserId != caller.Id && group != GroupLevels.Admin)
        {
            return AdminOnly;
        }

        db.ExternalLogins.Remove(link);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static bool GrantsAdminGroups(OidcSettings settings) =>
        (settings.DefaultGroupId is { } group && GroupLevels.Allows(group, GroupLevels.CoAdmin)) ||
        (settings.GroupMappings ?? []).Values.Any(id => GroupLevels.Allows(id, GroupLevels.CoAdmin));

    private static bool SameTargets(OidcSettings stored, OidcSettings submitted) =>
        stored.DefaultGroupId == submitted.DefaultGroupId && SameMappings(stored.GroupMappings, submitted.GroupMappings);

    private static bool PrivilegeChanged(OidcSettings stored, OidcSettings submitted) =>
        stored.Enabled != submitted.Enabled ||
        stored.AutoCreateUsers != submitted.AutoCreateUsers ||
        stored.LinkExistingUsers != submitted.LinkExistingUsers ||
        stored.DefaultGroupId != submitted.DefaultGroupId ||
        stored.GroupClaim != submitted.GroupClaim ||
        stored.GroupMappingMode != submitted.GroupMappingMode ||
        stored.UpdateGroupsOnLogin != submitted.UpdateGroupsOnLogin ||
        !SameMappings(stored.GroupMappings, submitted.GroupMappings);

    private static bool SameMappings(Dictionary<string, int>? a, Dictionary<string, int>? b)
    {
        a ??= [];
        b ??= [];
        return a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var id) && id == pair.Value);
    }
}
