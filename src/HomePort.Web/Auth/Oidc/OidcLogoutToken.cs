using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;

namespace HomePort.Web.Auth.Oidc;

/// <summary>Who a valid logout token signs out: a provider session (<see cref="Sid"/>), a person (<see cref="Sub"/>), or that person's one session.</summary>
internal sealed record LogoutRequest(string? Sid, string? Sub, string Jti, DateTimeOffset KeepUntil);

/// <summary>
/// Checks a back-channel <c>logout_token</c> (OpenID Connect Back-Channel Logout 1.0, §2.6): signed by one of the
/// provider's keys (the pinned ones when there are pins) with an accepted algorithm, from its issuer, for HomePort's
/// client id, issued within the last few minutes, with the back-channel logout event, a <c>jti</c>, a <c>sid</c>
/// and/or <c>sub</c>, and no <c>nonce</c> (which would make it an ID token).
/// </summary>
internal static class OidcLogoutToken
{
    public const string BackChannelEvent = "http://schemas.openid.net/event/backchannel-logout";

    /// <summary>How old a logout token may be; the replay check remembers its <c>jti</c> at least that long.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    /// <summary>The request the token makes. Throws <see cref="OidcSignInException"/> saying what's wrong with it.</summary>
    public static async Task<LogoutRequest> ValidateAsync(
        OidcHttp oidc, OidcDiscovery discovery, string clientId, string logoutToken, IReadOnlyCollection<string> pinnedKeys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Anyone can post here: a token that doesn't even claim to be from this provider for HomePort is turned away
        // before any signature work (or reading the provider's keys again).
        if (!ClaimsToBeFor(logoutToken, discovery.Issuer, clientId))
        {
            throw Invalid("it isn't from this provider for HomePort");
        }

        var (token, claims) = await IdTokenValidator.ValidateSignedAsync(oidc, discovery, clientId, logoutToken, pinnedKeys, checkLifetime: false, cancellationToken);
        return Check(token, claims, clientId, now);
    }

    /// <summary>The claim checks, after the signature, issuer and audience checked out.</summary>
    internal static LogoutRequest Check(JsonWebToken token, JsonElement claims, string clientId, DateTimeOffset now)
    {
        // Unlike an ID token, a logout token for several audiences needn't name an authorized party (Back-Channel Logout
        // §2.4, the audience already checked out); one that names another application is still refused.
        if (claims.TryGetProperty("azp", out var authorizedParty) && (authorizedParty.ValueKind != JsonValueKind.String || authorizedParty.GetString() != clientId))
        {
            throw Invalid("it was issued for a different application");
        }

        if (!TryGetSeconds(claims, "iat", out var issuedAt))
        {
            throw Invalid("it has no issue time (iat)");
        }

        var issued = DateTimeOffset.FromUnixTimeSeconds(issuedAt);
        if (issued > now + Skew || issued < now - MaxAge - Skew)
        {
            throw Invalid("it is too old or from the future (check the server's clock)");
        }

        if (claims.TryGetProperty("exp", out _) && (!TryGetSeconds(claims, "exp", out var expires) || DateTimeOffset.FromUnixTimeSeconds(expires) < now - Skew))
        {
            throw Invalid("it has expired");
        }

        if (claims.TryGetProperty("nonce", out _))
        {
            throw Invalid("it carries a nonce, so it isn't a logout token");
        }

        if (!claims.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Object ||
            !events.TryGetProperty(BackChannelEvent, out var logoutEvent) || logoutEvent.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("it doesn't carry the back-channel logout event");
        }

        if (OidcHttp.StringOf(claims, "jti") is not { Length: > 0 and <= 500 } jti)
        {
            throw Invalid("it has no token id (jti)");
        }

        var sid = OidcHttp.StringOf(claims, "sid") is { Length: > 0 } s ? s : null;
        var sub = OidcHttp.StringOf(claims, "sub") is { Length: > 0 } u ? u : null;
        if (sid is null && sub is null)
        {
            throw Invalid("it names neither a session (sid) nor a person (sub)");
        }

        return new LogoutRequest(sid, sub, jti, issued + MaxAge + Skew + Skew);
    }

    // Read without checking anything: only to decide whether the token is worth checking.
    private static bool ClaimsToBeFor(string jwt, string? issuer, string clientId)
    {
        try
        {
            var token = new JsonWebToken(jwt);
            return issuer is not null && token.Issuer == issuer && token.Audiences.Contains(clientId, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or Microsoft.IdentityModel.Tokens.SecurityTokenException or JsonException)
        {
            return false;
        }
    }

    private static bool TryGetSeconds(JsonElement claims, string name, out long seconds)
    {
        seconds = 0;
        return claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out seconds) &&
               seconds is > 0 and < 253402300800;
    }

    private static OidcSignInException Invalid(string reason) => new($"The logout token didn't pass HomePort's checks: {reason}.");
}
