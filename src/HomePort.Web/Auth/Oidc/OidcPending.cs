using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// A sign-in in progress: what the callback needs to finish it. It travels in a short-lived cookie encrypted with
/// Data Protection, scoped to the OIDC routes and SameSite=Lax so it survives the top-level redirect back from the
/// identity provider. Each attempt has a cookie of its own (<see cref="OidcSlots"/>), found by the state that comes back, so
/// two tabs can be at a provider at once. Taking it deletes that cookie only, and the callback records the state in
/// <see cref="OidcConsumedStates"/>, so each attempt can be finished once even if someone replays the cookie.
/// </summary>
internal sealed record OidcPending(string Provider, string State, string Nonce, string Verifier, long Created, string? ReturnUrl, int? LinkUserId)
{
    /// <summary>The cookies' names, up to the slot's number.</summary>
    public const string CookiePrefix = "homeport_oidc_";

    public const string CookiePath = "/api/v2/oidc";

    /// <summary>
    /// A longer return address (in bytes) waits in <see cref="OidcReturnUrls"/>: a proxy refuses a request whose cookies
    /// together are too long (nginx at 8 KB), and that browser couldn't sign in until they expire.
    /// </summary>
    public const int LongestReturnUrl = 120;

    // "&" and "+" as they are; escaped they'd take six characters each.
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>This attempt already asked the provider once more for a second step, so it isn't asked again.</summary>
    public bool Retried { get; init; }

    /// <summary>Set for a re-check (<c>prompt=none</c>) of the session with this handle (<c>SessionConsole.Handle</c>) rather than a sign-in.</summary>
    public string? Recheck { get; init; }

    /// <summary>Set to confirm a sensitive action (<c>OidcConfirm</c>) for the session with this handle rather than sign in.</summary>
    public string? Confirm { get; init; }

    /// <summary>With <see cref="Confirm"/>: to change how they sign in (<see cref="SignInProof"/>), not for a sensitive action.</summary>
    public bool ForSignIns { get; init; }

    /// <summary>With <see cref="LinkUserId"/>: the ticket the link started with (<see cref="OidcLinkTickets"/>).</summary>
    public string? LinkTicket { get; init; }

    /// <summary>Set when this asked SHIP to show who's signing in (<see cref="OidcChooser"/>), which an older one can't.</summary>
    public bool ChooseAccount { get; init; }

    /// <summary>Started after a session here had ended: an error, also cancelling, leaves the browser on the sign-in page.</summary>
    public bool StayOnError { get; init; }

    /// <summary>Set when this asks SHIP for a second step in place of a HomePort code (<see cref="OidcShipStep"/>): the account that code was for.</summary>
    public int? SecondStepFor { get; init; }

    /// <summary>With <see cref="SecondStepFor"/>: the waiting code step (<see cref="TwoFactorPending"/>), which ends when this gets them in.</summary>
    public string? SecondStepKey { get; init; }

    /// <summary>When this attempt began, in milliseconds (<see cref="Created"/> is whole seconds): a logout from then on ends it.</summary>
    public long StartedMs { get; init; }

    /// <summary>The provider's connection it started with (<see cref="OidcConnection.IdOf"/>). Null in one from before HomePort kept it, which fits none.</summary>
    public string? Connection { get; init; }

    // Longer than Lifetime so a late callback hears "took longer than 10 minutes" rather than "already used".
    internal static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    // A confirmation's state starts with it, so an answer whose cookie is gone still goes back there, not to the sign-in page.
    private const char ConfirmMark = 'c';

    // The same for confirming a change to how they sign in (ForSignIns), which goes back to the account page.
    private const char SignInsMark = 's';

    private const int StateLength = 32;

