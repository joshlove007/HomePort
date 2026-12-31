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
    /// to it; <paramref name="Discovery"/> is the address its issuer is read from, null when it isn't known here.
    /// </summary>
    private sealed record SsoProvider(bool On, bool Usable, string ClientId, string Where, string? Discovery);

    /// <summary>Every provider with saved settings, by id (<c>entra</c>), as saved right now.</summary>
    private async Task<Dictionary<string, SsoProvider>> ReadSsoAsync(CancellationToken cancellationToken)
    {
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Name == OidcSection || s.Name.StartsWith(OidcPrefix))
            .ToDictionaryAsync(s => s.Name, s => ParseObject(s.Json), StringComparer.Ordinal, cancellationToken);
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
        var discovery = discoveryUrl.Length > 0 ? discoveryUrl
            : tenant.Length > 0 ? $"https://login.microsoftonline.com/{tenant}/v2.0/.well-known/openid-configuration"
            : null;
        var isOn = on && IsOn(provider) && clientId.Length > 0;
        return new(isOn, isOn && proves, clientId, $"{discoveryUrl}|{tenant}", discovery);
    }

    /// <summary>
    /// Whether sign-in would take a link to <paramref name="provider"/> made for <paramref name="issuer"/>: it's on, and
    /// still the provider it was before the import, or one whose address belongs to that issuer.
    /// </summary>
    private static bool SsoLinkWorks(Dictionary<string, SsoProvider> now, Dictionary<string, SsoProvider> before, string provider, string issuer) =>
        now.TryGetValue(provider, out var current) && current.Usable &&
        ((before.TryGetValue(provider, out var earlier) && SameText(earlier.Where, current.Where)) ||
         (issuer.Length > 0 && current.Discovery?.StartsWith(issuer.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) == true));

    /// <summary>
    /// Settings are replaced, but not when that would switch off a way people sign in to HomePort now: single sign-on, or
    /// one of its providers, that Organizr has off or pointed at something else, and the directory when Organizr used none.
    /// Those sections, and their credentials, stay as they are.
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
            if (why is not null)
            {
                Keep(name, why, "turn it off in HomePort");
                run.HeldSecrets.Add(ClientSecretOf(name));
            }
            else if (SettingsMap.Secrets.Where(rule => rule.Name == ClientSecretOf(name)).All(rule => string.IsNullOrEmpty(run.Config.Text(rule.Key))))
            {
                // The same client, but Organizr has no secret for it: HomePort's keeps it working.
                run.HeldSecrets.Add(ClientSecretOf(name));
            }
        }

        if (inUse.Count > 0 && !IsOn(sections[OidcSection]))
        {
            Keep(OidcSection, "Organizr has single sign-on off", "turn single sign-on off in HomePort");
        }

        if ((await ReadDirectoryAsync(cancellationToken)).UsedForSignIn && !ParseDirectory(sections[SettingsMap.LdapSection]).UsedForSignIn)
        {
            Keep(SettingsMap.LdapSection, "Organizr didn't sign people in through a directory", "turn the directory off in HomePort");
            run.HeldSecrets.Add("ldap.bindPassword");
            // Not Organizr's directory, so nobody it brings over is linked to it.
            run.KeptOtherDirectory = true;
        }

        void Keep(string section, string why, string instead)
        {
            sections.Remove(section);
            run.Report.Warn($"{section}: kept as set up in HomePort, because it's in use for signing in and {why}. To use Organizr's, {instead} and import again.");
        }
    }

    private static string ClientSecretOf(string section) => section + ".clientSecret";

    private static bool IsOn(JsonObject section) => section["enabled"] is JsonValue value && value.TryGetValue<bool>(out var on) && on;

    private static string Setting(JsonObject section, string name) => section[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;

    private static bool SameText(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
