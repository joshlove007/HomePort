using System.DirectoryServices.Protocols;
using System.Net;

namespace HomePort.Web.Auth;

internal enum LdapBindStatus
{
    Ok,
    InvalidCredentials,
    Unreachable,
    Failed,
}

/// <summary>What to read after a successful bind: the entry at <see cref="Dn"/>, or a search for <see cref="LoginName"/> under <see cref="BaseDn"/>.</summary>
internal sealed record LdapLookup(string? Dn, string? LoginName, string BaseDn, bool IncludePhoto);

/// <summary><see cref="PhotoRead"/>: the photo attributes were asked for, so a null <see cref="Photo"/> means the person has none.</summary>
internal sealed record LdapPerson(string? Email, string? DisplayName, byte[]? Photo, bool PhotoRead = false);

/// <summary><see cref="Error"/> is the directory's own message (never contains the password).</summary>
internal sealed record LdapBindResult(LdapBindStatus Status, string? Error = null, LdapPerson? Person = null);

/// <summary>
/// The only code that talks to the directory, through System.DirectoryServices.Protocols: one connection, one bind,
/// optionally one lookup. Tests replace it with a fake (registered in DI), which is why its method is virtual.
/// </summary>
internal class LdapGateway
{
    private const int InvalidCredentialsCode = 49;
    private const int ServerDownCode = 81;
    private const int TimeoutCode = 85;
    private const int ConnectErrorCode = 91;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Binds as <paramref name="name"/> (anonymously when empty) and, if asked, reads one person's attributes.</summary>
    public virtual Task<LdapBindResult> BindAsync(LdapSettings settings, string name, string password, LdapLookup? lookup, CancellationToken cancellationToken) =>
        Task.Run(() => Bind(settings, name, password, lookup), cancellationToken);

    private static LdapBindResult Bind(LdapSettings settings, string name, string password, LdapLookup? lookup)
    {
        var (hosts, port, useSsl) = settings.Endpoints();
        if (hosts.Length == 0)
        {
            return new LdapBindResult(LdapBindStatus.Unreachable, "No LDAP host is configured");
        }

        try
        {
            using var connection = new LdapConnection(new LdapDirectoryIdentifier(hosts, port, fullyQualifiedDnsHostName: false, connectionless: false));
            connection.Timeout = Timeout;
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            if (!settings.VerifyCertificate && OperatingSystem.IsWindows())
            {
                connection.SessionOptions.VerifyServerCertificate = (_, _) => true;
            }

            if (useSsl)
            {
                connection.SessionOptions.SecureSocketLayer = true;
            }
            else if (settings.UseStartTls)
            {
                connection.SessionOptions.StartTransportLayerSecurity(null);
            }

            if (name.Length == 0)
            {
                connection.AuthType = AuthType.Anonymous;
                connection.Bind();
            }
            else
            {
                connection.AuthType = AuthType.Basic;
                connection.Bind(new NetworkCredential(name, password));
            }

            return new LdapBindResult(LdapBindStatus.Ok, null, lookup is null ? null : Find(connection, lookup));
        }
        catch (LdapException exception)
        {
            return exception.ErrorCode switch
            {
                InvalidCredentialsCode => new LdapBindResult(LdapBindStatus.InvalidCredentials, exception.Message),
                ServerDownCode or TimeoutCode or ConnectErrorCode => new LdapBindResult(LdapBindStatus.Unreachable, exception.Message),
                _ => new LdapBindResult(LdapBindStatus.Failed, exception.Message),
            };
        }
        catch (DirectoryException exception)
        {
            return new LdapBindResult(LdapBindStatus.Failed, exception.Message);
        }
    }

    private static LdapPerson? Find(LdapConnection connection, LdapLookup lookup)
    {
        string[] attributes = lookup.IncludePhoto ? ["mail", "displayName", "thumbnailPhoto", "jpegPhoto"] : ["mail", "displayName"];
        var request = lookup.Dn is { Length: > 0 } dn
            ? new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, attributes)
            : new SearchRequest(lookup.BaseDn, LdapFilter.ForLoginName(lookup.LoginName ?? string.Empty), SearchScope.Subtree, attributes) { SizeLimit = 1 };

        try
        {
            var response = (SearchResponse)connection.SendRequest(request);
            if (response.Entries.Count == 0)
            {
                return null;
            }

            var entry = response.Entries[0];
            return new LdapPerson(Text(entry, "mail"), Text(entry, "displayName"), lookup.IncludePhoto ? Bytes(entry, "thumbnailPhoto") ?? Bytes(entry, "jpegPhoto") : null, lookup.IncludePhoto);
        }
        catch (DirectoryException)
        {
            // The bind already succeeded; a person we can't read is still signed in, just without directory details.
            return null;
        }
    }

    private static string? Text(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute) && entry.Attributes[attribute].GetValues(typeof(string)) is [string value, ..] ? value : null;

    private static byte[]? Bytes(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute) && entry.Attributes[attribute].GetValues(typeof(byte[])) is [byte[] value, ..] && value.Length > 0 ? value : null;
}

internal static class LdapFilter
{
    /// <summary>
    /// <c>(|(sAMAccountName=v)(userPrincipalName=v)(mail=v)(uid=v))</c> with <c>v</c> the login name without a
    /// <c>DOMAIN\</c> part, escaped as RFC 4515 requires.
    /// </summary>
    public static string ForLoginName(string loginName)
    {
        var slash = loginName.LastIndexOf('\\');
        var value = Escape(slash >= 0 ? loginName[(slash + 1)..] : loginName);
        return $"(|(sAMAccountName={value})(userPrincipalName={value})(mail={value})(uid={value}))";
    }

    public static string Escape(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            _ = c switch
            {
                '\\' => builder.Append(@"\5c"),
                '*' => builder.Append(@"\2a"),
                '(' => builder.Append(@"\28"),
                ')' => builder.Append(@"\29"),
                '\0' => builder.Append(@"\00"),
                _ => builder.Append(c),
            };
        }

        return builder.ToString();
    }
}