    /// <summary>
    /// Fresh state and nonce (32 random hex digits) and PKCE verifier (32 random bytes, hex), as Organizr makes them, but
    /// the state's last digit is the slot its cookie is in.
    /// </summary>
    public static OidcPending Create(string providerId, DateTimeOffset now, string? returnUrl, int? linkUserId, int slot, bool confirm = false, bool forSignIns = false) => new(
        providerId,
        (!confirm ? string.Empty : forSignIns ? SignInsMark.ToString() : ConfirmMark.ToString()) + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(StateLength / 2))[..^1] + slot.ToString(CultureInfo.InvariantCulture),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
        now.ToUnixTimeSeconds(),
        returnUrl,
        linkUserId)
    {
        ForSignIns = forSignIns,
        StartedMs = now.ToUnixTimeMilliseconds(),
    };

    /// <summary>The PKCE S256 challenge: base64url of the verifier's SHA-256, no padding.</summary>
    [JsonIgnore]
    public string CodeChallenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public bool IsExpired(DateTimeOffset now) => now - DateTimeOffset.FromUnixTimeSeconds(Created) > Lifetime;

    public bool Matches(string providerId, string state) =>
        Provider == providerId && state.Length > 0 && FixedTimeEquals(State, state);

    public void Save(HttpContext http)
    {
        var saved = this;
        if (ReturnUrl is not null && JsonEncodedText.Encode(ReturnUrl, Json.Encoder).EncodedUtf8Bytes.Length > LongestReturnUrl)
        {
            http.RequestServices.GetRequiredService<OidcReturnUrls>().Keep(State, ReturnUrl);
            saved = this with { ReturnUrl = null };
        }

        FlowCookies.Append(http, CookieFor(State)!, Protector(http).Protect(JsonSerializer.Serialize(saved, Json)), Options(http, KeepFor));
    }

    /// <summary>Marks this sign-in as finished server-side, unless it already was or too many are remembered right now.</summary>
    public StateUse TryConsume(HttpContext http) =>
        http.RequestServices.GetRequiredService<OidcConsumedStates>().TryConsume(State, DateTimeOffset.FromUnixTimeSeconds(Created) + Lifetime);

    /// <summary>
    /// The attempt this browser started with <paramref name="state"/>, or null; its cookie is deleted. One that took its
    /// place since is left alone.
    /// </summary>
    public static OidcPending? Take(HttpContext http, string state)
    {
        if (CookieFor(state) is not { } name || FlowCookies.Read(http, name) is not { Length: > 0 } cookie)
        {
            return null;
        }

        var pending = Read(http, cookie);
        if (pending is not null && !FixedTimeEquals(pending.State, state))
        {
            return null;
        }

        FlowCookies.Delete(http, name, Options(http, null));
        return pending is { ReturnUrl: null }
            ? pending with { ReturnUrl = http.RequestServices.GetRequiredService<OidcReturnUrls>().Find(pending.State) }
            : pending;
    }

    /// <summary>When the attempt in this browser's <paramref name="slot"/> began (<see cref="StartedMs"/>), or null when it's free.</summary>
    public static long? StartedIn(HttpContext http, int slot) =>
        FlowCookies.Read(http, CookiePrefix + slot.ToString(CultureInfo.InvariantCulture)) is { Length: > 0 } cookie ? Read(http, cookie)?.StartedMs : null;

    private static OidcPending? Read(HttpContext http, string cookie)
    {
        try
        {
            return JsonSerializer.Deserialize<OidcPending>(Protector(http).Unprotect(cookie), Json);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a confirmation (<see cref="Confirm"/>) was started with <paramref name="state"/>, by its looks: anyone can make one up.</summary>
    public static bool IsConfirmation(string state) => state.Length == StateLength + 1 && state[0] is ConfirmMark or SignInsMark && CookieFor(state) is not null;

    /// <summary>Whether that confirmation was <see cref="ForSignIns"/>, by its looks as well.</summary>
    public static bool IsForSignIns(string state) => IsConfirmation(state) && state[0] == SignInsMark;

    // The state comes from the address, so only a slot's own digit names a cookie.
    private static string? CookieFor(string state) =>
        state.Length is StateLength or StateLength + 1 && state[^1] is >= '0' and < (char)('0' + OidcSlots.Count) ? CookiePrefix + state[^1] : null;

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
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(IdentityProtectionNames.HomePort.OidcStatePurpose);
}
