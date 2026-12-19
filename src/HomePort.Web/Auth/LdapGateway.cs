using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using HomePort.Web.Auth.DirectoryGroups;

namespace HomePort.Web.Auth;

internal enum LdapBindStatus
{
    Ok,
    InvalidCredentials,
    Unreachable,
    Failed,
}

/// <summary>
/// What to read after a successful bind: the entry at <see cref="Dn"/>, or a search for <see cref="LoginName"/> under
/// <see cref="BaseDn"/>. <see cref="Attributes"/> are further text attributes to read (the identity mapping's);
/// <see cref="Groups"/>, when set, also reads the groups the person is in.
/// </summary>
internal sealed record LdapLookup(string? Dn, string? LoginName, string BaseDn, bool IncludePhoto, IReadOnlyList<string>? Attributes = null, LdapGroupQuery? Groups = null);

/// <summary>
/// Read the person's groups: <c>memberOf</c> plus one search under the base DN for groups listing them as a member, at
/// most <see cref="Limit"/> of them. <see cref="Nested"/> (Active Directory only) makes that search follow nested groups
/// with the LDAP_MATCHING_RULE_IN_CHAIN rule (OID 1.2.840.113556.1.4.1941).
/// </summary>
internal sealed record LdapGroupQuery(bool Nested, int Limit = LdapGroupQuery.DefaultLimit)
{
    public const int DefaultLimit = 1000;
}

/// <summary>One directory group: its DN and the names it goes by (<c>cn</c>, <c>sAMAccountName</c>).</summary>
internal sealed record LdapGroup(string Dn, IReadOnlyList<string> Names);

/// <summary>The groups read for a person. <see cref="Truncated"/>: there were more than the query's limit.</summary>
internal sealed record LdapGroups(IReadOnlyList<LdapGroup> Items, bool Truncated = false);

/// <summary>
/// <see cref="PhotoRead"/>: the photo attributes were asked for, so a null <see cref="Photo"/> means the person has none.
/// <see cref="Values"/>: every text attribute read from the entry (all values of each, attribute names case-insensitive),
/// or null when the entry's attributes weren't read. <see cref="Groups"/>: the person's groups when they were asked for
/// and could be read, else null.
/// </summary>
internal sealed record LdapPerson(
    string? Email, string? DisplayName, byte[]? Photo, bool PhotoRead = false, IReadOnlyDictionary<string, string[]>? Values = null, LdapGroups? Groups = null);

/// <summary><see cref="Error"/> is the directory's own message (never contains the password); <see cref="Server"/> the configured host that answered (or was tried last).</summary>
internal sealed record LdapBindResult(LdapBindStatus Status, string? Error = null, LdapPerson? Person = null, string? Server = null);

/// <summary>
/// The only code that talks to the directory, through System.DirectoryServices.Protocols: one connection per configured
/// server in order until one answers, one bind, optionally one lookup. Tests replace it with a fake (registered in DI), which is why its method is virtual.
/// <para>
/// TLS certificates (LDAPS and StartTLS) are always checked unless an admin turned that off on Windows. With an
/// uploaded CA (<see cref="LdapCertificateAuthority"/>) the directory's certificate must chain to it and match the
/// host name: on Windows a managed check answers the library's certificate callback; on Linux that callback isn't
/// supported by OpenLDAP, so the CA goes to OpenLDAP as its trusted-certificates folder in a fresh TLS context for
/// this connection, and OpenLDAP does the chain and host name checks. On Linux the check can't be turned off.
/// </para>
/// </summary>
internal class LdapGateway(LdapCertificateAuthority? authority = null)
{
    private const int InvalidCredentialsCode = 49;
    private const int ServerDownCode = 81;
    private const int TimeoutCode = 85;
    private const int ConnectErrorCode = 91;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Binds as <paramref name="name"/> (anonymously when empty) and, if asked, reads one person's attributes. The
    /// library's calls block and can't be interrupted, so they run on a worker that owns the connection; cancelling stops
    /// the wait at once (an <see cref="OperationCanceledException"/>), while the worker finishes on its own and only then
    /// closes its connection. It tries no further servers once cancelled.
    /// </summary>
    public virtual Task<LdapBindResult> BindAsync(LdapSettings settings, string name, string password, LdapLookup? lookup, CancellationToken cancellationToken) =>
        Task.Run(() => Bind(settings, name, password, lookup, cancellationToken), cancellationToken).WaitAsync(cancellationToken);

    /// <summary>True where an admin can turn the certificate check off (<see cref="LdapSettings.VerifyCertificate"/>).</summary>
    public static bool CanSkipCertificateCheck => OperatingSystem.IsWindows();

