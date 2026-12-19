using System.Globalization;
using System.Text;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>Distinguished names (RFC 4514) compared the way a directory does: case and spaces around separators don't count.</summary>
internal static class LdapNames
{
    /// <summary>
    /// A DN as a comparison key: each RDN's attribute and value trimmed and lower-cased, escapes (<c>\,</c>, <c>\2C</c>)
    /// decoded and written back one way, so <c>CN=Staff, OU=Groups</c> and <c>cn=staff,ou=groups</c> give the same key.
    /// </summary>
    public static string NormalizeDn(string dn)
    {
        var builder = new StringBuilder(dn.Length);
        foreach (var (attribute, value) in Rdns(dn))
        {
            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(attribute.ToLowerInvariant()).Append('=');
            foreach (var c in value.ToLowerInvariant())
            {
                if (c is ',' or '+' or '=' or '\\')
                {
                    builder.Append('\\');
                }

                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>The value of a DN's first RDN (a group's common name: <c>HomePort Admins</c> for <c>CN=HomePort Admins,OU=Groups,...</c>).</summary>
    public static string? FirstValue(string dn) => Rdns(dn).Select(r => r.Value).FirstOrDefault(v => v.Length > 0);

    /// <summary>Whether <paramref name="text"/> looks like a DN (<c>attribute=value</c>) rather than a plain group name.</summary>
    public static bool IsDn(string text) => text.Contains('=', StringComparison.Ordinal);

    /// <summary>The RDNs of a DN in order, attribute and decoded value trimmed. Malformed parts are kept as they are.</summary>
    private static List<(string Attribute, string Value)> Rdns(string dn)
    {
        var rdns = new List<(string, string)>();
        var attribute = new StringBuilder();
        var value = new StringBuilder();
        var bytes = new List<byte>();
        var inValue = false;

        // "\C3\A9" is UTF-8 for "é": hex escapes are collected as bytes and decoded together.
        void Flush()
        {
            if (bytes.Count > 0)
            {
                (inValue ? value : attribute).Append(Encoding.UTF8.GetString([.. bytes]));
                bytes.Clear();
            }
        }

        for (var i = 0; i < dn.Length; i++)
        {
            var c = dn[i];
            if (c == '\\' && i + 2 < dn.Length && char.IsAsciiHexDigit(dn[i + 1]) && char.IsAsciiHexDigit(dn[i + 2]))
            {
                bytes.Add(byte.Parse(dn.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 2;
                continue;
            }

            Flush();
            if (c == '\\' && i + 1 < dn.Length)
            {
                (inValue ? value : attribute).Append(dn[++i]);
            }
            else if (c is ',' or ';')
            {
                rdns.Add((attribute.ToString().Trim(), value.ToString().Trim()));
                attribute.Clear();
                value.Clear();
                inValue = false;
            }
            else if (c == '=' && !inValue)
            {
                inValue = true;
            }
            else
            {
                (inValue ? value : attribute).Append(c);
            }
        }

        Flush();
        if (attribute.Length > 0 || value.Length > 0)
        {
            rdns.Add((attribute.ToString().Trim(), value.ToString().Trim()));
        }

        return rdns;
    }
}
