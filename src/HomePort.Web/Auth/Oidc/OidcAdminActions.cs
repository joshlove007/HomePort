using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The single sign-on admin pages' changes, checked on the server. Which providers HomePort trusts, who may sign in and
/// which group they get decide who becomes what in HomePort, so only Admins (group 0, read from the database at the
/// time of the change) may change them. Co-Admins can view the settings and choose the sign-in page's auto-redirect.
/// </summary>
internal static class OidcAdminActions
{
    public const string AdminOnly = "Only Admins can change this.";
    public const string GlobalAdminOnly = "Only Admins can change who can sign in, which group people get and how groups are mapped.";
    public const string AdminGroupsAdminOnly = "Only Admins can map people to the Admin or Co-Admin group.";

    public static async Task<bool> IsAdminAsync(HomePortDb db, int? userId, CancellationToken cancellationToken) =>
        userId is { } id && await db.Users.AsNoTracking().AnyAsync(u => u.Id == id && u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked, cancellationToken);

    /// <summary>Saves the global settings, or returns why not. Co-Admins may only change the auto-redirect choice.</summary>
    public static async Task<string?> SaveGlobalAsync(HomePortDb db, SettingsStore store, int? callerId, OidcSettings submitted, CancellationToken cancellationToken)
    {
        if (await IsAdminAsync(db, callerId, cancellationToken))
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
        HomePortDb db, SettingsStore store, SecretStore secrets, int? callerId, string providerId, OidcProviderSettings submitted, string? secret, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(db, callerId, cancellationToken))
        {
            return AdminOnly;
        }

        await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), submitted, cancellationToken);
        await secrets.ApplyAsync(OidcProviderSettings.SecretName(providerId), secret ?? string.Empty, cancellationToken);
        return null;
    }

    /// <summary>Makes a new Entra certificate (the old one stops working once Entra only knows the new one), Admins only.</summary>
    public static async Task<string?> CreateEntraCertificateAsync(HomePortDb db, EntraCertificate certificates, int? callerId, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(db, callerId, cancellationToken))
        {
            return AdminOnly;
        }

        certificates.Create();
        return null;
    }

    /// <summary>Removes a link. Anyone may remove their own; only Admins someone else's.</summary>
    public static async Task<string?> RemoveLinkAsync(HomePortDb db, int? callerId, int linkId, CancellationToken cancellationToken)
    {
        var link = await db.ExternalLogins.FirstOrDefaultAsync(l => l.Id == linkId, cancellationToken);
        if (link is null)
        {
            return null;
        }

        if (link.UserId != callerId && !await IsAdminAsync(db, callerId, cancellationToken))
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
