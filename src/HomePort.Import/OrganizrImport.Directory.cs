using System.Globalization;
using System.Text.Json.Nodes;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// Directory (LDAP) sign-in for imported accounts.
public sealed partial class OrganizrImport
{
    /// <summary>The imported <c>ldap</c> settings, as far as sign-in cares.</summary>
    private sealed record ImportedDirectory(bool Enabled, string Mode, IReadOnlyList<string> Hosts, bool UseSsl, string BaseDn)
    {
        /// <summary>Directory passwords are checked: on, with servers, and the mode isn't <c>internal</c> (like sign-in's rule).</summary>
        public bool UsedForSignIn =>
            Enabled && Mode is "both" or "external" && DirectoryIdentity.Endpoints(Hosts, UseSsl).Hosts.Length > 0;

        public string Issuer => DirectoryIdentity.Issuer(Hosts, UseSsl, BaseDn);
    }

    private async Task<ImportedDirectory> ReadDirectoryAsync(CancellationToken cancellationToken)
    {
        var json = await db.Settings.Where(s => s.Name == "ldap").Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        return ParseDirectory(json is null ? [] : ParseObject(json));
    }

    private static ImportedDirectory ParseDirectory(JsonObject ldap)
    {
        return new ImportedDirectory(
            Bool(ldap["enabled"]),
            ldap["mode"] is JsonValue mode && mode.TryGetValue<string>(out var text) ? text : "internal",
            ldap["hosts"] is JsonArray hosts ? [.. hosts.Select(h => h is JsonValue v && v.TryGetValue<string>(out var host) ? host : null).OfType<string>()] : [],
            Bool(ldap["useSsl"]),
            ldap["baseDn"] is JsonValue baseDn && baseDn.TryGetValue<string>(out var dn) ? dn : string.Empty);

        static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
    }

    /// <summary>
    /// Which directory <paramref name="directory"/> is: the servers and port the client binds to
    /// (<see cref="DirectoryIdentity.Endpoints"/>, case and order aside) and the base DN. LDAPS or StartTLS don't change it.
    /// </summary>
    private static string DirectoryKey(ImportedDirectory directory)
    {
        var (hosts, port, _) = DirectoryIdentity.Endpoints(directory.Hosts, directory.UseSsl);
        return string.Join(',', hosts.Select(host => host.ToLowerInvariant()).Order(StringComparer.Ordinal)) + ":" +
               port.ToString(CultureInfo.InvariantCulture) + "/" + directory.BaseDn.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// When the imported config signs people in through LDAP (<c>both</c> or <c>external</c>), each imported account gets
    /// its primary directory link (provider <c>ldap</c>, the imported directory as issuer, its own normalised user name as
    /// subject) and becomes a directory account. Importing that config is the admin's word that these accounts belong to
    /// that directory; without it, sign-in would never let the directory into an admin account. A name another account
    /// already holds in that directory is left alone, with a warning. When the import kept HomePort's saved LDAP servers or
    /// base DN (<see cref="KeepCredentialAddresses"/>), they aren't Organizr's directory, so no imported account is linked
    /// or moved; kept TLS options alone leave it the same directory.
    /// </summary>
    private async Task LinkDirectoryAccountsAsync(Run run, CancellationToken cancellationToken)
    {
        var directory = await ReadDirectoryAsync(cancellationToken);
        if (!directory.UsedForSignIn || run.ImportedUserIds.Count == 0)
        {
            return;
        }

        if (run.KeptOtherDirectory)
        {
            // The servers are HomePort's saved ones, not the directory Organizr signed these people in with: a same-named
            // person there isn't them, so nobody (admins least of all) is linked or moved to it.
            run.Report.Warn($"{run.ImportedUserIds.Count.ToString(CultureInfo.InvariantCulture)} imported user(s) weren't linked to a directory: " +
                            "HomePort kept its saved LDAP servers, which aren't the directory Organizr used. They sign in with their " +
                            "password; link them once the directory settings are right.");
            return;
        }

        var issuer = directory.Issuer;
        var holders = await db.ExternalLogins
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer)
            .ToDictionaryAsync(l => l.Subject, l => l.UserId, StringComparer.Ordinal, cancellationToken);
        // One directory link per account: one made for another directory (other servers) is moved to this one.
        var existing = await db.ExternalLogins
            .Where(l => l.Provider == DirectoryIdentity.Provider && run.ImportedUserIds.Contains(l.UserId))
            .ToDictionaryAsync(l => l.UserId, cancellationToken);
        var linked = 0;
        foreach (var user in await db.Users.Where(u => run.ImportedUserIds.Contains(u.Id)).OrderBy(u => u.Id).ToListAsync(cancellationToken))
        {
            var subject = DirectoryIdentity.Subject(DirectoryIdentity.NormalizeName(user.Username));
            if (holders.TryGetValue(subject, out var holder) && holder != user.Id)
            {
                run.Report.Warn($"User '{user.Username}' isn't linked to the directory: HomePort account {holder.ToString(CultureInfo.InvariantCulture)} already signs in with that directory name.");
                continue;
            }

            if (!holders.ContainsKey(subject))
            {
                if (existing.TryGetValue(user.Id, out var previous))
                {
                    previous.Issuer = issuer;
                    previous.Subject = subject;
                    previous.Linked = run.Now;
                }
                else
                {
                    db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = issuer, Subject = subject, UserId = user.Id, Linked = run.Now });
                }

                holders[subject] = user.Id;
                linked++;
            }

            user.AuthSource = DirectoryIdentity.Provider;
        }

        await db.SaveChangesAsync(cancellationToken);
        run.Report.Mappings.Add(new("authBackend = ldap", "imported users are directory accounts, linked to the imported LDAP directory by user name"));
        if (linked > 0)
        {
            run.Report.Info($"{linked.ToString(CultureInfo.InvariantCulture)} user(s) were linked to the imported LDAP directory, so they (admins included) can sign in through it.");
        }
    }

    /// <summary>
    /// Whether <paramref name="user"/> could sign in after the import, by the same rules as sign-in: an SSO link always
    /// counts; in <c>external</c> mode only the directory does (a password hash doesn't); in <c>both</c> mode the
    /// directory or a password hash HomePort can check; otherwise only the hash. The directory counts only for a directory
    /// account with its primary link (its own user name) in the imported directory.
    /// </summary>
    private static bool CanSignIn(User user, ImportedDirectory directory, HashSet<int> withSso, HashSet<(int UserId, string Subject)> directoryLinks)
    {
        if (withSso.Contains(user.Id))
        {
            return true;
        }

        var viaDirectory = directory.UsedForSignIn && user.AuthSource == DirectoryIdentity.Provider &&
                           directoryLinks.Contains((user.Id, DirectoryIdentity.Subject(DirectoryIdentity.NormalizeName(user.Username))));
        var viaPassword = user.PasswordHash is not null;
        return directory.Mode == "external" ? viaDirectory : viaDirectory || viaPassword;
    }
}
