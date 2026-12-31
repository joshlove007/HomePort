using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Auth.DirectoryGroups;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// How a directory attribute refresh went: how many accounts changed, and whether it stopped early because the lookup
/// account's bind failed (<see cref="FailedBind"/>) or the directory settings changed meanwhile.
/// </summary>
internal sealed record DirectoryAttributeRefreshResult(int Updated, LdapBindStatus? FailedBind = null, bool DirectoryChanged = false)
{
    public bool Stopped => FailedBind is not null || DirectoryChanged;

    /// <summary>What the admin pages say after "Refresh linked accounts now".</summary>
    public string Message => FailedBind is { } status
        ? $"The lookup account couldn't search the directory ({status}), so the refresh stopped after {Updated} updated. Check the lookup account on the Sign-in page."
        : DirectoryChanged
            ? $"The directory settings changed while the refresh ran, so it stopped after {Updated} updated. Run it again to use the new settings."
            : $"Linked accounts checked; {Updated} updated.";
}

/// <summary>
/// Re-reads the mapped attributes and fills missing directory ids for enabled accounts linked to the configured directory,
/// with the lookup account, as part of the scheduled directory refresh (the one that refreshes directory photos, <c>/admin/profiles</c>) or when
/// an admin asks, and applies the directory group mapping (<see cref="DirectoryGroupSync"/>) when it's on. Like the
/// photo refresh it uses the settings read at its start and stops when they then name another
/// directory, and it stops at the first lookup the directory doesn't answer with success, so a stale lookup password
/// costs one failed bind (and nobody's group changes). Each account is looked up by the name its directory link holds, never by a name people typed.
/// </summary>
internal sealed partial class DirectoryAttributeRefresh(IServiceScopeFactory scopes, ILogger<DirectoryAttributeRefresh> logger)
{
    /// <summary>How many accounts changed, and whether the run stopped early. Missing ids are filled even without field mappings.</summary>
    public Task<DirectoryAttributeRefreshResult> RefreshAsync(CancellationToken cancellationToken) => RefreshAsync(false, cancellationToken);

    /// <summary>Only fills missing directory ids. Safe to call at startup, without changing mapped fields or groups.</summary>
    public Task<DirectoryAttributeRefreshResult> BackfillMissingAsync(CancellationToken cancellationToken) => RefreshAsync(true, cancellationToken);

    private async Task<DirectoryAttributeRefreshResult> RefreshAsync(bool idsOnly, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (!ldap.Enabled || !ldap.IsConfigured || string.IsNullOrWhiteSpace(ldap.BaseDn))
        {
            return new DirectoryAttributeRefreshResult(0);
        }

        // SHIP reads the same directory, and what it says counts.
        if (await ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken))
        {
            return new DirectoryAttributeRefreshResult(0);
        }

        var source = IdentitySources.ForDirectory(ldap);
        var mapsAttributes = !idsOnly && Enum.GetValues<IdentityField>().Any(source.Maps);
        var groupQuery = idsOnly ? null : ldap.Groups.Query(ldap);

        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && !l.User!.Disabled && !l.User!.DirectorySignInDisabled)
            .OrderBy(l => l.UserId)
            .Select(l => new { l.UserId, l.Subject, l.User!.Username, l.User!.DirectoryObjectId })
            .ToListAsync(cancellationToken);
        if (idsOnly || (!mapsAttributes && groupQuery is null))
        {
            links = links.Where(l => l.DirectoryObjectId is null).ToList();
        }
        if (links.Count == 0)
        {
            return new DirectoryAttributeRefreshResult(0);
        }

        var directory = services.GetRequiredService<LdapDirectory>();

        var updated = 0;
        foreach (var link in links)
        {
            var result = await directory.LookUpAsync(ldap, LookupName(link.Username, link.Subject), includePhoto: false, cancellationToken, groupQuery);
            if (result.Status != LdapBindStatus.Ok)
            {
                LogStopped(logger, result.Status);
                return new DirectoryAttributeRefreshResult(updated, FailedBind: result.Status);
            }

            var current = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
            if (!current.Enabled || PasswordSignIn.DirectoryIssuer(current) != issuer)
            {
                LogDirectoryChanged(logger);
                return new DirectoryAttributeRefreshResult(updated, DirectoryChanged: true);
            }

            if (result.Person is not { } person)
            {
                continue;
            }

            var changed = false;
            if (link.DirectoryObjectId is null)
            {
                changed = await DirectoryObjectIds.BackfillAsync(scopes, link.UserId, new IdentityLink(DirectoryIdentity.Provider, issuer, link.Subject),
                    person.DirectoryObjectId, logger, cancellationToken);
            }

            if (mapsAttributes && IdentityValues.FromDirectory(person, ldap.Attributes, ldap.AttributeDefaults) is { } values)
            {
                var applied = await IdentitySync.ApplyAsync(
                    scopes, link.UserId, DirectoryIdentity.Provider, new IdentityLink(DirectoryIdentity.Provider, issuer, link.Subject), values, logger, cancellationToken);
                changed |= applied is { Changed: true };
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
        return new DirectoryAttributeRefreshResult(updated);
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
