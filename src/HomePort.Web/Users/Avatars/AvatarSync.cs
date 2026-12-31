using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users.Avatars;

/// <summary>How a directory photo refresh went: pictures changed, and whether it stopped early (a failed lookup bind, changed settings), or why nothing was looked up at all (<paramref name="NotRun"/>, a sentence).</summary>
internal sealed record DirectoryPhotoRefresh(int Updated, bool Stopped, string? NotRun = null);

internal enum AvatarOutcome
{
    /// <summary>The user now has the new picture.</summary>
    Updated,

    /// <summary>They already had exactly this picture.</summary>
    Unchanged,

    /// <summary>Their own picture stays (overwriting is off), or it changed while the new one was being stored.</summary>
    Kept,
}

/// <summary>
/// Copies profile pictures from where people sign in (docs/spec/auth-and-sso.md §8): the directory photo after an LDAP
/// sign-in (read as the person during the sign-in, else with the lookup account); for single sign-on the Microsoft Graph photo (Entra) or the provider's <c>picture</c> claim, else the
/// directory photo when <see cref="AvatarSettings.FromDirectory"/> is on; and everyone's directory photo on a schedule.
/// Each run gets its own database scope, so it never touches the sign-in's tracked entities.
/// </summary>
internal sealed partial class AvatarSync(IServiceScopeFactory scopes, AvatarFiles files, ILogger<AvatarSync> logger)
{
    /// <summary>The most a sign-in waits for its picture.</summary>
    private static readonly TimeSpan SignInBudget = TimeSpan.FromSeconds(15);

    private const string OidcMethodPrefix = "oidc:";

    /// <summary>The signed-in hook. Never throws for a picture it can't get; the sign-in carries on regardless.</summary>
    public async Task OnSignedInAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        if (!settings.Sync)
        {
            return;
        }

        var picture = signIn.ProviderTokens.GetValueOrDefault("picture");
        var db = services.GetRequiredService<HomePortDb>();
        // Nothing to fetch for a picture that would be kept anyway (ApplyAsync checks again before writing).
        if (!settings.Overwrite && !await IsReplaceableAsync(db, signIn.User.Id, picture, cancellationToken))
        {
            LogSynced(logger, signIn.User.Id, signIn.Method, AvatarOutcome.Kept);
            return;
        }

        byte[]? photo;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(SignInBudget);
            try
            {
                photo = await FetchAsync(services, signIn, settings, picture, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                LogTimedOut(logger, signIn.User.Id);
                return;
            }
        }

