namespace HomePort.Data;

/// <summary>
/// How a directory (LDAP) sign-in is recorded in <see cref="ExternalLogin"/>: provider <c>ldap</c>, issuer = the
/// directory's servers and base DN, subject = the normalised login name. Shared by sign-in and the Organizr importer, so
/// both write and check exactly the same link.
/// </summary>
public static class DirectoryIdentity
{
    public const string Provider = "ldap";

    /// <summary>
    /// Server host names, the port and whether to use LDAPS from <c>ldap://host[:port]</c> / <c>ldaps://host[:port]</c>
    /// entries (comma separated lists inside an entry too). Only the first host's port counts and an <c>ldaps://</c>
    /// scheme on the first host turns LDAPS on (docs/spec/auth-and-sso.md §2.2).
    /// </summary>
    public static (string[] Hosts, int Port, bool UseSsl) Endpoints(IEnumerable<string> hostEntries, bool useSsl)
    {
        var hosts = new List<string>();
        int? port = null;
        foreach (var entry in hostEntries.SelectMany(e => e.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            var text = entry.Contains("://", StringComparison.Ordinal) ? entry : "ldap://" + entry;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            {
                continue;
            }

            var secure = uri.Scheme.Equals("ldaps", StringComparison.OrdinalIgnoreCase);
            if (hosts.Count == 0)
            {
                useSsl |= secure;
                port = uri.IsDefaultPort || uri.Port <= 0 ? (useSsl ? 636 : 389) : uri.Port;
            }

            hosts.Add(uri.Host);
        }

        return ([.. hosts], port ?? (useSsl ? 636 : 389), useSsl);
    }

    /// <summary>
    /// Identifies a directory by its servers and base DN, so a link only counts for the directory that made it.
    /// Pointing the settings at another server gives a different issuer.
    /// </summary>
    public static string Issuer(IEnumerable<string> hostEntries, bool useSsl, string? baseDn)
    {
        var (hosts, port, ssl) = Endpoints(hostEntries, useSsl);
        var servers = string.Join(',', hosts.Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal));
        var issuer = $"{(ssl ? "ldaps" : "ldap")}://{servers}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{(baseDn ?? string.Empty).Trim().ToLowerInvariant()}";
        return issuer.Length > 500 ? issuer[..500] : issuer;
    }

    /// <summary>
    /// A user name as sign-in compares it: trimmed, ASCII letters lower-cased and nothing else changed, matching how the
    /// database compares names (SQLite NOCASE).
    /// </summary>
    public static string NormalizeName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        return string.Create(trimmed.Length, trimmed, static (span, text) =>
        {
            for (var i = 0; i < text.Length; i++)
            {
                span[i] = char.IsAsciiLetterUpper(text[i]) ? (char)(text[i] | 0x20) : text[i];
            }
        });
    }

    /// <summary>The <see cref="ExternalLogin.Subject"/> for a normalised login name.</summary>
    public static string Subject(string normalizedName) => normalizedName.Length > 200 ? normalizedName[..200] : normalizedName;
}
