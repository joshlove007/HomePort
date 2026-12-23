using HomePort.Data;
using HomePort.Web.SelfService;

namespace HomePort.Web.Auth;

/// <summary>
/// LDAP / Active Directory as a sign-in backend (docs/spec/auth-and-sso.md §2.2): bind as
/// <c>prefix + username + suffix</c> with the person's own password, then read their email. Directory problems are
/// logged and count as "not accepted", so <c>both</c> falls back to the local password.
/// </summary>
internal sealed partial class LdapDirectory(LdapGateway gateway, SecretStore secrets, ILogger<LdapDirectory> logger)
{
    /// <summary>
    /// The person's directory details (photo included, read as the person themselves) when the directory described by
    /// <paramref name="ldap"/> accepts the password, otherwise no person, with how the directory answered
    /// (<see cref="LdapBindStatus.Failed"/> when it wasn't asked). The caller passes the settings it read, so the bind and
    /// whatever the caller does with the result (links, account checks) refer to the same directory even if the settings
    /// change meanwhile.
    /// </summary>
    public async Task<LdapSignIn> SignInAsync(LdapSettings ldap, string username, string password, CancellationToken cancellationToken)
    {
        // An empty password is an "unauthenticated bind", which many servers answer with success.
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password) || !ldap.IsConfigured)
        {
            return new LdapSignIn(null, LdapBindStatus.Failed);
        }

        var bindName = ldap.UserPrefix + username + ldap.UserSuffix;
        // Active Directory also says when the password expires, read here while bound as the person (never later, and
        // never with the lookup account). Other directories have no such attribute.
        var activeDirectory = ldap.DirectoryType is not ("openLdap" or "freeIpa");
        IReadOnlyList<string> attributes = activeDirectory ? [.. ldap.AttributeNames(), PasswordExpiry.Attribute] : ldap.AttributeNames();
        var lookup = string.IsNullOrWhiteSpace(ldap.BaseDn) && !bindName.Contains('=', StringComparison.Ordinal)
            ? null
            : new LdapLookup(
                bindName.Contains('=', StringComparison.Ordinal) ? bindName : null, username, ldap.BaseDn, IncludePhoto: true, attributes, ldap.Groups.Query(ldap));

        var result = await gateway.BindAsync(ldap, bindName, password, lookup, cancellationToken);
        switch (result.Status)
        {
            case LdapBindStatus.Ok:
                return new LdapSignIn(
                    result.Person ?? new LdapPerson(null, null, null), result.Status, activeDirectory ? PasswordExpiry.FromDirectory(result.Person?.Values) : null);
            case LdapBindStatus.InvalidCredentials:
                return new LdapSignIn(null, result.Status);
            default:
                LogDirectoryError(logger, result.Status, result.Error);
                return new LdapSignIn(null, result.Status);
        }
    }

    /// <summary>
    /// The person's directory photo (<c>thumbnailPhoto</c> or <c>jpegPhoto</c>), read with the bind account (anonymously
    /// when none is set, which Active Directory refuses by default). Null when there's no photo, no such person, or no
    /// LDAP backend (<see cref="LdapBindResult.Person"/>); <see cref="LdapBindResult.Status"/> tells a refused or
    /// unanswered bind apart, so callers can stop instead of retrying a bad lookup password. A directory sign-in reads the
    /// photo as the person instead, see <see cref="DirectoryPhoto"/>. The caller passes the settings it read
    /// (<paramref name="ldap"/>), so all its lookups go to the same directory even if the settings change meanwhile.
    /// </summary>
    public Task<LdapBindResult> GetPhotoAsync(LdapSettings ldap, string username, CancellationToken cancellationToken) =>
        LookUpAsync(ldap, username, includePhoto: true, cancellationToken);

    /// <summary>
    /// One person's entry read with the bind account, like <see cref="GetPhotoAsync"/>, with the attributes the identity
    /// mapping names (<see cref="LdapSettings.AttributeNames"/>), the photo only when <paramref name="includePhoto"/> and
    /// their groups only when <paramref name="groups"/> says so.
    /// </summary>
    public async Task<LdapBindResult> LookUpAsync(LdapSettings ldap, string username, bool includePhoto, CancellationToken cancellationToken, LdapGroupQuery? groups = null)
        => await LookUpAsync(ldap, username, includePhoto, unique: false, cancellationToken, groups);

    /// <summary>A lookup that must identify exactly one entry, used when a trusted email is a fallback for a linked account.</summary>
    public Task<LdapBindResult> LookUpUniqueAsync(LdapSettings ldap, string username, CancellationToken cancellationToken, LdapGroupQuery? groups = null) =>
        LookUpAsync(ldap, username, includePhoto: false, unique: true, cancellationToken, groups);

    private async Task<LdapBindResult> LookUpAsync(LdapSettings ldap, string username, bool includePhoto, bool unique, CancellationToken cancellationToken, LdapGroupQuery? groups = null)
    {
        if (!ldap.Enabled || !ldap.IsConfigured || string.IsNullOrWhiteSpace(ldap.BaseDn) || string.IsNullOrWhiteSpace(username))
        {
            return new LdapBindResult(LdapBindStatus.Failed, "No LDAP backend for photos");
        }

        var bindPassword = await secrets.GetAsync(LdapSettings.BindPasswordSecret, cancellationToken) ?? string.Empty;
        var lookup = new LdapLookup(null, username, ldap.BaseDn, includePhoto, ldap.AttributeNames(), groups, unique);
        var result = await gateway.BindAsync(ldap, ldap.BindUsername.Trim(), bindPassword, lookup, cancellationToken);
        if (result.Status != LdapBindStatus.Ok)
        {
            LogDirectoryError(logger, result.Status, result.Error);
        }

        return result;
    }

    /// <summary>
    /// Binds with the bind account (anonymously when there is none), for the connection test. <paramref name="bindPassword"/>
    /// overrides the stored one unless it's null or the mask (<see cref="SecretStore.KeepsStored"/>, as saving reads it).
    /// </summary>
    public async Task<LdapBindResult> TestConnectionAsync(LdapSettings ldap, CancellationToken cancellationToken, string? bindPassword = null)
    {
        if (SecretStore.KeepsStored(bindPassword))
        {
            bindPassword = await secrets.GetAsync(LdapSettings.BindPasswordSecret, cancellationToken) ?? string.Empty;
        }

        return await gateway.BindAsync(ldap, ldap.BindUsername.Trim(), bindPassword, null, cancellationToken);
    }

    /// <summary>Binds as <c>prefix + username + suffix</c>, for the "test a sign-in" button.</summary>
    public Task<LdapBindResult> TestLoginAsync(LdapSettings ldap, string username, string password, CancellationToken cancellationToken) =>
        gateway.BindAsync(ldap, ldap.UserPrefix + username + ldap.UserSuffix, password, null, cancellationToken);

    [LoggerMessage(EventId = 410, Level = LogLevel.Warning, Message = "LDAP backend didn't answer normally ({Status}): {Error}")]
    private static partial void LogDirectoryError(ILogger logger, LdapBindStatus status, string? error);
}

/// <summary>
/// A directory sign-in: the person when the directory accepted the password, and how it answered.
/// <see cref="PasswordExpires"/>: when Active Directory said the password expires (UTC), null for never or unknown.
/// </summary>
internal sealed record LdapSignIn(LdapPerson? Person, LdapBindStatus Status, DateTime? PasswordExpires = null);