        if (photo is not null)
        {
            var outcome = await ApplyAsync(db, signIn.User.Id, photo, picture, settings.Overwrite, cancellationToken);
            LogSynced(logger, signIn.User.Id, signIn.Method, outcome);
            if (outcome == AvatarOutcome.Updated)
            {
                // The compat cookie, issued by an earlier hook, carries the picture's URL; the old file may be gone now.
                await CompatSession.ReissueAsync(signIn.Http, signIn.User.Id, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Re-reads the directory photo of every enabled user whose directory name is vouched for (<see cref="LookupNames"/>)
    /// with the lookup account. Returns how many pictures changed; 0 when sync is off or there's no directory. The whole
    /// run uses the directory settings read at its start, and stops when they then name another directory (or it's
    /// turned off): names linked to one directory mustn't be looked up in another. It also stops at the first lookup
    /// the directory doesn't answer with success, so a stale lookup password costs one failed bind, not one per user
    /// (which could lock the account).
    /// </summary>
    public async Task<int> RefreshDirectoryPhotosAsync(CancellationToken cancellationToken) => (await RefreshPhotosAsync(cancellationToken)).Updated;

    /// <summary>
    /// <see cref="RefreshDirectoryPhotosAsync"/>, also saying whether it stopped early because the lookup account's bind
    /// failed or the directory settings changed, so the rest of the scheduled refresh doesn't try the same bind again.
    /// </summary>
    internal async Task<DirectoryPhotoRefresh> RefreshPhotosAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (!ldap.Enabled || !ldap.IsConfigured || string.IsNullOrWhiteSpace(ldap.BaseDn))
        {
            return new DirectoryPhotoRefresh(0, Stopped: false, "No photos were checked: HomePort has no directory to read them from. Set one up on Admin > Sign-in first.");
        }

        if (!settings.Sync)
        {
            return new DirectoryPhotoRefresh(0, Stopped: false, "No photos were checked: copying profile pictures is off. Turn on \"Copy profile pictures when people sign in\" and save first.");
        }

        var db = services.GetRequiredService<HomePortDb>();
        var directory = services.GetRequiredService<LdapDirectory>();
        var users = await db.Users.AsNoTracking()
            .Where(u => !u.Disabled && !u.DirectorySignInDisabled)
            .OrderBy(u => u.Id)
            .Select(u => new { u.Id, u.Username, u.Email, u.IdentifiersTrusted })
            .ToListAsync(cancellationToken);
        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var linkedNames = (await db.ExternalLogins.AsNoTracking()
                .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer)
                .Select(l => new { l.UserId, l.Subject })
                .ToListAsync(cancellationToken))
            .GroupBy(l => l.UserId)
            .ToDictionary(g => g.Key, g => g.First().Subject);
        // One read of the group images for the whole run (they only matter while overwriting is off).
        IReadOnlyList<string?> groupImages = settings.Overwrite ? [] : await GroupImagesAsync(db, cancellationToken);

        var updated = 0;
        foreach (var user in users)
        {
            var names = LookupNames(linkedNames.GetValueOrDefault(user.Id), user.IdentifiersTrusted, user.Username, user.Email);
            if (names.Count == 0 || (!settings.Overwrite && !await IsReplaceableAsync(db, user.Id, null, cancellationToken, groupImages)))
            {
                continue;
            }

            var (photo, bindStatus) = await DirectoryPhotoAsync(directory, ldap, names, cancellationToken);
            if (bindStatus != LdapBindStatus.Ok)
            {
                LogRefreshStopped(logger, bindStatus);
                return new DirectoryPhotoRefresh(updated, Stopped: true);
            }

            var current = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
            if (!current.Enabled || PasswordSignIn.DirectoryIssuer(current) != issuer)
            {
                LogRefreshDirectoryChanged(logger);
                return new DirectoryPhotoRefresh(updated, Stopped: true);
            }

            if (photo is not null && await ApplyAsync(db, user.Id, photo, null, settings.Overwrite, cancellationToken, groupImages) == AvatarOutcome.Updated)
            {
                updated++;
            }
        }

        LogRefreshed(logger, users.Count, updated);
        return new DirectoryPhotoRefresh(updated, Stopped: false);
    }

    /// <summary>
    /// Gives the user <paramref name="photo"/> as their synced picture if the overwrite rules allow it. The write only
    /// happens if their picture is still what was checked, so a picture they upload meanwhile wins. Pass
    /// <paramref name="groupImages"/> when already read; otherwise they're read only if the rules need them.
    /// </summary>
    public async Task<AvatarOutcome> ApplyAsync(
        HomePortDb db, int userId, byte[] photo, string? providerPicture, bool overwrite, CancellationToken cancellationToken, IReadOnlyList<string?>? groupImages = null)
    {
        var row = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Image }).FirstOrDefaultAsync(cancellationToken);
        if (row is null || AvatarFiles.Sniff(photo) is null)
        {
            return AvatarOutcome.Kept;
        }

        var current = row.Image;
        if (AvatarFiles.IsSynced(current) && current!.EndsWith("?v=" + AvatarFiles.Version(photo), StringComparison.Ordinal) && files.LocalFileExists(current))
        {
            return AvatarOutcome.Unchanged;
        }

        if (!overwrite && !await IsReplaceableImageAsync(db, current, providerPicture, groupImages, cancellationToken))
        {
            return AvatarOutcome.Kept;
        }

