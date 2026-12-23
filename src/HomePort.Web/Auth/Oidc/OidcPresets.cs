namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// A kind of identity provider HomePort knows, with its defaults (docs/spec/auth-and-sso.md §6.1). <see cref="LoginClaim"/>
/// is the claim holding the provider's own login name, the only one trusted to match an existing HomePort username; null
/// for generic providers, whose usernames are trusted only when an admin says so.
/// </summary>
internal sealed record OidcPreset(string Id, string DefaultName, string DefaultScopes, string DefaultGroupClaim, int Order, string? LoginClaim, string? FixedDiscoveryUrl = null)
{
    public bool IsEntra => Id == OidcPresets.Entra;

    /// <summary>
    /// The discovery URL to use: the configured one, else Entra's per-tenant URL or the provider's well-known one.
    /// Null when nothing is configured.
    /// </summary>
    public string? DiscoveryUrlFor(OidcProviderSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.DiscoveryUrl))
        {
            return settings.DiscoveryUrl.Trim();
        }

        if (IsEntra && !string.IsNullOrWhiteSpace(settings.TenantId))
        {
            // With appid, Microsoft lists the keys that sign this app's tokens. An app with its own signing key (claims
            // mapping or a custom certificate) is signed with a key the tenant-wide list doesn't have.
            var url = $"https://login.microsoftonline.com/{Uri.EscapeDataString(settings.TenantId.Trim())}/v2.0/.well-known/openid-configuration";
            return string.IsNullOrWhiteSpace(settings.ClientId) ? url : $"{url}?appid={Uri.EscapeDataString(settings.ClientId.Trim())}";
        }

        return FixedDiscoveryUrl;
    }

    public string NameFor(OidcProviderSettings settings) =>
        string.IsNullOrWhiteSpace(settings.Name) ? DefaultName : settings.Name.Trim();

    /// <summary>
    /// The provider's override, else the global claim. Zitadel never sends <c>groups</c>, so with the global default it
    /// uses its roles claim.
    /// </summary>
    public string GroupClaimFor(OidcProviderSettings settings, OidcSettings global)
    {
        if (!string.IsNullOrWhiteSpace(settings.GroupClaim))
        {
            return settings.GroupClaim.Trim();
        }

        var claim = string.IsNullOrWhiteSpace(global.GroupClaim) ? "groups" : global.GroupClaim.Trim();
        return claim == "groups" ? DefaultGroupClaim : claim;
    }

    public IReadOnlyList<string> ScopesFor(OidcProviderSettings settings)
    {
        var configured = settings.Scopes.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var scopes = (configured.Count > 0 ? configured : [.. DefaultScopes.Split(',')])
            .SelectMany(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!scopes.Contains("openid", StringComparer.Ordinal))
        {
            scopes.Insert(0, "openid");
        }

        return scopes;
    }
}

internal static class OidcPresets
{
    public const string Entra = "entra";
    public const string Synology = "synology";
    public const string Ship = "ship";

    /// <summary>
    /// In sign-in button order. Entra to Zitadel are Organizr's; <c>ship</c>, <c>google</c> and <c>generic</c> are
    /// HomePort's. SHIP is first, so it's the main button; like the generic provider, its user names link existing
    /// accounts only when an admin says so.
    /// </summary>
    public static IReadOnlyList<OidcPreset> All { get; } =
    [
        new(Ship, "SHIP", "openid,profile,email", "groups", 5, null),
        new(Entra, "Microsoft", "openid,profile,email,User.Read", "groups", 10, "preferred_username"),
        new(Synology, "Synology", "openid,email,groups", "groups", 20, "username"),
        new("authentik", "Authentik", "openid,profile,email,groups", "groups", 30, "preferred_username"),
        new("keycloak", "Keycloak", "openid,profile,email", "groups", 40, "preferred_username"),
        new("pocketid", "PocketID", "openid,profile,email", "groups", 50, "preferred_username"),
        new("zitadel", "Zitadel", "openid,profile,email,urn:zitadel:iam:org:project:roles", "urn:zitadel:iam:org:project:roles", 60, "preferred_username"),
        new("google", "Google", "openid,profile,email", "groups", 70, null, "https://accounts.google.com/.well-known/openid-configuration"),
        new("generic", "Single sign-on", "openid,profile,email", "groups", 80, null),
    ];

    public static OidcPreset? Find(string? id) =>
        All.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase));
}
