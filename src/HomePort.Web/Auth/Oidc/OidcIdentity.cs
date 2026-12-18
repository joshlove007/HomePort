using System.Net.Mail;
using System.Text.Json;

namespace HomePort.Web.Auth.Oidc;

/// <summary>Who signed in, as derived from the provider's claims (docs/spec/auth-and-sso.md §6.2 steps 3 to 6).</summary>
internal sealed record OidcIdentity(string Issuer, string Subject, string Username, string? Email, string? Picture, IReadOnlyList<string> Groups)
{
    /// <summary>
    /// Builds the identity. The link key is <c>(issuer, sub)</c>, except for Entra where it is <c>(tenant issuer, oid)</c>
    /// because Entra's <c>sub</c> differs per application.
    /// </summary>
    public static OidcIdentity From(JsonElement claims, string groupClaim, bool isEntra)
    {
        var issuer = OidcHttp.StringOf(claims, "iss") ?? string.Empty;
        var subject = (isEntra ? NonEmpty(claims, "oid") : null) ?? NonEmpty(claims, "sub")
            ?? throw new OidcSignInException(OidcErrors.NoUserInfo);

        var username = NonEmpty(claims, "preferred_username") ?? NonEmpty(claims, "username") ?? NonEmpty(claims, "name") ?? subject;
        var preferred = NonEmpty(claims, "preferred_username");
        var email = NonEmpty(claims, "email") ?? (preferred is not null && IsEmail(preferred) ? preferred : null);

        return new OidcIdentity(issuer, subject, username.Trim(), email?.Trim(), NonEmpty(claims, "picture"), GroupValues(claims, groupClaim));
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