        var reference = await files.SaveAsync(photo, upload: false, cancellationToken);
        if (reference is null)
        {
            return AvatarOutcome.Kept;
        }

        var changed = await db.Users
            .Where(u => u.Id == userId && u.Image == current)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, reference), cancellationToken);
        if (changed == 0)
        {
            files.Delete(reference);
            return AvatarOutcome.Kept;
        }

        await files.DeleteIfUnusedAsync(db, current, cancellationToken);
        return AvatarOutcome.Updated;
    }

    /// <summary>Whether the user's current picture may be replaced without overwriting (false when there's no such user).</summary>
    private async Task<bool> IsReplaceableAsync(HomePortDb db, int userId, string? providerPicture, CancellationToken cancellationToken, IReadOnlyList<string?>? groupImages = null)
    {
        var row = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Image }).FirstOrDefaultAsync(cancellationToken);
        return row is not null && await IsReplaceableImageAsync(db, row.Image, providerPicture, groupImages, cancellationToken);
    }

    // The group images are only read when the other rules don't already decide.
    private async Task<bool> IsReplaceableImageAsync(HomePortDb db, string? current, string? providerPicture, IReadOnlyList<string?>? groupImages, CancellationToken cancellationToken) =>
        AvatarRules.IsReplaceableWhateverTheGroups(current, providerPicture, files.LocalFileExists) ||
        AvatarRules.IsGroupImage(current, groupImages ?? await GroupImagesAsync(db, cancellationToken));

    private static async Task<IReadOnlyList<string?>> GroupImagesAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await db.Groups.AsNoTracking().Where(g => g.Image != null && g.Image != string.Empty).Select(g => g.Image).ToListAsync(cancellationToken);

    private static async Task<byte[]?> FetchAsync(IServiceProvider services, SignInEvent signIn, AvatarSettings settings, string? picture, CancellationToken cancellationToken)
    {
        if (signIn.Method == PasswordSignIn.LdapMethod)
        {
            // The sign-in already read the photo as the person (a two-factor challenge keeps it until the code is
            // entered); the lookup account is only a fallback, for when that read wasn't possible or was dropped.
            if (DirectoryPhoto.Take(signIn.Http) is { } own)
            {
                return own.Photo is not null && AvatarFiles.Sniff(own.Photo) is not null ? own.Photo : null;
            }

            return await LookupAccountPhotoAsync(services, signIn.User.Id, cancellationToken);
        }

        if (!signIn.Method.StartsWith(OidcMethodPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var http = services.GetRequiredService<AvatarHttp>();
        byte[]? photo = null;
        if (signIn.ProviderTokens.TryGetValue("graph", out var accessToken) && !string.IsNullOrEmpty(accessToken))
        {
            photo = await http.GetGraphPhotoAsync(accessToken, cancellationToken);
        }

        if (photo is null && Gravatar.Visible(picture, settings.Gravatar) is { } address && !string.IsNullOrWhiteSpace(address))
        {
            var providerHost = await ProviderHostAsync(services.GetRequiredService<SettingsStore>(), signIn.Method[OidcMethodPrefix.Length..], cancellationToken);
            photo = await http.DownloadPictureAsync(address, providerHost, cancellationToken);
        }

        if (photo is null && settings.FromDirectory)
        {
            photo = await LookupAccountPhotoAsync(services, signIn.User.Id, cancellationToken);
        }

        return photo;
    }

    /// <summary>
    /// The names the lookup account may search the directory for on a user's behalf: the login name of their link to the
    /// current directory (the directory vouched for it at sign-in), else their user name and email while those are
    /// trusted (set by the directory, an import or an admin). Names people typed for themselves are never used, or
    /// anyone could take a colleague's name and get their photo. Empty means don't look. A link holds its name cut to
    /// 200 characters, which for a longer name could be another entry's whole name, so a link that is the account's own
    /// user name is looked up by that full name (<see cref="DirectoryAttributeRefresh.LookupName"/>).
    /// </summary>
    internal static IReadOnlyList<string> LookupNames(string? linkedSubject, bool identifiersTrusted, string username, string? email)
    {
        if (!string.IsNullOrWhiteSpace(linkedSubject))
        {
            return [DirectoryAttributeRefresh.LookupName(username, linkedSubject)];
        }

        if (!identifiersTrusted || string.IsNullOrWhiteSpace(username))
        {
            return [];
        }

        return !string.IsNullOrWhiteSpace(email) && !email.EndsWith("@placeholder.eml", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(email, username, StringComparison.OrdinalIgnoreCase)
            ? [username, email]
            : [username];
    }

    /// <summary>One user's directory photo read with the lookup account, names and lookup in the directory as configured now.</summary>
    private static async Task<byte[]?> LookupAccountPhotoAsync(IServiceProvider services, int userId, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Username, u.Email, u.IdentifiersTrusted, u.DirectorySignInDisabled }).FirstOrDefaultAsync(cancellationToken);
        if (user is null || user.DirectorySignInDisabled)
        {
            return null;
        }

        var linked = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == userId && l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer)
            .Select(l => l.Subject)
            .FirstOrDefaultAsync(cancellationToken);
        var names = LookupNames(linked, user.IdentifiersTrusted, user.Username, user.Email);
        return (await DirectoryPhotoAsync(services.GetRequiredService<LdapDirectory>(), ldap, names, cancellationToken)).Photo;
    }

    /// <summary>
    /// The first photo found for <paramref name="names"/> with the lookup account in the directory <paramref name="ldap"/>
    /// describes (null when there's none or it isn't a usable image), and how the last bind went. Stops at the first
    /// bind that isn't a success.
    /// </summary>
    private static async Task<(byte[]? Photo, LdapBindStatus Status)> DirectoryPhotoAsync(LdapDirectory directory, LdapSettings ldap, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var result = new LdapBindResult(LdapBindStatus.Ok);
        foreach (var name in names)
        {
            result = await directory.GetPhotoAsync(ldap, name, cancellationToken);
            if (result.Status != LdapBindStatus.Ok || result.Person?.Photo is not null)
            {
                break;
            }
        }

        var photo = result.Person?.Photo;
        return (photo is not null && AvatarFiles.Sniff(photo) is not null ? photo : null, result.Status);
    }

    /// <summary>The host of the provider's discovery URL: a picture there may be on a private address (an identity provider on the LAN).</summary>
    private static async Task<string?> ProviderHostAsync(SettingsStore store, string providerId, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        return OidcPresets.Find(providerId) is { } preset &&
               Uri.TryCreate(preset.DiscoveryUrlFor(config.GetProvider(preset.Id)), UriKind.Absolute, out var discovery)
            ? discovery.HostName()
            : null;
    }

    [LoggerMessage(EventId = 710, Level = LogLevel.Information, Message = "Profile picture for user {UserId} after a {Method} sign-in: {Outcome}")]
    private static partial void LogSynced(ILogger logger, int userId, string method, AvatarOutcome outcome);

    [LoggerMessage(EventId = 711, Level = LogLevel.Warning, Message = "Profile picture for user {UserId} took too long to fetch; skipped")]
    private static partial void LogTimedOut(ILogger logger, int userId);

    [LoggerMessage(EventId = 713, Level = LogLevel.Warning, Message = "Directory photo refresh stopped: the lookup account's bind failed ({Status}). Check the lookup account on the sign-in settings page")]
    private static partial void LogRefreshStopped(ILogger logger, LdapBindStatus status);

    [LoggerMessage(EventId = 714, Level = LogLevel.Information, Message = "Directory photo refresh stopped: the directory settings changed while it ran. The next run uses the new ones")]
    private static partial void LogRefreshDirectoryChanged(ILogger logger);

    [LoggerMessage(EventId = 712, Level = LogLevel.Information, Message = "Directory photo refresh: {Users} users checked, {Updated} pictures updated")]
    private static partial void LogRefreshed(ILogger logger, int users, int updated);
}
