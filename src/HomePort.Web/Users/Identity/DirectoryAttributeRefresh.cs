using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// Re-reads the mapped attributes of every enabled account linked to the configured directory, with the lookup account,
/// as part of the scheduled directory refresh (the one that refreshes directory photos, <c>/admin/avatars</c>) or when
/// an admin asks. Like the photo refresh it uses the settings read at its start and stops when they then name another
/// directory, and it stops at the first lookup the directory doesn't answer with success, so a stale lookup password
/// costs one failed bind. Each account is looked up by the name its directory link holds, never by a name people typed.
/// </summary>
internal sealed partial class DirectoryAttributeRefresh(IServiceScopeFactory scopes, ILogger<DirectoryAttributeRefresh> logger)
{
    /// <summary>How many accounts changed; 0 when there's no directory or it maps nothing.</summary>
    public async Task<int> RefreshAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (!ldap.Enabled || !ldap.IsConfigured || string.IsNullOrWhiteSpace(ldap.BaseDn))
        {
            return 0;
        }

        var source = IdentitySources.ForDirectory(ldap);
        if (!Enum.GetValues<IdentityField>().Any(source.Maps))
        {
            return 0;
        }

        var issuer = source.Issuer!;
        var db = services.GetRequiredService<HomePortDb>();
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && !l.User!.Disabled)
            .OrderBy(l => l.UserId)
            .Select(l => new { l.UserId, l.Subject })
            .ToListAsync(cancellationToken);
        var directory = services.GetRequiredService<LdapDirectory>();

        var updated = 0;
        foreach (var link in links)
        {
            var result = await directory.LookUpAsync(ldap, link.Subject, includePhoto: false, cancellationToken);
            if (result.Status != LdapBindStatus.Ok)
            {
                LogStopped(logger, result.Status);
                return updated;
            }

            var current = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
            if (!current.Enabled || PasswordSignIn.DirectoryIssuer(current) != issuer)
            {
                LogDirectoryChanged(logger);
                return updated;
            }

            if (result.Person is not { } person || IdentityValues.FromDirectory(person, ldap.Attributes, ldap.AttributeDefaults) is not { } values)
            {
                continue;
            }

            var applied = await IdentitySync.ApplyAsync(
                scopes, link.UserId, DirectoryIdentity.Provider, new IdentityLink(DirectoryIdentity.Provider, issuer, link.Subject), values, logger, cancellationToken);
            updated += applied is { Changed: true } ? 1 : 0;
        }

        LogRefreshed(logger, links.Count, updated);
        return updated;
    }

    [LoggerMessage(EventId = 765, Level = LogLevel.Warning, Message = "Directory attribute refresh stopped: the lookup account's bind failed ({Status}). Check the lookup account on the sign-in settings page")]
    private static partial void LogStopped(ILogger logger, LdapBindStatus status);

    [LoggerMessage(EventId = 766, Level = LogLevel.Information, Message = "Directory attribute refresh stopped: the directory settings changed while it ran. The next run uses the new ones")]
    private static partial void LogDirectoryChanged(ILogger logger);

    [LoggerMessage(EventId = 767, Level = LogLevel.Information, Message = "Directory attribute refresh: {Accounts} linked accounts checked, {Updated} updated")]
    private static partial void LogRefreshed(ILogger logger, int accounts, int updated);
}
