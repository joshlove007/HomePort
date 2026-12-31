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
/// identity provider. Taking it deletes the cookie, and the callback records the state in
/// <see cref="OidcConsumedStates"/>, so each attempt can be finished once even if someone replays the cookie.
/// </summary>
internal sealed record OidcPending(string Provider, string State, string Nonce, string Verifier, long Created, string? ReturnUrl, int? LinkUserId)
{
    public const string Cookie = "homeport_oidc";
    public const string CookiePath = "/api/v2/oidc";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>This attempt already asked the provider once more for a second step, so it isn't asked again.</summary>
    public bool Retried { get; init; }

    /// <summary>Set for a re-check (<c>prompt=none</c>) of the session with this handle (<c>SessionConsole.Handle</c>) rather than a sign-in.</summary>
    public string? Recheck { get; init; }

    /// <summary>Set to confirm a sensitive action (<c>OidcConfirm</c>) for the session with this handle rather than sign in.</summary>
    public string? Confirm { get; init; }

    /// <summary>With <see cref="Confirm"/>: to link or unlink a sign-in (<see cref="SignInProof"/>), not for a sensitive action.</summary>
    public bool ForSignIns { get; init; }

    /// <summary>With <see cref="LinkUserId"/>: the ticket the link started with (<see cref="OidcLinkTickets"/>).</summary>
    public string? LinkTicket { get; init; }

    /// <summary>When this attempt began, in milliseconds (<see cref="Created"/> is whole seconds): a logout from then on ends it.</summary>
    public long StartedMs { get; init; }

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
        linkUserId)
    {
        StartedMs = now.ToUnixTimeMilliseconds(),
    };

    /// <summary>The PKCE S256 challenge: base64url of the verifier's SHA-256, no padding.</summary>
    [JsonIgnore]
    public string CodeChallenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public bool IsExpired(DateTimeOffset now) => now - DateTimeOffset.FromUnixTimeSeconds(Created) > Lifetime;

    public bool Matches(string providerId, string state) =>
        Provider == providerId && state.Length > 0 && FixedTimeEquals(State, state);

    public void Save(HttpContext http) =>
        FlowCookies.Append(http, Cookie, Protector(http).Protect(JsonSerializer.Serialize(this)), Options(http, KeepFor));

    /// <summary>Marks this sign-in as finished server-side, unless it already was or too many are remembered right now.</summary>
    public StateUse TryConsume(HttpContext http) =>
        http.RequestServices.GetRequiredService<OidcConsumedStates>().TryConsume(State, DateTimeOffset.FromUnixTimeSeconds(Created) + Lifetime);

    /// <summary>The pending sign-in this browser started, or null; either way the cookie is deleted.</summary>
    public static OidcPending? Take(HttpContext http)
    {
        var cookie = FlowCookies.Read(http, Cookie);
        FlowCookies.Delete(http, Cookie, Options(http, null));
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
