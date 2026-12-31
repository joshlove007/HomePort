using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>How the signed-in person can confirm it's them before linking or unlinking a sign-in; only for showing it.</summary>
/// <param name="Code">With the current code from their authenticator app.</param>
/// <param name="Password">With their password, HomePort's or the directory's.</param>
/// <param name="Providers">With a fresh sign-in at one of these, linked before this session began.</param>
/// <param name="SecondStep">That sign-in has to prove a second step.</param>
/// <param name="Confirmed">They just did, so the next click counts.</param>
internal sealed record SignInProofOffer(bool Code, bool Password, IReadOnlyList<StepUpProvider> Providers, bool SecondStep, bool Confirmed)
{
    public static SignInProofOffer None { get; } = new(false, false, [], false, false);

    /// <summary>There's nothing to ask for, so only a sign-in just now counts.</summary>
    public bool SignInAgain => !Code && !Password && Providers.Count == 0 && !Confirmed;
}

/// <summary>Why linking or unlinking didn't go on.</summary>
internal enum SignInProofProblem
{
    /// <summary>Nothing given yet: ask.</summary>
    Ask,
    WrongCode,
    WrongPassword,

    /// <summary>Too many wrong ones, or the password can't be checked right now.</summary>
    Wait,
}

/// <summary>
/// Confirming it's them before someone links or unlinks a sign-in of their own account. A linked sign-in outlives a
/// password change, so whoever holds an open session mustn't get to add one. It asks everybody, whatever Admin &gt;
/// Sign-in says about sensitive actions, for the strongest thing they have:
/// <list type="bullet">
/// <item>a HomePort code, or single sign-on with a second step where that stands in for one (<see cref="StepUp"/>);</item>
/// <item>else their password, or a fresh sign-in at a provider that's already linked;</item>
/// <item>else (Plex only, say) this session must have been signed in within <see cref="JustNow"/>, which anyone can do.</item>
/// </list>
/// While HomePort follows SHIP, the provider is that SHIP and nobody else, and there's no password. The Local account is as ever.
/// A fresh sign-in at a provider is remembered here for one use, bound to the session and the account's security stamp.
/// </summary>
internal static class SignInProof
{
    public const string CodePurpose = "link-code";

    public static readonly TimeSpan JustNow = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan Remembered = TimeSpan.FromMinutes(5);

    public static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        await FindUserAsync(services, caller, cancellationToken) is { } user ? await OfferAsync(services, caller, user, cancellationToken) : SignInProofOffer.None;

    /// <summary>
    /// The security stamp the person was confirmed under, which must still hold when the change is saved, or what's missing.
    /// A code and a remembered sign-in are used up.
    /// </summary>
    public static async Task<(string? Stamp, SignInProofProblem Problem)> CheckAsync(HttpContext http, CurrentUser caller, string? code, string? password)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        if (await FindUserAsync(services, caller, cancellationToken) is not { } user)
        {
            return (null, SignInProofProblem.Ask);
        }

        var offer = await OfferAsync(services, caller, user, cancellationToken);
        if (offer.Confirmed)
        {
            services.GetRequiredService<IMemoryCache>().Remove(Key(caller.SessionId!));
            return (user.SecurityStamp, default);
        }

        if (offer.Code && !string.IsNullOrWhiteSpace(code))
        {
            return await FreshCode.CheckCodeAsync(AdminCall.ForPage(services, caller), user, code, CodePurpose, cancellationToken) switch
            {
                FreshCodeResult.Ok => (user.SecurityStamp, default),
                FreshCodeResult.Limited => (null, SignInProofProblem.Wait),
                _ => (null, SignInProofProblem.WrongCode),
            };
        }

        if (offer.Password && !string.IsNullOrEmpty(password))
        {
            var (stamp, error) = await OwnerConfirmation.CheckAsync(http, user, password, string.Empty);
            return (stamp, error is null ? default : error.Code == OwnerConfirmation.PasswordRefused ? SignInProofProblem.WrongPassword : SignInProofProblem.Wait);
        }

        return (null, SignInProofProblem.Ask);
    }

    /// <summary>The person just signed in again at a provider that was linked already (<see cref="OidcConfirm"/>).</summary>
    public static void Remember(IServiceProvider services, string sessionId, string stamp, string providerId, string issuer) =>
        services.GetRequiredService<IMemoryCache>().Set(Key(sessionId), new FreshSignIn(stamp, providerId, issuer), Remembered);

    private static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, User user, CancellationToken cancellationToken)
    {
        var sessionId = caller.SessionId!;
        var db = services.GetRequiredService<HomePortDb>();
        var following = await ShipMode.FollowsAsync(db, user, cancellationToken);
        if (services.GetRequiredService<IMemoryCache>().TryGetValue(Key(sessionId), out FreshSignIn? fresh) && fresh!.Stamp == user.SecurityStamp &&
            (!following || await ShipMode.IsShipAsync(db, fresh.Provider, fresh.Issuer, cancellationToken)))
        {
            return SignInProofOffer.None with { Confirmed = true };
        }

        var settings = await StepUp.SettingsAsync(services, cancellationToken);
        var secondStep = (await StepUp.SsoAsync(services, user.Id, sessionId, settings, cancellationToken)).CanConfirm;
        if (Totp.IsUsableSecret(await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken)))
        {
            return new(true, false, secondStep, true, false);
        }

        // Their single sign-on confirms sensitive actions, and so would the new link: a password alone doesn't get there.
        if (secondStep.Count > 0 && settings.Required && GroupLevels.Allows(user.GroupId, GroupLevels.CoAdmin))
        {
            return new(false, false, secondStep, true, false);
        }

        var password = !following && await HasPasswordAsync(services, user, cancellationToken);
        var linked = await StepUp.LinkedProvidersAsync(services, user.Id, sessionId, cancellationToken);
        return new(false, password, linked, false,
            Confirmed: !password && linked.Count == 0 && await SignedInJustNowAsync(services, sessionId, following, cancellationToken));
    }

    // Sign-in set to the directory only makes every account look like a directory one, also those that never used it.
    private static async Task<bool> HasPasswordAsync(IServiceProvider services, User user, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        return await PasswordChange.OfferAsync(db, user, ldap, cancellationToken) switch
        {
            PasswordChangeOffer.Available => true,
            PasswordChangeOffer.Directory => user.AuthSource == DirectoryIdentity.Provider ||
                await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken),
            _ => false,
        };
    }

    private static async Task<bool> SignedInJustNowAsync(IServiceProvider services, string sessionId, bool following, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var since = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime - JustNow;
        // Following SHIP, a password or another provider from just before doesn't count.
        var methods = following ? (await ShipMode.ProviderIdsAsync(db, cancellationToken)).Select(OidcSessionInfo.MethodFor).ToList() : null;
        return await db.Sessions.AnyAsync(s => s.Id == sessionId && !s.Revoked && s.Created > since && (methods == null || methods.Contains(s.Method!)), cancellationToken);
    }

    private static async Task<User?> FindUserAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        caller is { Id: { } id, SessionId: not null }
            ? await services.GetRequiredService<HomePortDb>().Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken)
            : null;

    private sealed record FreshSignIn(string Stamp, string Provider, string Issuer);

    private static string Key(string sessionId) => "sign-in-proof:" + sessionId;
}
