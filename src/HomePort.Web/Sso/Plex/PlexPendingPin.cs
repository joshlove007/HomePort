using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Integrations.PlexTv;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Sso.Plex;

/// <summary>
/// The PIN someone is linking with, kept between "Link Plex account" and their return from plex.tv. Anyone holding the
/// PIN id and code could collect the token once it's approved, so it travels only in an encrypted, HttpOnly,
/// short-lived cookie bound to the person and the session that started it.
/// </summary>
internal sealed record PlexPendingPin(int UserId, string SessionId, long PinId, string Code)
{
    public const string CookieName = "homeport_plex_pin";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private const string CookiePath = "/account";
    private const string Purpose = "HomePort.Plex.PendingPin";

    [System.Text.Json.Serialization.JsonIgnore]
    public PlexPin Pin => new(PinId, Code);

    public override string ToString() => $"PlexPendingPin {{ UserId = {UserId}, PinId = {PinId} }}";

    public void Write(HttpContext http) =>
        http.Response.Cookies.Append(CookieName, Protector(http).Protect(JsonSerializer.Serialize(this), Lifetime), Options(http, Lifetime));

    /// <summary>The caller's pending PIN, or null when there's none, it expired, or another person or session started it.</summary>
    public static PlexPendingPin? Read(HttpContext http, CurrentUser caller)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrEmpty(value) || value.Length > 4096)
        {
            return null;
        }

        try
        {
            var pending = JsonSerializer.Deserialize<PlexPendingPin>(Protector(http).Unprotect(value));
            return pending is not null && pending.UserId == caller.Id && pending.SessionId == caller.SessionId ? pending : null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public static void Clear(HttpContext http) => http.Response.Cookies.Append(CookieName, string.Empty, Options(http, TimeSpan.Zero));

    private static ITimeLimitedDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).ToTimeLimitedDataProtector();

    // Lax so it comes along when plex.tv sends the browser back (a top-level GET from another site).
    private static CookieOptions Options(HttpContext http, TimeSpan maxAge) => new()
    {
        Path = CookiePath,
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        MaxAge = maxAge,
        Expires = maxAge == TimeSpan.Zero ? DateTimeOffset.UnixEpoch : null,
        IsEssential = true,
    };
}
