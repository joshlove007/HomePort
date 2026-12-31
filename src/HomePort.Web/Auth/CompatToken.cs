using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Web.Auth;

/// <summary>
/// What an Organizr-compatible session token says. <see cref="SessionId"/> names the HomePort session behind it, and
/// <see cref="PlainHost"/> the host it was issued for over plain http (null over https, and in older tokens).
/// </summary>
internal sealed record CompatTokenClaims(
    int UserId,
    string Name,
    string? Email,
    string? Image,
    string Group,
    int GroupId,
    string? SessionId,
    DateTimeOffset IssuedAt,
    DateTimeOffset Expires,
    string? PlainHost = null);

/// <summary>
/// The token in the <c>organizr_token_&lt;uuid&gt;</c> cookie: an HS256 JWT with the claims docs/spec/auth-and-sso.md §3
/// lists, plus <c>sid</c>. Unlike Organizr, HomePort checks the signature as well as the session behind it.
/// </summary>
internal static class CompatToken
{
    public const string Issuer = "Organizr";

    /// <summary>Organizr's constant <c>jti</c>; nothing relies on it.</summary>
    public const string TokenId = "4f1g23a12aa";

    private static readonly byte[] Header = Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"HS256"}""");

    // A little slack for clocks; Organizr itself rejects tokens issued in the future.
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public static string Create(CompatTokenClaims claims, string key)
    {
        var payload = new JsonObject
        {
            ["iss"] = Issuer,
            ["aud"] = Issuer,
            ["jti"] = TokenId,
            ["iat"] = claims.IssuedAt.ToUnixTimeSeconds(),
            ["nbf"] = claims.IssuedAt.ToUnixTimeSeconds(),
            ["exp"] = claims.Expires.ToUnixTimeSeconds(),
            ["name"] = claims.Name,
            ["email"] = claims.Email,
            ["image"] = claims.Image,
            ["group"] = claims.Group,
            ["groupID"] = claims.GroupId,
            ["userID"] = claims.UserId,
            ["sid"] = claims.SessionId,
        };
        if (claims.PlainHost is not null)
        {
            payload["http"] = claims.PlainHost;
        }

        var signingInput = Base64Url.EncodeToString(Header) + "." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        return signingInput + "." + Base64Url.EncodeToString(Sign(signingInput, key));
    }

    /// <summary>The claims of a well-formed token with a valid signature, issuer, audience and lifetime; otherwise null.</summary>
    public static CompatTokenClaims? Read(string? token, string key, DateTimeOffset now)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 3 } || !Base64Url.IsValid(parts[2]))
        {
            return null;
        }

        var signature = Base64Url.DecodeFromChars(parts[2]);
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(parts[0] + "." + parts[1], key)))
        {
            return null;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
            if (header.RootElement.ValueKind != JsonValueKind.Object ||
                !header.RootElement.TryGetProperty("alg", out var alg) || alg.ValueKind != JsonValueKind.String || alg.GetString() != "HS256")
            {
                return null;
            }

            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "iss") != Issuer || Text(root, "aud") != Issuer ||
                Number(root, "iat") is not { } issuedAt || Number(root, "exp") is not { } expires ||
                Number(root, "userID") is not (>= 0 and <= int.MaxValue and var userId))
            {
                return null;
            }

            var notBefore = Number(root, "nbf") ?? issuedAt;
            var issued = DateTimeOffset.FromUnixTimeSeconds(issuedAt);
            var expiry = DateTimeOffset.FromUnixTimeSeconds(expires);
            if (issued > now + ClockSkew || DateTimeOffset.FromUnixTimeSeconds(notBefore) > now + ClockSkew || expiry <= now)
            {
                return null;
            }

            return new CompatTokenClaims(
                (int)userId,
                Text(root, "name") ?? string.Empty,
                Text(root, "email"),
                Text(root, "image"),
                Text(root, "group") ?? string.Empty,
                (int)(Number(root, "groupID") ?? 0),
                Text(root, "sid"),
                issued,
                expiry,
                Text(root, "http"));
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static byte[] Sign(string signingInput, string key) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes(signingInput));

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Organizr writes ids as numbers; accept numeric strings too.
    private static long? Number(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number
        : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;
}