    /// <summary>The blocking work behind <see cref="BindAsync"/>, on its worker thread. Virtual for tests of the wait.</summary>
    internal virtual LdapBindResult Bind(LdapSettings settings, string name, string password, LdapLookup? lookup, CancellationToken cancellationToken)
    {
        var (hosts, port, useSsl) = settings.Endpoints();
        if (hosts.Length == 0)
        {
            return new LdapBindResult(LdapBindStatus.Unreachable, "No LDAP host is configured");
        }

        var trust = LdapTrust.None;
        if (useSsl || settings.UseStartTls)
        {
            // On Linux OpenLDAP reads the CA from its folder; Windows checks in managed code and needs no folder.
            trust = authority?.GetConnectionTrust() ?? LdapTrust.None;
            if (trust.State == LdapTrustState.Error)
            {
                // Never quietly fall back to weaker trust than the admin configured.
                return new LdapBindResult(LdapBindStatus.Failed, $"The uploaded LDAP CA certificate can't be read: {trust.Error}");
            }
        }

        // One connection per server, in the configured order, so each certificate is checked against the very server it
        // came from. The next server is only tried when this one can't be reached (a failed TLS check counts): a wrong
        // password is never tried twice.
        LdapBindResult? result = null;
        foreach (var host in hosts)
        {
            result = BindTo(host, port, useSsl, settings, trust, name, password, lookup);
            if (result.Status != LdapBindStatus.Unreachable || cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return result!;
    }

    private static LdapBindResult BindTo(
        string host, int port, bool useSsl, LdapSettings settings, LdapTrust trust, string name, string password, LdapLookup? lookup)
    {
        var refused = new StrongBox<bool>();
        try
        {
            using var connection = new LdapConnection(new LdapDirectoryIdentifier([host], port, fullyQualifiedDnsHostName: false, connectionless: false));
            connection.Timeout = Timeout;
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            if (useSsl || settings.UseStartTls)
            {
                CheckCertificates(connection, settings, host, trust, refused);
            }

            if (useSsl)
            {
                connection.SessionOptions.SecureSocketLayer = true;
            }
            else if (settings.UseStartTls)
            {
                if (!OperatingSystem.IsWindows())
                {
                    // On Linux .NET only hands libldap the server when it binds, so StartTLS (sent before the bind)
                    // would go to libldap's default host instead. An anonymous bind connects first (it sends no
                    // credentials, and a directory refusing anonymous binds is fine); the real bind then happens on
                    // this connection once it's encrypted.
                    connection.AuthType = AuthType.Anonymous;
                    try
                    {
                        connection.Bind();
                    }
                    catch (LdapException exception) when (exception.ErrorCode is not (ServerDownCode or TimeoutCode or ConnectErrorCode))
                    {
                    }
                    catch (DirectoryOperationException)
                    {
                        // The directory answered but refused the anonymous bind ("disallow bind_anon", result codes such
                        // as 48 or 53): connected all the same.
                    }
                }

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

            return new LdapBindResult(LdapBindStatus.Ok, null, lookup is null ? null : Find(connection, lookup, settings.DirectoryType), host);
        }
        catch (DirectoryException) when (refused.Value)
        {
            // Windows reports our own refusal as a local error; like a failed TLS check on Linux, try the next server.
            return new LdapBindResult(LdapBindStatus.Unreachable, $"{host}: the server's certificate isn't trusted (it must chain to the uploaded CA and name {host})", Server: host);
        }
        catch (LdapException exception)
        {
            // The library's own reason (on Linux for example "certificate verify failed (unable to get local issuer
            // certificate)") says far more than the generic message.
            var error = string.IsNullOrWhiteSpace(exception.ServerErrorMessage) ? exception.Message : $"{exception.Message} {exception.ServerErrorMessage.Trim()}";
            return exception.ErrorCode switch
            {
                InvalidCredentialsCode => new LdapBindResult(LdapBindStatus.InvalidCredentials, error, Server: host),
                ServerDownCode or TimeoutCode or ConnectErrorCode => new LdapBindResult(LdapBindStatus.Unreachable, $"{host}: {error}", Server: host),
                _ => new LdapBindResult(LdapBindStatus.Failed, error, Server: host),
            };
        }
        catch (DirectoryException exception)
        {
            return new LdapBindResult(LdapBindStatus.Failed, exception.Message, Server: host);
        }
    }

    /// <summary>Applies the certificate rules (see the class summary) to a connection to <paramref name="host"/> before its TLS handshake.</summary>
    private static void CheckCertificates(LdapConnection connection, LdapSettings settings, string host, LdapTrust trust, StrongBox<bool> refused)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!settings.VerifyCertificate)
            {
                connection.SessionOptions.VerifyServerCertificate = (_, _) => true;
            }
            else if (trust is { State: LdapTrustState.Ready, Certificates: { Count: > 0 } roots })
            {
                connection.SessionOptions.VerifyServerCertificate = (_, certificate) =>
                {
                    var trusted = IsTrusted(certificate, roots, host);
                    refused.Value = !trusted;
                    return trusted;
                };
            }

            return;
        }

        if (trust is { State: LdapTrustState.Ready, Directory: { } directory })
        {
            // Options set on the connection only apply to a TLS context created after them.
            connection.SessionOptions.TrustedCertificatesDirectory = directory;
            connection.SessionOptions.StartNewTlsSessionContext();
        }
    }

