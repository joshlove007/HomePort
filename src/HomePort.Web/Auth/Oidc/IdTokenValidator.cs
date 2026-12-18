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

    /// <summary>The token's claims. Throws <see cref="OidcSignInException"/> when it doesn't check out.</summary>
    public static async Task<JsonElement> ValidateAsync(OidcHttp oidc, OidcDiscovery discovery, string clientId, string idToken, string expectedNonce, CancellationToken cancellationToken)
    {
        var result = await ValidateWithKeysAsync(idToken, discovery, clientId, await KeysAsync(oidc, discovery, fresh: false, cancellationToken));
        if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // The provider may have rotated its keys since they were cached.
            result = await ValidateWithKeysAsync(idToken, discovery, clientId, await KeysAsync(oidc, discovery, fresh: true, cancellationToken));
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            throw new OidcSignInException($"The identity provider's sign-in token didn't pass HomePort's checks: {Reason(result.Exception)}.");
        }

        var claims = Payload(token);
        // OpenID Connect Core 3.1.3.7: an azp must name HomePort, and a token for several audiences must carry one.
        var hasAuthorizedParty = claims.TryGetProperty("azp", out var authorizedParty);
        if ((hasAuthorizedParty && (authorizedParty.ValueKind != JsonValueKind.String || authorizedParty.GetString() != clientId)) ||
            (!hasAuthorizedParty && token.Audiences.Count() > 1))
        {
            throw new OidcSignInException("The identity provider's sign-in token didn't pass HomePort's checks: it was issued for a different application.");
        }

        if (OidcHttp.StringOf(claims, "nonce") is not { } nonce || !OidcPending.FixedTimeEquals(nonce, expectedNonce))
        {
            throw new OidcSignInException(OidcErrors.InvalidNonce);
        }

        return claims;
    }

    private static async Task<IList<SecurityKey>> KeysAsync(OidcHttp oidc, OidcDiscovery discovery, bool fresh, CancellationToken cancellationToken)
    {
        try
        {
            return await oidc.GetSigningKeysAsync(discovery.JwksUri!, fresh, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new OidcSignInException("The identity provider's signing keys couldn't be read. Try again in a moment.");
        }
    }

    private static Task<TokenValidationResult> ValidateWithKeysAsync(string idToken, OidcDiscovery discovery, string clientId, IList<SecurityKey> keys) =>
        new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = discovery.Issuer,
            ValidAudience = clientId,
            // Exactly HomePort's client id: "id/" is another audience.
            IgnoreTrailingSlashWhenValidatingAudience = false,
            IssuerSigningKeys = keys,
            ValidAlgorithms = Algorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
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
