using System.Text.Json.Nodes;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// The ways people sign in to HomePort: the import never switches off one that's in use, and knows which still work.
public sealed partial class OrganizrImport
{
    private const string OidcSection = "oidc";
    private const string OidcPrefix = OidcSection + ".";

    /// <summary>
    /// One single sign-on provider's settings. <paramref name="Where"/> says which provider it is (discovery address and
    /// tenant); <paramref name="On"/> that people see its button, <paramref name="Usable"/> that HomePort can also prove itself
    /// to it.
    /// </summary>
    private sealed record SsoProvider(bool On, bool Usable, string ClientId, string Where);

    /// <summary>Every provider with saved settings, by id (<c>entra</c>), as saved right now.</summary>
    private async Task<Dictionary<string, SsoProvider>> ReadSsoAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Name == OidcSection || s.Name.StartsWith(OidcPrefix))
            .ToDictionaryAsync(s => s.Name, s => Readable(s.Name, s.Json), StringComparer.Ordinal, cancellationToken);
        var on = rows.TryGetValue(OidcSection, out var global) && IsOn(global);
        var stored = await db.Secrets.Where(s => s.Name.StartsWith(OidcPrefix)).Select(s => s.Name).ToHashSetAsync(StringComparer.Ordinal, cancellationToken);
        return rows.Where(row => row.Key != OidcSection).ToDictionary(
            row => row.Key[OidcPrefix.Length..],
            row => ParseSso(row.Value, on, stored.Contains(ClientSecretOf(row.Key))),
            StringComparer.Ordinal);
    }

    // How HomePort proves itself decides whether a missing secret matters, as in sign-in's own check (SignInMethods).
    private static SsoProvider ParseSso(JsonObject provider, bool on, bool hasSecret)
    {
        var (clientId, discoveryUrl, tenant) = (Setting(provider, "clientId"), Setting(provider, "discoveryUrl"), Setting(provider, "tenantId"));
        var proves = Setting(provider, "clientAuth") is "none" or "certificate" || hasSecret || Setting(provider, "clientSecretFile").Length > 0;
        var isOn = on && IsOn(provider) && clientId.Length > 0;
        return new(isOn, isOn && proves, clientId, $"{discoveryUrl}|{tenant}");
    }

    /// <summary>
    /// Whether a link to <paramref name="provider"/> surely still works: HomePort could use it before the import, and it's
    /// the same now. One the import sets up or changes may work, but nobody has signed in with it yet.
    /// </summary>
    private static bool SsoLinkWorks(Dictionary<string, SsoProvider> now, Dictionary<string, SsoProvider> before, string provider) =>
        now.TryGetValue(provider, out var current) && current.Usable && before.TryGetValue(provider, out var earlier) && earlier == current;

    /// <summary>
    /// Settings are replaced, but not those of a way people sign in to HomePort now. Single sign-on and each provider that
    /// works stay as they are, credentials included: Organizr's can only be the same, or older. So does the directory when
    /// Organizr used none, and its bind password when both use the same directory and bind account.
    /// </summary>
    private async Task KeepSignInMethodsAsync(Run run, Dictionary<string, JsonObject> sections, CancellationToken cancellationToken)
    {
        var inUse = run.SsoBefore.Where(p => p.Value.On).ToList();
        foreach (var (id, saved) in inUse)
        {
            var name = OidcPrefix + id;
            if (!sections.TryGetValue(name, out var organizr))
            {
                continue;
            }

            var incoming = ParseSso(organizr, on: true, hasSecret: true);
            var why = !IsOn(organizr) ? "Organizr has it off"
                : !SameText(incoming.ClientId, saved.ClientId) || !SameText(incoming.Where, saved.Where) ? "Organizr has another address or client for it"
                : null;
            // On, but without the secret it needs: Organizr's settings for the same client can only help.
            if (saved.Usable || why is not null)
            {
                Keep(name, why, "turn it off in HomePort");
                run.HeldSecrets.Add(ClientSecretOf(name));
            }
        }

        if (inUse.Count > 0)
        {
            Keep(OidcSection, IsOn(sections[OidcSection]) ? null : "Organizr has single sign-on off", "turn single sign-on off in HomePort");
        }

        var ldap = await ReadSectionAsync(SettingsMap.LdapSection, cancellationToken);
        var directory = ParseDirectory(ldap);
        if (!directory.UsedForSignIn)
        {
            return;
        }

        run.LdapBefore = ldap;
        run.BindPasswordBefore = await secrets.GetAsync(BindPassword, cancellationToken);
        var theirs = ParseDirectory(sections[SettingsMap.LdapSection]);
        if (theirs.UsedForSignIn)
        {
            if (run.BindPasswordBefore is not null && DirectoryKey(theirs) == DirectoryKey(directory) &&
                SameText(Setting(sections[SettingsMap.LdapSection], "bindUsername"), Setting(ldap, "bindUsername")))
            {
                run.HeldSecrets.Add(BindPassword);
            }
        }
        else
        {
            Keep(SettingsMap.LdapSection, "Organizr didn't sign people in through a directory", "turn the directory off in HomePort");
            run.HeldSecrets.Add(BindPassword);
            // Not Organizr's directory, so nobody it brings over is linked to it.
            run.KeptOtherDirectory = true;
        }

        void Keep(string section, string? why, string instead)
        {
            sections.Remove(section);
            run.Report.Warn($"{section}: kept as set up in HomePort, because it's in use for signing in{(why is null ? "" : " and " + why)}. To use Organizr's, {instead} and import again.");
        }
    }

    /// <summary>
    /// Whether the import changed how HomePort reaches the directory it signs people in through (the mode aside), so a
    /// sign-in through it is only sure to work once someone has tried.
    /// </summary>
    private async Task<bool> DirectoryChangedAsync(Run run, CancellationToken cancellationToken)
    {
        if (run.LdapBefore is not { } before)
        {
            return false;
        }

        var now = await ReadSectionAsync(SettingsMap.LdapSection, cancellationToken);
        return now.Any(p => p.Key != "mode" && !JsonNode.DeepEquals(p.Value, before[p.Key]) && (before.ContainsKey(p.Key) || !IsEmpty(p.Value))) ||
               await secrets.GetAsync(BindPassword, cancellationToken) != run.BindPasswordBefore;

        // As good as not set: false, an empty text or an empty list.
        static bool IsEmpty(JsonNode? value) => value?.ToJsonString() is null or "false" or "\"\"" or "[]" or "0";
    }

    private async Task<JsonObject> ReadSectionAsync(string name, CancellationToken cancellationToken) =>
        await db.Settings.AsNoTracking().Where(s => s.Name == name).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken) is { } json ? Readable(name, json) : [];

    // What HomePort can't read doesn't sign anybody in.
    private JsonObject Readable(string name, string json) => canRead(name, json) ? ParseObject(json) : [];

    private const string BindPassword = "ldap.bindPassword";

    private static string ClientSecretOf(string section) => section + ".clientSecret";

    private static bool IsOn(JsonObject section) => section["enabled"] is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    private static string Setting(JsonObject section, string name) => section[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    private static bool SameText(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