    // The connection has exactly one server, so this is the name the certificate must carry.
    private static bool IsTrusted(X509Certificate certificate, X509Certificate2Collection roots, string host)
    {
        using var copy = certificate as X509Certificate2 is null ? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()) : null;
        return LdapCertificateAuthority.IsTrusted(certificate as X509Certificate2 ?? copy!, roots, host);
    }

    private static readonly string[] StandardAttributes = ["mail", "displayName"];

    private static LdapPerson? Find(LdapConnection connection, LdapLookup lookup, string directoryType)
    {
        string[] text = [.. StandardAttributes.Concat(lookup.Attributes ?? []).Concat(lookup.Groups is null ? [] : ["memberOf"]).Distinct(StringComparer.OrdinalIgnoreCase)];
        string[] attributes = lookup.IncludePhoto ? [.. text, "thumbnailPhoto", "jpegPhoto"] : text;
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
            var values = text.ToDictionary(name => name, name => Texts(entry, name), StringComparer.OrdinalIgnoreCase);
            return new LdapPerson(
                Text(entry, "mail"), Text(entry, "displayName"), lookup.IncludePhoto ? Bytes(entry, "thumbnailPhoto") ?? Bytes(entry, "jpegPhoto") : null, lookup.IncludePhoto, values,
                lookup.Groups is { } query ? FindGroups(connection, lookup.BaseDn, entry, query, directoryType) : null);
        }
        catch (DirectoryException)
        {
            // The bind already succeeded; a person we can't read is still signed in, just without directory details.
            return null;
        }
    }

    /// <summary>
    /// The person's groups: <c>memberOf</c> and a search for groups naming them as a member, merged by DN. Null when the
    /// search fails, so a partial answer never counts as the whole list (group mapping keeps the current group then).
    /// </summary>
    private static LdapGroups? FindGroups(LdapConnection connection, string baseDn, SearchResultEntry person, LdapGroupQuery query, string directoryType)
    {
        var groups = new Dictionary<string, (string Dn, List<string> Names)>(StringComparer.Ordinal);
        var truncated = false;
        foreach (var dn in Texts(person, "memberOf"))
        {
            if (groups.Count >= query.Limit)
            {
                truncated = true;
                break;
            }

            groups.TryAdd(LdapNames.NormalizeDn(dn), (dn, []));
        }

        if (!string.IsNullOrWhiteSpace(baseDn) && !truncated)
        {
            var filter = LdapFilter.ForGroupsOf(person.DistinguishedName, directoryType, query.Nested);
            var request = new SearchRequest(baseDn, filter, SearchScope.Subtree, "cn", "sAMAccountName") { SizeLimit = query.Limit };
            SearchResponse response;
            try
            {
                response = (SearchResponse)connection.SendRequest(request);
            }
            catch (DirectoryOperationException exception) when (exception.Response is SearchResponse { ResultCode: ResultCode.SizeLimitExceeded } partial)
            {
                response = partial;
                truncated = true;
            }
            catch (DirectoryException)
            {
                return null;
            }

            foreach (SearchResultEntry group in response.Entries)
            {
                var key = LdapNames.NormalizeDn(group.DistinguishedName);
                if (!groups.TryGetValue(key, out var found))
                {
                    if (groups.Count >= query.Limit)
                    {
                        truncated = true;
                        break;
                    }

                    found = (group.DistinguishedName, []);
                    groups[key] = found;
                }

                found.Names.AddRange(Texts(group, "cn").Concat(Texts(group, "sAMAccountName")));
            }
        }

        return new LdapGroups([.. groups.Values.Select(g => new LdapGroup(g.Dn, [.. g.Names.Distinct(StringComparer.OrdinalIgnoreCase)]))], truncated);
    }

    private static string? Text(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute) && entry.Attributes[attribute].GetValues(typeof(string)) is [string value, ..] ? value : null;

    private static string[] Texts(SearchResultEntry entry, string attribute) =>
        entry.Attributes.Contains(attribute) ? [.. entry.Attributes[attribute].GetValues(typeof(string)).OfType<string>()] : [];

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

    /// <summary>
    /// Groups listing <paramref name="personDn"/> as a member. Active Directory: <c>(&amp;(objectClass=group)(member=dn))</c>,
    /// or with <paramref name="nested"/> the in-chain rule <c>member:1.2.840.113556.1.4.1941:=dn</c>, which also finds the
    /// groups those groups are in. Other directories: <c>member</c> or <c>uniqueMember</c> (groupOfNames,
    /// groupOfUniqueNames); they have no in-chain rule, so <paramref name="nested"/> is ignored.
    /// </summary>
    public static string ForGroupsOf(string personDn, string directoryType, bool nested)
    {
        var dn = Escape(personDn);
        return directoryType is "openLdap" or "freeIpa"
            ? $"(|(member={dn})(uniqueMember={dn}))"
            : nested
                ? $"(&(objectClass=group)(member:{InChainRule}:={dn}))"
                : $"(&(objectClass=group)(member={dn}))";
    }

    /// <summary>LDAP_MATCHING_RULE_IN_CHAIN, Active Directory's rule for walking nested membership.</summary>
    public const string InChainRule = "1.2.840.113556.1.4.1941";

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
