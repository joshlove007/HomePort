using System.Text.Json;
using HomePort.Data;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// What a single sign-on session remembers about its sign-in at the provider (the <see cref="Session"/> columns):
/// <c>amr</c>, <c>acr</c>, <c>auth_time</c>, the provider's <c>sid</c>, who checked the second step, when the password
/// expires (SHIP's <c>ship_pwd_expires_at</c>) and, only when the provider signs out with HomePort, the encrypted ID token
/// for <c>id_token_hint</c>.
/// </summary>
internal sealed record OidcSessionInfo(
    string ProviderId, string? Amr, string? Acr, DateTime? AuthTime, string? Sid, string? SecondFactor, string? IdTokenHint,
    DateTime? PasswordExpires = null, bool PasswordNeverExpires = false, bool AuthTimeAhead = false, DateTime? Issued = null)
{
    /// <summary>What's wrong with the time in an answer that counts all the same.</summary>
    public OidcTimeFault? TimeFault => AuthTimeAhead ? OidcTimeFault.ClockAhead : AuthTime is null ? OidcTimeFault.Missing : null;

    private const int MaxClaimLength = 200;

    /// <summary>How far ahead of HomePort's clock <c>auth_time</c> may be (SHIP's docs/suite/sign-in-profile.md).</summary>
    private static readonly TimeSpan MaxAhead = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Read from the ID token's own claims (never userinfo's). An <c>auth_time</c> in the future counts as none: with the
    /// provider's clock ahead, an old sign-in would look new. <see cref="AuthTimeAhead"/> says that's why it's missing.
    /// </summary>
    public static OidcSessionInfo From(string providerId, JsonElement idClaims, string? secondFactor, string? protectedIdToken, DateTime now)
    {
        var amr = OidcAssurance.Amr(idClaims);
        var signedIn = Time(idClaims, "auth_time");
        var ahead = signedIn > now + MaxAhead;
        return new(
            providerId,
            Cut(amr.Count == 0 ? null : string.Join(' ', amr)),
            Cut(OidcHttp.StringOf(idClaims, "acr")),
            ahead ? null : signedIn,
            StoredSid(OidcHttp.StringOf(idClaims, "sid")),
            secondFactor,
            protectedIdToken,
            Time(idClaims, "ship_pwd_expires_at"),
            OidcHttp.StringOf(idClaims, "ship_pwd_expires_at") == "never",
            ahead,
            Time(idClaims, "iat"));
    }

    // Seconds since 1970, as JWT times are, or an ISO 8601 text.
    private static DateTime? Time(JsonElement claims, string name)
    {
        if (!claims.TryGetProperty(name, out var claim))
        {
            return null;
        }

        if (claim.ValueKind == JsonValueKind.Number)
        {
            return claim.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
        }

        return claim.ValueKind == JsonValueKind.String && claim.TryGetDateTimeOffset(out var time) ? time.UtcDateTime : null;
    }

    public string Method => MethodFor(ProviderId);

    public static string MethodFor(string providerId) => $"oidc:{providerId}";

    /// <summary>The provider id in a session's <see cref="Session.Method"/>, or null when it isn't a single sign-on.</summary>
    public static string? ProviderOf(string? method) =>
        method is { Length: > 5 } && method.StartsWith("oidc:", StringComparison.Ordinal) ? method[5..] : null;

    public void ApplyTo(Session session, DateTime now)
    {
        session.Method = Method;
        session.Amr = Amr;
        session.Acr = Acr;
        session.AuthTime = AuthTime;
        session.ProviderSid = Sid;
        session.SecondFactor = SecondFactor;
        session.IdTokenHint = IdTokenHint;
        session.PasswordExpires = PasswordExpires;
        session.ProviderCheckedAt = now;
    }

    /// <summary>The ID token encrypted for <see cref="Session.IdTokenHint"/>.</summary>
    public static string ProtectIdToken(IServiceProvider services, string idToken) => Protector(services).Protect(idToken);

    /// <summary>The ID token back from <see cref="Session.IdTokenHint"/>, or null when it can't be read (keys replaced).</summary>
    public static string? UnprotectIdToken(IServiceProvider services, string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            return Protector(services).Unprotect(stored);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    // The generated ToString would print the encrypted token and the provider's session id.
    public override string ToString() => $"OidcSessionInfo {{ Provider = {ProviderId}, SecondFactor = {SecondFactor} }}";

    internal static string? Cut(string? value) => value is null ? null : value.Length <= MaxClaimLength ? value : value[..MaxClaimLength];

    private const string HashedSidPrefix = "sha256:";

    /// <summary>
    /// The provider's <c>sid</c> as <see cref="Session.ProviderSid"/> keeps it: as it is when shorter than 200 characters,
    /// else (or when it starts with <c>sha256:</c> itself) <c>sha256:</c> and its SHA-256 (hex), so two long ids that
    /// start the same never stand for each other. Logout requests are matched through this too. A stored value of exactly
    /// 200 characters is therefore always one from before (<see cref="LegacySid"/>).
    /// </summary>
    internal static string? StoredSid(string? sid) =>
        sid is null ? null
        : sid.Length < MaxClaimLength && !sid.StartsWith(HashedSidPrefix, StringComparison.Ordinal) ? sid
        : HashedSidPrefix + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sid)));

    /// <summary>Whether <see cref="Session.ProviderSid"/> holds the provider's own <c>sid</c>, not a hash or the start of one.</summary>
    internal static bool IsRawSid(string stored) => stored.Length is > 0 and < MaxClaimLength && !stored.StartsWith(HashedSidPrefix, StringComparison.Ordinal);

    /// <summary>
    /// How a session from before sids were hashed holds this one, when that differs from <see cref="StoredSid"/>: its first
    /// 200 characters (no new session stores 200 raw characters), or a short one starting with <c>sha256:</c> as it is.
    /// The latter could only match a new session's hash by someone sending that hash, which takes knowing its sid.
    /// </summary>
    internal static string? LegacySid(string? sid) => Cut(sid) is { } cut && cut != StoredSid(sid) ? cut : null;

    private static IDataProtector Protector(IServiceProvider services) =>
        services.GetRequiredService<IDataProtectionProvider>().CreateProtector(IdentityProtectionNames.HomePort.IdTokenHintPurpose);
}
