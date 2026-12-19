using System.Net.Mail;
using System.Text.Json;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Who signed in, as derived from the provider's claims (docs/spec/auth-and-sso.md §6.2 steps 3 to 6).
/// <see cref="Username"/> and <see cref="Email"/> are what a new account gets. <see cref="TrustedUsername"/> and
/// <see cref="TrustedEmail"/> are the only values allowed to link an existing account, and are null when the provider
/// doesn't vouch for them. The display name (<c>name</c>) is never used for either.
/// </summary>
internal sealed record OidcIdentity(
    string Issuer, string Subject, string Username, string? Email, string? Picture, IReadOnlyList<string> Groups, string? TrustedUsername = null, string? TrustedEmail = null)
{
    /// <summary>
    /// The provider vouches for the names it sends (Entra members of the configured tenant, presets with their own login
    /// claim, generic providers an admin trusts), so they may fill the account's principal name and addresses.
    /// </summary>
    public bool IdentifiersVouched { get; init; }

    /// <summary>
    /// Builds the identity. The link key is <c>(issuer, sub)</c>, except for Entra where it is <c>(tenant issuer, oid)</c>
    /// because Entra's <c>sub</c> differs per application.
    /// </summary>
    public static OidcIdentity From(JsonElement claims, string groupClaim, OidcPreset preset, OidcProviderSettings provider)
    {
        var issuer = OidcHttp.StringOf(claims, "iss") ?? string.Empty;
        var subject = (preset.IsEntra ? NonEmpty(claims, "oid") : null) ?? NonEmpty(claims, "sub")
            ?? throw new OidcSignInException(OidcErrors.NoUserInfo);

        var preferred = NonEmpty(claims, "preferred_username");
        var emailClaim = NonEmpty(claims, "email")?.Trim();
        var email = emailClaim ?? (preferred is not null && IsEmail(preferred) ? preferred.Trim() : null);

        var trustedUsername = preset switch
        {
            { IsEntra: true } => IsHomeTenantUser(claims, issuer, provider) ? preferred : null,
            { LoginClaim: { } claim } => NonEmpty(claims, claim),
            _ => provider.TrustUsernames ? preferred ?? NonEmpty(claims, "username") : null,
        };

        // Entra's email or UPN is set by the tenant's own admins. Everyone else has to say the address is verified, and
        // that only ever vouches for the email claim itself, never for a username that happens to look like an address.
        var emailVerified = claims.TryGetProperty("email_verified", out var verified)
            ? verified.ValueKind == JsonValueKind.True || (verified.ValueKind == JsonValueKind.String && verified.GetString() == "true")
            : (bool?)null;
        var trustedEmail = preset.IsEntra
            ? (IsHomeTenantUser(claims, issuer, provider) ? email : null)
            : (emailVerified ?? (preset.LoginClaim is null && provider.TrustUsernames)) ? emailClaim : null;

        var username = trustedUsername ?? preferred ?? NonEmpty(claims, "username") ?? email ?? subject;
        return new OidcIdentity(
            issuer, subject, username.Trim(), email, NonEmpty(claims, "picture"), GroupValues(claims, groupClaim), trustedUsername?.Trim(), trustedEmail)
        {
            IdentifiersVouched = preset.IsEntra ? IsHomeTenantUser(claims, issuer, provider) : preset.LoginClaim is not null || provider.TrustUsernames,
        };
    }

    /// <summary>
    /// An Entra member of the configured tenant: the token's tenant (<c>tid</c>) is the issuer's, matches the configured
    /// tenant id when that is one, and the user wasn't signed in by another identity provider (<c>idp</c>, set for guests).
    /// </summary>
    private static bool IsHomeTenantUser(JsonElement claims, string issuer, OidcProviderSettings provider)
    {
        var tenant = NonEmpty(claims, "tid");
        if (tenant is null || !issuer.Contains($"/{tenant}/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Guid.TryParse(provider.TenantId, out var configured) && (!Guid.TryParse(tenant, out var actual) || actual != configured))
        {
            return false;
        }

        return NonEmpty(claims, "idp") is not { } idp || string.Equals(idp, issuer, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when Entra left the groups out because there are too many (it then names the claim in <c>_claim_names</c>),
    /// so they must be read from Graph.
    /// </summary>
    public static bool HasGroupOverage(JsonElement claims, string groupClaim) =>
        GroupValues(claims, groupClaim).Count == 0 &&
        claims.TryGetProperty("_claim_names", out var names) &&
        names.ValueKind == JsonValueKind.Object &&
        names.TryGetProperty(groupClaim, out _);

    /// <summary>A string is one group, an array its items, an object (Zitadel's roles) its property names.</summary>
    internal static List<string> GroupValues(JsonElement claims, string groupClaim)
    {
        if (claims.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(groupClaim) || !claims.TryGetProperty(groupClaim, out var value))
        {
            return [];
        }

        IEnumerable<string?> values = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()],
            JsonValueKind.Array => value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null),
            JsonValueKind.Object => value.EnumerateObject().Select(p => p.Name),
            _ => [],
        };
        return [.. values.OfType<string>().Where(v => v.Length > 0)];
    }

    private static string? NonEmpty(JsonElement claims, string name) =>
        OidcHttp.StringOf(claims, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool IsEmail(string value) =>
        MailAddress.TryCreate(value, out var address) && address.Address == value;
}
