using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Checks an ID token the way Organizr doesn't (docs/spec/auth-and-sso.md §9 item 1): signature against the
/// provider's published keys, issuer, audience, expiry and the nonce HomePort sent.
/// </summary>
internal static class IdTokenValidator
{
    private static readonly string[] Algorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    /// <summary>
    /// The token's claims. Throws <see cref="OidcSignInException"/> when it doesn't check out. With
    /// <paramref name="pinnedKeys"/>, only those of the provider's keys count (<see cref="OidcKeyPins"/>).
    /// </summary>
    public static async Task<JsonElement> ValidateAsync(
        OidcHttp oidc, OidcDiscovery discovery, string clientId, string idToken, string expectedNonce, IReadOnlyCollection<string> pinnedKeys, CancellationToken cancellationToken)
    {
        var (token, claims) = await ValidateSignedAsync(oidc, discovery, clientId, idToken, pinnedKeys, checkLifetime: true, cancellationToken);
        if (!AuthorizedPartyMatches(token, claims, clientId))
        {
            throw new OidcSignInException("The identity provider's sign-in token didn't pass HomePort's checks: it was issued for a different application.");
        }

        if (OidcHttp.StringOf(claims, "nonce") is not { } nonce || !OidcPending.FixedTimeEquals(nonce, expectedNonce))
        {
            throw new OidcSignInException(OidcErrors.InvalidNonce);
        }

        return claims;
    }

    /// <summary>
    /// Checks a token's signature (against the pinned keys when there are any), issuer and audience, and its lifetime
    /// when <paramref name="checkLifetime"/>; shared with logout tokens, which needn't expire. Throws
    /// <see cref="OidcSignInException"/>.
    /// </summary>
    internal static async Task<(JsonWebToken Token, JsonElement Claims)> ValidateSignedAsync(
        OidcHttp oidc, OidcDiscovery discovery, string clientId, string jwt, IReadOnlyCollection<string> pinnedKeys, bool checkLifetime, CancellationToken cancellationToken)
    {
        var keys = await KeysAsync(oidc, discovery, fresh: false, cancellationToken);
        var result = await ValidateWithKeysAsync(jwt, discovery, clientId, OidcKeyPins.Filter(keys, pinnedKeys), checkLifetime);
        if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // The provider may have rotated its keys since they were cached.
            keys = await KeysAsync(oidc, discovery, fresh: true, cancellationToken);
            result = await ValidateWithKeysAsync(jwt, discovery, clientId, OidcKeyPins.Filter(keys, pinnedKeys), checkLifetime);
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            var reason = Reason(result.Exception);
            // Say so when only the pin stands in the way, so an admin knows to pin a rotated key rather than look for a forgery.
            if (OidcKeyPins.Normalize(pinnedKeys).Count > 0 && result.Exception is (SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException) &&
                (await ValidateWithKeysAsync(jwt, discovery, clientId, keys, checkLifetime)).IsValid)
            {
                reason = "it was signed with a key that isn't pinned in HomePort (if the provider changed its key, an admin can pin the new one on the provider's page)";
            }

            throw new OidcSignInException($"The identity provider's sign-in token didn't pass HomePort's checks: {reason}.");
        }

        return (token, Payload(token));
    }

    // OpenID Connect Core 3.1.3.7: an azp must name HomePort, and a token for several audiences must carry one.
    internal static bool AuthorizedPartyMatches(JsonWebToken token, JsonElement claims, string clientId)
    {
        var hasAuthorizedParty = claims.TryGetProperty("azp", out var authorizedParty);
        return hasAuthorizedParty
            ? authorizedParty.ValueKind == JsonValueKind.String && authorizedParty.GetString() == clientId
            : token.Audiences.Count() <= 1;
    }

    private static async Task<IList<SecurityKey>> KeysAsync(OidcHttp oidc, OidcDiscovery discovery, bool fresh, CancellationToken cancellationToken)
    {
        try
        {
            return await oidc.GetSigningKeysAsync(discovery.JwksUri!, fresh, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new OidcProviderUnreachableException("The identity provider's signing keys couldn't be read. Try again in a moment.");
        }
    }

    private static Task<TokenValidationResult> ValidateWithKeysAsync(string jwt, OidcDiscovery discovery, string clientId, IList<SecurityKey> keys, bool checkLifetime) =>
        new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(jwt, new TokenValidationParameters
        {
            ValidIssuer = discovery.Issuer,
            ValidAudience = clientId,
            // Exactly HomePort's client id: "id/" is another audience.
            IgnoreTrailingSlashWhenValidatingAudience = false,
            IssuerSigningKeys = keys,
            ValidAlgorithms = Algorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = checkLifetime,
            ValidateLifetime = checkLifetime,
            ClockSkew = TimeSpan.FromMinutes(2),
            TryAllIssuerSigningKeys = true,
        });
    private static JsonElement Payload(JsonWebToken token)
    {
        using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.EncodedPayload));
        return document.RootElement.Clone();
    }

    private static string Reason(Exception? exception) => exception switch
    {
        SecurityTokenInvalidSignatureException or SecurityTokenSignatureKeyNotFoundException => "its signature is invalid",
        SecurityTokenInvalidAudienceException => "it was issued for a different client id",
        SecurityTokenInvalidIssuerException => "it came from an unexpected issuer",
        SecurityTokenExpiredException => "it has expired (check the server's clock)",
        SecurityTokenNotYetValidException => "it isn't valid yet (check the server's clock)",
        SecurityTokenInvalidAlgorithmException => "it uses an unsupported signing algorithm",
        _ => "it is malformed or invalid",
    };

}
