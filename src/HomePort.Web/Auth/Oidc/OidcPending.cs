using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// A sign-in in progress: what the callback needs to finish it. It travels in a short-lived cookie encrypted with
/// Data Protection, scoped to the OIDC routes and SameSite=Lax so it survives the top-level redirect back from the
/// identity provider. Taking it deletes the cookie, and its state is also registered server-side in
/// <see cref="OidcStateStore"/>, which the callback consumes, so each attempt can be finished once even if someone
/// replays the cookie.
/// </summary>
internal sealed record OidcPending(string Provider, string State, string Nonce, string Verifier, long Created, string? ReturnUrl, int? LinkUserId)
{
    public const string Cookie = "homeport_oidc";
    public const string CookiePath = "/api/v2/oidc";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    // Longer than Lifetime so a late callback hears "took longer than 10 minutes" rather than "already used".
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    /// <summary>Fresh state and nonce (16 random bytes, hex) and PKCE verifier (32 random bytes, hex), as Organizr makes them.</summary>
    public static OidcPending Create(string providerId, DateTimeOffset now, string? returnUrl, int? linkUserId) => new(
        providerId,
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
        now.ToUnixTimeSeconds(),
        returnUrl,
        linkUserId);

    /// <summary>The PKCE S256 challenge: base64url of the verifier's SHA-256, no padding.</summary>
    [JsonIgnore]
    public string CodeChallenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public bool IsExpired(DateTimeOffset now) => now - DateTimeOffset.FromUnixTimeSeconds(Created) > Lifetime;

    public bool Matches(string providerId, string state) =>
        Provider == providerId && state.Length > 0 && FixedTimeEquals(State, state);

    public void Save(HttpContext http)
    {
        http.RequestServices.GetRequiredService<OidcStateStore>().Add(State, KeepFor);
        http.Response.Cookies.Append(Cookie, Protector(http).Protect(JsonSerializer.Serialize(this)), Options(http, KeepFor));
    }

    /// <summary>Marks this sign-in as finished server-side. False when it already was, or was never started here.</summary>
    public bool TryConsume(HttpContext http) => http.RequestServices.GetRequiredService<OidcStateStore>().TryConsume(State);

    /// <summary>The pending sign-in this browser started, or null; either way the cookie is deleted.</summary>
    public static OidcPending? Take(HttpContext http)
    {
        var cookie = http.Request.Cookies[Cookie];
        http.Response.Cookies.Delete(Cookie, Options(http, null));
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OidcPending>(Protector(http).Unprotect(cookie));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    // The generated ToString would print the verifier.
    public override string ToString() => $"OidcPending {{ Provider = {Provider} }}";

    private static CookieOptions Options(HttpContext http, TimeSpan? maxAge) => new()
    {
        Path = http.Request.PathBase + CookiePath,
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
        MaxAge = maxAge,
    };

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Oidc.State");
}
