using System.Text.Json;
using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A single sign-on waiting for the person's HomePort two-factor code: everything needed to finish it.</summary>
internal sealed record OidcTwoStepState(OidcSessionInfo Session, Dictionary<string, string> ProviderTokens, string ReturnUrl, OidcAccountUpdate Account)
{
    // The generated ToString would print the provider's tokens.
    public override string ToString() => $"OidcTwoStepState {{ Provider = {Session.ProviderId} }}";
}

/// <summary>
/// HomePort's own two-factor step after a single sign-on (when a provider's two-factor setting asks for it): the callback
/// checks everything, then parks the finished sign-in in <see cref="TwoFactorPending"/> (encrypted, five minutes,
/// bound to the account's security stamp) and sends the browser to the sign-in page, which asks for the code. No
/// session exists until the code checks out. The page finds the challenge through a short-lived cookie, never the URL.
/// </summary>
internal static class OidcTwoStep
{
    public const string Cookie = "homeport_oidc_2fa";
    public const string QueryFlag = "twostep";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Parks the sign-in and returns where to send the browser. Throws when too many are waiting.</summary>
    public static string Begin(HttpContext http, User user, OidcTwoStepState state)
    {
        var pending = http.RequestServices.GetRequiredService<TwoFactorPending>();
        var key = pending.Add(
            new TwoFactorPending.Entry(user.Id, state.Session.Method, Created: false, Remember: true, state.ReturnUrl, user.SecurityStamp),
            JsonSerializer.Serialize(state))
            ?? throw new OidcSignInException(OidcErrors.TooManySignIns);
        FlowCookies.Append(http, Cookie, key, Options(http, Lifetime));
        return $"{http.Request.PathBase}{AuthSetup.SignInPath}?{QueryFlag}=1";
    }

    /// <summary>The waiting challenge this browser was sent to the sign-in page with, if any.</summary>
    public static string? PendingKey(HttpContext http) => FlowCookies.Read(http, Cookie) is { Length: > 0 } key ? key : null;

    /// <summary>Whether a <see cref="TwoFactorPending"/> entry is a single sign-on waiting for its code.</summary>
    public static bool IsSingleSignOn(TwoFactorPending.Entry entry) => OidcSessionInfo.ProviderOf(entry.Method) is not null;

    /// <summary>
    /// Finishes the sign-in once the code checked out (<paramref name="payload"/> is what <see cref="Begin"/> parked).
    /// False when the provider isn't usable any more, the account can't sign in now, or its security stamp is no longer
    /// <paramref name="expectedStamp"/> (the challenge's) once the session exists.
    /// </summary>
    public static async Task<bool> CompleteAsync(HttpContext http, User user, string payload, string expectedStamp, string code, CancellationToken cancellationToken)
    {
        FlowCookies.Delete(http, Cookie, Options(http, null));
        var state = JsonSerializer.Deserialize<OidcTwoStepState>(payload);
        if (state is null)
        {
            return false;
        }

        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken);
        if (!config.IsUsable(state.Session.ProviderId))
        {
            return false;
        }

        try
        {
            var finished = await OidcFlow.FinishSignInAsync(
                http, user, state.Session with { SecondFactor = OidcAssurance.ByHomePort }, state.ProviderTokens, state.Account, expectedStamp, cancellationToken, code);
            if (finished)
            {
                // As a password sign-in does: codes mistyped before this one don't count towards a lockout any more.
                http.RequestServices.GetRequiredService<SignInThrottle>().RecordSuccess(SignInThrottle.AccountKey(user.Id), SignInThrottle.AccountKey(user.Username));
            }

            return finished;
        }
        catch (OidcSignInException)
        {
            return false;
        }
    }

    /// <summary>The provider's name for the code page ("Signed in with ...").</summary>
    public static async Task<string?> ProviderNameAsync(HttpContext http, TwoFactorPending.Entry entry, CancellationToken cancellationToken)
    {
        if (OidcSessionInfo.ProviderOf(entry.Method) is not { } providerId || OidcPresets.Find(providerId) is not { } preset)
        {
            return null;
        }

        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken);
        return preset.NameFor(config.GetProvider(providerId));
    }

    private static CookieOptions Options(HttpContext http, TimeSpan? maxAge) => new()
    {
        Path = http.Request.PathBase + AuthSetup.SignInPath,
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
        MaxAge = maxAge,
    };
}
