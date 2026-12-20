using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// Re-reads the mapped attributes of every enabled account linked to the configured directory, with the lookup account,
/// as part of the scheduled directory refresh (the one that refreshes directory photos, <c>/admin/profiles</c>) or when
/// an admin asks, and applies the directory group mapping (<see cref="DirectoryGroupSync"/>) when it's on. Like the
/// photo refresh it uses the settings read at its start and stops when they then name another
/// directory, and it stops at the first lookup the directory doesn't answer with success, so a stale lookup password
/// costs one failed bind (and nobody's group changes). Each account is looked up by the name its directory link holds, never by a name people typed.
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
        var mapsAttributes = Enum.GetValues<IdentityField>().Any(source.Maps);
        var groupQuery = ldap.Groups.Query(ldap);
        if (!mapsAttributes && groupQuery is null)
        {
            return 0;
        }

        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && !l.User!.Disabled)
            .OrderBy(l => l.UserId)
            .Select(l => new { l.UserId, l.Subject, l.User!.Username })
            .ToListAsync(cancellationToken);
        var directory = services.GetRequiredService<LdapDirectory>();

        var updated = 0;
        foreach (var link in links)
        {
            var result = await directory.LookUpAsync(ldap, LookupName(link.Username, link.Subject), includePhoto: false, cancellationToken, groupQuery);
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

            if (result.Person is not { } person)
            {
                continue;
            }

            var changed = false;
            if (mapsAttributes && IdentityValues.FromDirectory(person, ldap.Attributes, ldap.AttributeDefaults) is { } values)
            {
                var applied = await IdentitySync.ApplyAsync(
                    scopes, link.UserId, DirectoryIdentity.Provider, new IdentityLink(DirectoryIdentity.Provider, issuer, link.Subject), values, logger, cancellationToken);
                changed = applied is { Changed: true };
            }

            // The refresh never refuses anyone: "no match means no sign-in" only applies when they sign in.
            if (groupQuery is not null)
            {
                try
                {
                    await using var groupScope = scopes.CreateAsyncScope();
                    var decision = DirectoryGroupMapper.Decide(ldap.Groups, person.Groups);
                    changed |= await DirectoryGroupSync.ApplyAsync(
                        groupScope.ServiceProvider.GetRequiredService<HomePortDb>(), ldap.Groups, link.UserId, new IdentityLink(DirectoryIdentity.Provider, issuer, link.Subject),
                        expectedStamp: null, decision, time.GetUtcNow().UtcDateTime, logger, cancellationToken) is not null;
                }
                catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
                {
                    LogGroupsFailed(logger, exception, link.UserId);
                }
            }

            updated += changed ? 1 : 0;
        }

        LogRefreshed(logger, links.Count, updated);
        return updated;
    }

    /// <summary>
    /// The name to look an account up by. A link holds the name cut to 200 characters, which for a longer name could be
    /// another entry's whole name; an account whose link is its own user name is looked up by that full name instead. The
    /// stored subject only ever confirms the link.
    /// </summary>
    internal static string LookupName(string username, string subject) =>
        PasswordSignIn.IsOwnDirectoryName(username, subject) ? PasswordSignIn.NormalizeUsername(username) : subject;

    [LoggerMessage(EventId = 765, Level = LogLevel.Warning, Message = "Directory attribute refresh stopped: the lookup account's bind failed ({Status}). Check the lookup account on the sign-in settings page")]
    private static partial void LogStopped(ILogger logger, LdapBindStatus status);

    [LoggerMessage(EventId = 766, Level = LogLevel.Information, Message = "Directory attribute refresh stopped: the directory settings changed while it ran. The next run uses the new ones")]
    private static partial void LogDirectoryChanged(ILogger logger);

    [LoggerMessage(EventId = 767, Level = LogLevel.Information, Message = "Directory attribute refresh: {Accounts} linked accounts checked, {Updated} updated")]
    private static partial void LogRefreshed(ILogger logger, int accounts, int updated);

    [LoggerMessage(EventId = 775, Level = LogLevel.Warning, Message = "Directory refresh couldn't apply the group mapping to user {UserId}; they keep their group")]
    private static partial void LogGroupsFailed(ILogger logger, Exception exception, int userId);
}
