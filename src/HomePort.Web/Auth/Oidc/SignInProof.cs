using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>How the signed-in person can confirm it's them before changing how they sign in; only for showing it.</summary>
/// <param name="Code">With the current code from their authenticator app.</param>
/// <param name="Password">With their password, HomePort's or the directory's.</param>
/// <param name="Providers">With a fresh sign-in at one of these, linked before this session began.</param>
/// <param name="SecondStep">That sign-in has to prove a second step.</param>
/// <param name="Confirmed">They just did, so the next click counts.</param>
internal sealed record SignInProofOffer(bool Code, bool Password, IReadOnlyList<StepUpProvider> Providers, bool SecondStep, bool Confirmed)
{
    public static SignInProofOffer None { get; } = new(false, false, [], false, false);

    /// <summary>HomePort follows SHIP for this person, so only SHIP counts.</summary>
    public bool Following { get; init; }

    /// <summary>The fresh sign-in or password behind <see cref="Confirmed"/>, or null when it's their sign-in just now.</summary>
    public SignInProof.FreshSignIn? Remembered { get; init; }

    /// <summary>
    /// The one of <see cref="Providers"/> that didn't say clearly that a second step was used, so it may not be able to confirm:
    /// the other ways are offered as well (<see cref="OidcAssurance.SaysSecondFactor"/>).
    /// </summary>
    public string? Unclear { get; init; }

    /// <summary>Their single sign-on, or the part of it, that can't be used now. It's their second step all the same, so their password alone doesn't do.</summary>
    public IReadOnlyList<StepUpNotNow> NotNow { get; init; } = [];

    /// <summary>What they sign in with can't be read, so signing out could keep them out.</summary>
    public bool StaySignedIn { get; init; }

    /// <summary>What to do when there's nothing to ask for.</summary>
    public string Missing => StaySignedIn ? SignInProof.StaySignedInWords : NotNow.Count > 0 ? string.Join(" ", NotNow.Select(SignInProof.Words)) + " " + SignInProof.OtherWays : SecondStep ? FreshCode.NothingToConfirmWith : Following ? SignInProof.NeedsShip : SignInProof.NothingYet;

    /// <summary>There's nothing to ask for, so only a sign-in just now counts.</summary>
    public bool SignInAgain => !Code && !Password && Providers.Count == 0 && !Confirmed;
}

/// <summary>Why the change didn't go on.</summary>
internal enum SignInProofProblem
{
    /// <summary>Nothing given yet: ask.</summary>
    Ask,
    WrongCode,

    /// <summary>The right code, but it was used already.</summary>
    UsedCode,
    WrongPassword,

    /// <summary>Too many wrong ones, or the password can't be checked right now.</summary>
    Wait,

    /// <summary>Only the directory can check the password, and it doesn't answer.</summary>
    DirectoryDown,
}

/// <summary>
/// Confirming it's them before someone changes who gets in or what HomePort trusts. Whoever holds an open session mustn't get
/// to do that. It asks for the strongest thing they have:
/// <list type="bullet">
/// <item>a HomePort code, or single sign-on with a second step where that stands in for one (<see cref="StepUp"/>);</item>
/// <item>else their password, or a fresh sign-in at a provider that's already linked;</item>
/// <item>else (Plex only, say) this session must have been signed in within <see cref="JustNow"/>, which anyone can do.</item>
/// </list>
/// While HomePort follows SHIP, the provider is that SHIP and nobody else, and there's no password. The Local account is as ever.
/// <para>
/// What Admins do on the admin pages (<see cref="RequireAsync"/>) and in the admin API (<see cref="ForApiAsync"/>) belongs to a
/// <see cref="ConfirmGroup"/>, and <see cref="StepUpSettings"/> says when that asks: never, once in some hours, or every time.
/// One confirmation counts for the hours from when it was given (<see cref="RecordAsync"/>), in its session and while the
/// account's security stamp and level stay as they are. The next change can also use it once where every time asks: it's kept
/// for that for <see cref="JustNow"/>, and used up.
/// </para>
/// <para>
/// People's own two-factor sign-in, recovery codes and links keep their own confirmation (<see cref="CheckAsync"/>), whatever the
/// settings say: they prove the account is theirs.
/// </para>
/// </summary>
internal static class SignInProof
{
    public static readonly string CodePurpose = IdentityProtectionNames.HomePort.LinkCodePurpose;

    /// <summary>The wrong-code limit for what <see cref="AdminCall.ConfirmAsync"/> asks for.</summary>
    public const string SettingsPurpose = "settings-code";

    /// <summary>Where a password is given in a tab of its own, without scripts (<c>ConfirmBox</c> asks on the page).</summary>
    public const string PagePath = "/account/confirm";

    /// <summary>What to do with nothing to confirm with.</summary>
    public const string NothingYet =
        "There's nothing to confirm it's you with yet. Sign out and in again; if you use single sign-on, that can be enough. " +
        "Otherwise set up two-factor sign-in under Account > Security within 10 minutes. The admin command on the server works too.";

    /// <summary>As <see cref="NothingYet"/>, while HomePort follows SHIP: a password or a new code doesn't help then.</summary>
    public const string NeedsShip = "HomePort follows SHIP now, so confirm it's you with SHIP: sign out, choose \"Sign in with SHIP\" and come back here. When SHIP is down, use the Local account at " + LocalAccount.SignInPath + ".";

    /// <summary>Instead of any advice to sign out, while the settings they sign in with can't be read (<see cref="StaysSignedInAsync"/>).</summary>
    public const string StaySignedInWords =
        "Stay signed in: the settings you sign in with can't be read, so once you sign out you may not get back in until they're repaired. If nothing here can confirm it's you, " +
        "run the admin command on the server: admin local-account <user> makes the Local account, which signs in at " + LocalAccount.SignInPath + " and can repair them. Restoring a backup from before works too.";

    /// <summary>After why single sign-on can't confirm it now.</summary>
    public const string OtherWays = "If you can't wait for that, use the Local account at " + LocalAccount.SignInPath + " or the admin command on the server.";

    // How somebody confirmed: with one of these, or at a provider, with a second step or without.
    private const string ByCode = "code";
    private const string ByRecoveryCode = "recovery";
    internal const string ByPassword = "password";
    internal const string WithSecondStep = "mfa:";
    internal const string WithSignIn = "sso:";

    // Signed in there with a second step: counts only while that's trusted. And a second step the provider wasn't clear about,
    // which does for people's own account and nothing else.
    private const string AtSignIn = "in:";
    private const string WithUnclearStep = "unclear:";

    public static readonly TimeSpan JustNow = TimeSpan.FromMinutes(10);

    public static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken, bool justNow = true) =>
        await FindUserAsync(services, caller, cancellationToken) is { } user ? await OfferAsync(services, caller, user, justNow, cancellationToken, own: true) : SignInProofOffer.None;

    /// <summary>
    /// The security stamp the person was confirmed under, which must still hold when the change is saved, or what's missing.
    /// A code and a remembered sign-in are used up.
    /// </summary>
    public static async Task<(string? Stamp, SignInProofProblem Problem)> CheckAsync(HttpContext http, CurrentUser caller, string? code, string? password, bool justNow = true) =>
        await FindUserAsync(http.RequestServices, caller, http.RequestAborted) is { } user
            ? await CheckAsync(http, caller, user, code, password, justNow, own: true) is var (how, problem) && how is not null ? (user.SecurityStamp, default) : (null, problem)
            : (null, SignInProofProblem.Ask);

    // How they confirmed (By…), or what's missing.
    private static async Task<(string? How, SignInProofProblem Problem)> CheckAsync(
        HttpContext http, CurrentUser caller, User user, string? code, string? password, bool justNow, bool onPage = false, bool recoveryCode = false, bool own = false)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var offer = await OfferAsync(services, caller, user, justNow, cancellationToken, remembered: !onPage, own);
        if (offer.Confirmed)
        {
            services.GetRequiredService<IMemoryCache>().Remove(Key(caller.SessionId!));
            // Two requests at the same moment can't both use what's remembered.
            return offer.Remembered?.Use() == false ? (null, SignInProofProblem.Ask) : (offer.Remembered?.How ?? string.Empty, default);
        }

        if (offer.Code && !string.IsNullOrWhiteSpace(code))
        {
            var call = AdminCall.ForPage(services, caller);
            if (recoveryCode && Totp.LooksLikeRecoveryCode(code))
            {
                return await UseRecoveryCodeAsync(call, user, code, cancellationToken) is { } refused ? (null, refused) : (ByRecoveryCode, default);
            }

            return await FreshCode.CheckCodeAsync(call, user, code, CodePurpose, cancellationToken) switch
            {
                FreshCodeResult.Ok => (ByCode, default),
                FreshCodeResult.Limited => (null, SignInProofProblem.Wait),
                FreshCodeResult.Used => (null, SignInProofProblem.UsedCode),
                _ => (null, SignInProofProblem.WrongCode),
            };
        }

        if (offer.Password && !string.IsNullOrEmpty(password))
        {
            var (stamp, error) = await OwnerConfirmation.CheckAsync(http, user, password, string.Empty);
            return (stamp == user.SecurityStamp ? ByPassword : null, error?.Code switch
            {
                _ when error is null => default,
                OwnerConfirmation.PasswordRefused => SignInProofProblem.WrongPassword,
                OwnerConfirmation.DirectoryDown => SignInProofProblem.DirectoryDown,
                _ => SignInProofProblem.Wait,
            });
        }

        return (null, SignInProofProblem.Ask);
    }

    // Limited together with the codes from the app.
    private static async Task<SignInProofProblem?> UseRecoveryCodeAsync(AdminCall call, User user, string code, CancellationToken cancellationToken)
    {
        var limits = call.Services.GetRequiredService<RequestLimits>();
        var key = FreshCode.LimitKey(CodePurpose, user);
        if (limits.IsLimited(key, FreshCode.Attempts, FreshCode.Window))
        {
            return SignInProofProblem.Wait;
        }

        if (await call.Services.GetRequiredService<PasswordSignIn>().UseCodeAsync(user, code, user.SecurityStamp, cancellationToken) == SignInStatus.Success)
        {
            return null;
        }

        limits.Hit(key);
        return SignInProofProblem.WrongCode;
    }

    /// <summary>
    /// What's typed in the box on a page (<c>ConfirmBox</c>): null when it's right and counts, else what's wrong. Before any
    /// write transaction: a directory can be slow.
    /// </summary>
    public static async Task<SignInProofProblem?> AnswerAsync(HttpContext http, CurrentUser caller, string? code, string? password, bool recoveryCode = true)
    {
        if (await FindUserAsync(http.RequestServices, caller, http.RequestAborted) is not { } user)
        {
            return SignInProofProblem.Ask;
        }

        var (how, problem) = await CheckAsync(http, caller, user, code, password, justNow: false, onPage: true, recoveryCode: recoveryCode);
        if (how is null)
        {
            return problem;
        }

        Keep(http.RequestServices, caller.SessionId!, new FreshSignIn(user.SecurityStamp, how, string.Empty));
        await RecordAsync(http.RequestServices, caller.SessionId!, user, how, null, http.RequestAborted);
        return null;
    }

    /// <summary>
    /// The person just signed in again at a provider that was linked already (<see cref="OidcConfirm"/>): it counts for the next
    /// change, and from <paramref name="at"/> for the setting's hours. Only <paramref name="forOwn"/> also for what people change on
    /// their own account page.
    /// </summary>
    public static async Task RememberAsync(
        IServiceProvider services, CurrentUser caller, string providerId, string issuer, bool secondStep, DateTime at, bool forOwn, CancellationToken cancellationToken)
    {
        if (await FindUserAsync(services, caller, cancellationToken) is { } user)
        {
            var how = (secondStep ? WithSecondStep : WithSignIn) + providerId;
            Keep(services, caller.SessionId!, new FreshSignIn(user.SecurityStamp, how, issuer, forOwn));
            await RecordAsync(services, caller.SessionId!, user, how, at, cancellationToken);
            services.GetRequiredService<IMemoryCache>().Remove(UnclearKey(caller.SessionId!));
        }
    }

    /// <summary>
    /// As <see cref="RememberAsync"/>, when the provider proved a second step only loosely (<see cref="OidcAssurance.ProvesSecondFactor"/>):
    /// it does where people confirm for their own account, as before, so nobody is kept from setting up a HomePort code there.
    /// It starts no hours and confirms no Admin's change; the box then offers the other ways.
    /// </summary>
    public static async Task RememberUnclearAsync(IServiceProvider services, CurrentUser caller, string providerId, string issuer, bool forOwn, CancellationToken cancellationToken)
    {
        if (await FindUserAsync(services, caller, cancellationToken) is { } user)
        {
            services.GetRequiredService<IMemoryCache>().Set(UnclearKey(caller.SessionId!), providerId, TimeSpan.FromDays(1));
            if (forOwn)
            {
                Keep(services, caller.SessionId!, new FreshSignIn(user.SecurityStamp, WithUnclearStep + providerId, issuer, ForOwn: true));
            }
        }
    }

    /// <summary>For the next change, within <see cref="JustNow"/>.</summary>
    internal static void Keep(IServiceProvider services, string sessionId, FreshSignIn fresh) =>
        services.GetRequiredService<IMemoryCache>().Set(Key(sessionId), fresh with { At = Now(services) }, JustNow);

    private static DateTime Now(IServiceProvider services) => services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

    // From when it was given: nothing done later moves it.
    internal static async Task RecordAsync(IServiceProvider services, string sessionId, User user, string how, DateTime? at, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var given = at is { } time && time < now ? time : now;
        var value = Stamped(how, user);
        await services.GetRequiredService<HomePortDb>().Sessions.Where(s => s.Id == sessionId && s.UserId == user.Id && !s.Revoked)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmedProvider, value).SetProperty(x => x.ConfirmedAt, given), cancellationToken);
    }

    /// <summary>
    /// A new session whose second step was entered just now starts the hours: with HomePort's <paramref name="code"/>, or the
    /// provider's when it says so (<see cref="OidcAssurance.SaysSecondFactor"/>) with the time of the sign-in, which can be older than the session.
    /// </summary>
    public static void Began(Session session, User user, DateTime now, string? code, string? mfaAcr = null)
    {
        if (code is not null)
        {
            (session.ConfirmedProvider, session.ConfirmedAt) = (Stamped(Totp.LooksLikeRecoveryCode(code) ? ByRecoveryCode : ByCode, user), now);
        }
        else if (session is { SecondFactor: OidcAssurance.ByProvider, AuthTime: { } at } && OidcAssurance.SaysSecondFactor(session.Amr?.Split(' ') ?? [], session.Acr, mfaAcr))
        {
            (session.ConfirmedProvider, session.ConfirmedAt) = (Stamped(AtSignIn + OidcSessionInfo.ProviderOf(session.Method), user), at < now ? at : now);
        }
    }

    // Bound to the account's security stamp and level as well as the session, so whatever changes one of them ends it.
    private static string Stamped(string how, User user) =>
        how + "#" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{user.SecurityStamp}|{user.GroupId}")))[..16];

    // Whether an earlier confirmation of this session still counts.
    private static async Task<bool> StandsAsync(IServiceProvider services, string sessionId, User user, StepUpSettings settings, ConfirmNeed need, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var session = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == user.Id && !s.Revoked && !s.ScreenLocked && s.Expires > now)
            .Select(s => new { s.ConfirmedProvider, s.ConfirmedAt }).FirstOrDefaultAsync(cancellationToken);
        return session is { ConfirmedProvider: { } value, ConfirmedAt: { } at } && !ClockAhead.HasPassed(settings.Window(), at, now) &&
               value.Split('#')[0] is var how && value == Stamped(how, user) && await CountsAsync(services, sessionId, user, how, settings, need, cancellationToken);
    }

    // Whether this way of confirming is enough, and still one of theirs.
    private static async Task<bool> CountsAsync(
        IServiceProvider services, string sessionId, User user, string how, StepUpSettings settings, ConfirmNeed need, CancellationToken cancellationToken)
    {
        var strong = need == ConfirmNeed.SecondStep && settings.Required;
        if (how == ByCode)
        {
            return true;
        }

        if (how == ByRecoveryCode)
        {
            return need != ConfirmNeed.NoRecoveryCode;
        }

        if (how == ByPassword)
        {
            return !strong && !await ShipMode.FollowsAsync(services.GetRequiredService<HomePortDb>(), user, cancellationToken);
        }

        if (how.Split(':') is not [var kind, var provider] || kind + ":" == WithUnclearStep)
        {
            return false;
        }

        if (kind + ":" is WithSecondStep or AtSignIn &&
            (await StepUp.SecondStepLinksAsync(services, user.Id, sessionId, cancellationToken, ask: !await HasCodeAsync(services, user, cancellationToken)))
                .Counting.Any(p => p.Id == provider))
        {
            return true;
        }

        if (strong || kind + ":" == AtSignIn)
        {
            return false;
        }

        // They proved it there, by the provider's settings of that moment. Changing those since doesn't take it back, or an admin
        // who mistyped something in their only provider couldn't put it right. While HomePort follows SHIP only SHIP counts.
        var db = services.GetRequiredService<HomePortDb>();
        return !await ShipMode.FollowsAsync(db, user, cancellationToken) || (await ShipMode.ProviderIdsAsync(db, cancellationToken)).Contains(provider);
    }

    /// <summary>
    /// For a change on an admin page: null when the person confirmed it's them or needn't, else the refusal to show, with what
    /// to ask for (<see cref="AdminError.Ask"/>). Checked inside the change's write transaction. <paramref name="purpose"/> names
    /// the wrong-code limit.
    /// </summary>
    public static async Task<AdminError?> RequireAsync(
        AdminCall call, ConfirmGroup group, string? code, string purpose, CancellationToken cancellationToken, ConfirmNeed need = ConfirmNeed.Any) =>
        (await PassAsync(call, group, code, purpose, need, cancellationToken)).Refused;

    /// <summary>
    /// As <see cref="RequireAsync"/>, with what that covers for the rest of the same change: a fresh confirmation covers all of
    /// it. <paramref name="justNow"/> is for changes to the settings (<see cref="ConfirmAsk.JustNow"/>).
    /// </summary>
    public static async Task<(AdminError? Refused, ConfirmChoice? Covers)> PassAsync(
        AdminCall call, ConfirmGroup group, string? code, string purpose, ConfirmNeed need, CancellationToken cancellationToken, bool justNow = false)
    {
        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        var result = await RequireAsync(call, settings, settings.ChoiceFor(group), new ConfirmAsk(group, need, justNow), code, purpose, cancellationToken);
        // A group that never asks leaves it for the next one of the same change.
        if (result.Refused is null && result.Covers != ConfirmChoice.Never)
        {
            UsedUp(call.Services, call.Caller);
        }

        return result;
    }

    /// <summary>
    /// As <see cref="RequireAsync"/>, for work that can't run in this call's transaction and may ask the person something first:
    /// what's remembered stays until <see cref="UsedUp"/>.
    /// </summary>
    public static async Task<AdminError?> RequireAndKeepAsync(
        AdminCall call, ConfirmGroup group, string? code, string purpose, CancellationToken cancellationToken, ConfirmNeed need = ConfirmNeed.Any, bool justNow = false) =>
        (await PassAndKeepAsync(call, group, code, purpose, need, cancellationToken, justNow)).Refused;

    /// <summary>As <see cref="RequireAndKeepAsync"/>, with what that covers for the rest of the same change, as in <see cref="PassAsync"/>.</summary>
    public static async Task<(AdminError? Refused, ConfirmChoice? Covers)> PassAndKeepAsync(
        AdminCall call, ConfirmGroup group, string? code, string purpose, ConfirmNeed need, CancellationToken cancellationToken, bool justNow = false)
    {
        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        return await RequireAsync(call, settings, settings.ChoiceFor(group), new ConfirmAsk(group, need, justNow), code, purpose, cancellationToken);
    }

    /// <summary>Loosening the settings themselves asks every time, also while they say that nothing does.</summary>
    public static async Task<AdminError?> RequireToWeakenAsync(AdminCall call, string? code, CancellationToken cancellationToken)
    {
        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        var (error, _) = await RequireAsync(call, settings, ConfirmChoice.EveryTime, new ConfirmAsk(ConfirmGroup.SignIn, ConfirmNeed.Any), code, "confirm-settings-code", cancellationToken);
        if (error is null)
        {
            UsedUp(call.Services, call.Caller);
        }

        return error;
    }

    /// <summary>The work <see cref="RequireAndKeepAsync"/> was for is done.</summary>
    public static void UsedUp(IServiceProvider services, CurrentUser caller)
    {
        if (caller.SessionId is { } sessionId)
        {
            services.GetRequiredService<IMemoryCache>().Remove(Key(sessionId));
        }
    }

    /// <summary>
    /// An admin API call that makes a change which may ask (<see cref="AdminCall.ConfirmAsync"/>), with what its person sent
    /// checked. Before the write transaction: a directory can be slow. Tokens have their own rules.
    /// </summary>
    public static Task<AdminCall> ForCallAsync(AdminCall call, HttpContext http, ConfirmGroup group, string? code, string? password, string what) =>
        ForCallAsync(call, http, [group], code, password, what);

    /// <summary>As the other, for a change that may ask for any of <paramref name="groups"/>.</summary>
    public static async Task<AdminCall> ForCallAsync(AdminCall call, HttpContext http, IReadOnlyList<ConfirmGroup> groups, string? code, string? password, string what)
    {
        if (call.IsToken)
        {
            return call;
        }

        // A code works once, so it goes to the group that asks most and does for the others too. Where that one is refused,
        // what asks less may still go on by itself.
        var strictest = (await StepUp.SettingsAsync(call.Services, http.RequestAborted)).Strictest(groups);
        var first = await ForApiAsync(http, call.Caller, strictest, code, password, what);
        var results = new Dictionary<ConfirmGroup, (string? Stamp, AdminError? Error)> { [strictest] = first };
        foreach (var group in groups.Where(g => g != strictest))
        {
            results[group] = first.Error is not null && await ForApiAsync(http, call.Caller, group, null, null, what) is { Error: null } passed ? passed : first;
        }

        // The check may have left the account tracked, as it was before the transaction.
        call.Db.ChangeTracker.Clear();
        return call with { Confirmation = Confirmation.Checked(results) };
    }

    /// <summary>The refusal under the action's own codes: <c>stepup.code</c> as <c>token.high-code</c>, say.</summary>
    public static AdminError? Named(this AdminError? refusal, string prefix) =>
        refusal is null ? null : refusal with { Code = refusal.Code?.Replace("stepup.", prefix, StringComparison.Ordinal) };

    /// <summary><see cref="RequireAsync"/>, then <paramref name="change"/>. A change that's refused leaves what's remembered for the next try.</summary>
    public static async Task<AdminError?> GuardAsync(
        AdminCall call, ConfirmGroup group, string? code, string purpose, Func<Task<AdminError?>> change, CancellationToken cancellationToken)
    {
        var error = await RequireAndKeepAsync(call, group, code, purpose, cancellationToken) ?? await change();
        if (error is null)
        {
            UsedUp(call.Services, call.Caller);
        }

        return error;
    }

    /// <summary>
    /// For an admin API call from a session: the stamp to pass to <see cref="StillAsync"/> in the write transaction, or why not.
    /// The names are the body's fields. A token or the Organizr API key has no session, so nothing counts for it.
    /// </summary>
    public static async Task<(string? Stamp, AdminError? Error)> ForApiAsync(
        HttpContext http, CurrentUser caller, ConfirmGroup group, string? code, string? password, string what, string codeField = "code", string passwordField = "currentPassword")
    {
        var services = http.RequestServices;
        var problem = SignInProofProblem.Ask;
        if (!caller.IsScopedToken && await FindUserAsync(services, caller, http.RequestAborted) is { } user)
        {
            var settings = await StepUp.SettingsAsync(services, http.RequestAborted);
            var choice = settings.ChoiceFor(group);
            if (choice == ConfirmChoice.Never)
            {
                return (user.SecurityStamp, null);
            }

            if (choice == ConfirmChoice.Follow && await StandsAsync(services, caller.SessionId!, user, settings, ConfirmNeed.Any, http.RequestAborted))
            {
                // This was the next change, as on a page.
                UsedUp(services, caller);
                return (user.SecurityStamp, null);
            }

            (var how, problem) = await CheckAsync(http, caller, user, code, password, justNow: false);
            if (how is not null)
            {
                if (how is ByCode or ByPassword)
                {
                    await RecordAsync(services, caller.SessionId!, user, how, null, http.RequestAborted);
                }

                return (user.SecurityStamp, null);
            }
        }

        return (null, await RefusalAsync(http, caller, problem, what, codeField, passwordField, justNow: false, own: false));
    }

    /// <summary>What helps while <see cref="SignInProofProblem.DirectoryDown"/>.</summary>
    public const string DirectoryDownWords =
        "The directory doesn't answer, so your password can't be checked. Nothing was changed. Try again when it's back, or confirm it's you with single sign-on or a code from your authenticator app if you've set one up.";

    /// <summary>Whether the account is as it was when the person confirmed it's them.</summary>
    public static async Task<AdminError?> StillAsync(HomePortDb db, CurrentUser caller, string? stamp, CancellationToken cancellationToken) =>
        stamp is not null && await db.Users.AnyAsync(u => u.Id == caller.Id && u.SecurityStamp == stamp, cancellationToken)
            ? null
            : new AdminError(StatusCodes.Status409Conflict, "Your account changed meanwhile. Please try again.", Code: "stepup.changed");

    /// <summary>What an API client has to send, or its person has to do, to confirm it's them.</summary>
    public static async Task<AdminError> RefusalAsync(
        HttpContext http, CurrentUser caller, SignInProofProblem problem, string what, string codeField, string passwordField, bool justNow, bool own = true)
    {
        switch (problem)
        {
            case SignInProofProblem.WrongPassword:
                return new AdminError(StatusCodes.Status403Forbidden, $"{passwordField} isn't right. Nothing was changed.", Code: "stepup.password");
            case SignInProofProblem.WrongCode:
                return new AdminError(StatusCodes.Status403Forbidden, $"{codeField} isn't the current code from your authenticator app. Nothing was changed.", Code: "stepup.code");
            case SignInProofProblem.UsedCode:
                return new AdminError(StatusCodes.Status403Forbidden, $"{codeField} was used already. Wait for the next one in your authenticator app. Nothing was changed.", Code: "stepup.code");
            case SignInProofProblem.Wait:
                return new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong tries, or it couldn't be checked right now. Try again in a few minutes.", Code: "stepup.limit");
            case SignInProofProblem.DirectoryDown:
                return new AdminError(StatusCodes.Status503ServiceUnavailable, DirectoryDownWords, Code: "stepup.directory");
        }

        var offer = await FindUserAsync(http.RequestServices, caller, http.RequestAborted) is { } user
            ? await OfferAsync(http.RequestServices, caller, user, justNow, http.RequestAborted, own: own)
            : SignInProofOffer.None;
        var ways = offer.Providers
            .Select(p => $"open {http.Request.PathBase}/oidc/{p.Id}/confirm?{OidcConfirm.SignInsParameter}=1 in this session to sign in with {p.Name} again, then send this again within {Minutes(JustNow)} minutes")
            .ToList();
        if (offer.Password)
        {
            ways.Insert(0, $"send your password as {passwordField}");
        }

        if (offer.Code)
        {
            ways.Insert(0, $"send the current code from your authenticator app as {codeField}");
        }

        return new AdminError(StatusCodes.Status403Forbidden,
            ways.Count > 0 ? $"Confirm it's you before {what}: {string.Join(", or ", ways)}."
            : offer.StaySignedIn ? offer.Missing
            : justNow && offer.NotNow.Count == 0 ? $"Confirm it's you before {what}: sign out and in again, then send this again within {Minutes(JustNow)} minutes."
            : offer.Missing,
            Code: "stepup.confirm");
    }

    /// <summary>Why a linked provider can't confirm it now, and what helps.</summary>
    public static string Words(StepUpNotNow provider) => provider.Setting
        ? $"What counts as a second step was changed after you signed in, so {provider.Name} can't confirm it's you in this session. Sign out, sign in again and come back here."
        : provider.Changed
        ? $"{provider.Name} was changed or switched off after you signed in, so it can't confirm it's you in this session. Sign out, sign in again and come back here."
        : $"HomePort can't reach {provider.Name} right now, or it doesn't answer as it should, so it can't confirm it's you. Try again in a few minutes.";

    /// <summary>What to tell the person who typed it.</summary>
    public static string Words(SignInProofProblem problem) => problem switch
    {
        SignInProofProblem.WrongCode => "That code didn't work. Use the current code from your authenticator app.",
        SignInProofProblem.UsedCode => FreshCode.UsedMessage,
        SignInProofProblem.WrongPassword => "That password isn't right.",
        SignInProofProblem.Wait => "Too many wrong tries, or it couldn't be checked right now. Wait a few minutes and try again.",
        SignInProofProblem.DirectoryDown => DirectoryDownWords,
        _ => "That can't confirm this now. Reload the page and try again.",
    };

    private static string Minutes(TimeSpan time) => time.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<(AdminError? Refused, ConfirmChoice? Covers)> RequireAsync(
        AdminCall call, StepUpSettings settings, ConfirmChoice choice, ConfirmAsk ask, string? code, string purpose, CancellationToken cancellationToken)
    {
        if (call.IsToken || await FindUserAsync(call.Services, call.Caller, cancellationToken) is not { } user)
        {
            return (new AdminError(StatusCodes.Status403Forbidden, "Your session has ended. Reload the page.", Code: "stepup.forbidden"), null);
        }

        var sessionId = call.Caller.SessionId!;
        // Loosening the settings asks while they're off, so off isn't looked at here.
        if (choice == ConfirmChoice.Never)
        {
            return (null, ConfirmChoice.Never);
        }

        if (await RememberedAsync(call.Services, sessionId, user, cancellationToken) is { } fresh &&
            await CountsAsync(call.Services, sessionId, user, fresh.How, settings, ask.Need, cancellationToken))
        {
            return (null, ConfirmChoice.EveryTime);
        }

        if (choice == ConfirmChoice.Follow && await StandsAsync(call.Services, sessionId, user, settings, ask.Need, cancellationToken))
        {
            return (null, ConfirmChoice.Follow);
        }

        var offer = await OfferForPageAsync(call.Services, call.Caller, user, settings, ask.Need, ask.JustNow, cancellationToken);
        if (offer.Confirmed)
        {
            return (null, ConfirmChoice.EveryTime);
        }

        if (offer.Code)
        {
            var result = await FreshCode.CheckCodeAsync(call, user, code, purpose, cancellationToken);
            if (FreshCode.Refusal(result) is { } refusal)
            {
                return (refusal with { Ask = ask }, null);
            }

            await RecordAsync(call.Services, sessionId, user, ByCode, null, cancellationToken);
            return (null, ConfirmChoice.EveryTime);
        }

        return (new AdminError(StatusCodes.Status409Conflict, offer.SignInAgain ? offer.Missing : "Confirm it's you first.", Code: "stepup.needs-2fa") { Ask = ask }, null);
    }

    /// <summary>What the box on a page asks for (<c>ConfirmBox</c>); only for showing it.</summary>
    /// <returns>Null when the session has ended.</returns>
    public static async Task<SignInProofOffer?> OfferForPageAsync(
        IServiceProvider services, CurrentUser caller, ConfirmNeed need, CancellationToken cancellationToken, bool justNow = false)
    {
        if (await FindUserAsync(services, caller, cancellationToken) is not { } user)
        {
            return null;
        }

        var settings = await StepUp.SettingsAsync(services, cancellationToken);
        return await RememberedAsync(services, caller.SessionId!, user, cancellationToken) is { } fresh &&
               await CountsAsync(services, caller.SessionId!, user, fresh.How, settings, need, cancellationToken)
            ? SignInProofOffer.None with { Confirmed = true, Remembered = fresh }
            : await OfferForPageAsync(services, caller, user, settings, need, justNow, cancellationToken);
    }

    private static async Task<SignInProofOffer> OfferForPageAsync(
        IServiceProvider services, CurrentUser caller, User user, StepUpSettings settings, ConfirmNeed need, bool justNow, CancellationToken cancellationToken)
    {
        // What's remembered was looked at already, and didn't do. A sign-in just now shows nobody confirmed anything, so it only
        // does for the settings, for somebody with nothing else, and while an Admin turned the second step off.
        var offer = await OfferAsync(services, caller, user, justNow && !settings.Required, cancellationToken, remembered: false);
        return need == ConfirmNeed.SecondStep && settings.Required && !offer.SecondStep
            ? SignInProofOffer.None with { SecondStep = true, Following = offer.Following, StaySignedIn = await StaysSignedInAsync(services, user, cancellationToken) }
            : offer with { Password = offer.Password && !(need == ConfirmNeed.SecondStep && settings.Required) };
    }

    // The provider, by name, that proved a second step only loosely: when they signed in, or when they last tried to confirm.
    private static async Task<string?> UnclearAsync(IServiceProvider services, string sessionId, IReadOnlyList<StepUpProvider> providers, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var id = services.GetRequiredService<IMemoryCache>().Get<string>(UnclearKey(sessionId));
        if (id is null && await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId && s.SecondFactor == OidcAssurance.ByProvider)
                .Select(s => new { s.Method, s.Amr, s.Acr }).FirstOrDefaultAsync(cancellationToken) is { } session && OidcSessionInfo.ProviderOf(session.Method) is { } signedInWith)
        {
            var provider = (await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken)).GetProvider(signedInWith);
            await ShipMode.UseSecondStepAcrAsync(db, signedInWith, provider, cancellationToken);
            id = OidcAssurance.SaysSecondFactor(session.Amr?.Split(' ') ?? [], session.Acr, provider.TwoFactorAcr) ? null : signedInWith;
        }

        return providers.FirstOrDefault(p => p.Id == id)?.Name;
    }

    // While following SHIP, only a sign-in there counts, or a HomePort code.
    private static async Task<FreshSignIn?> RememberedAsync(IServiceProvider services, string sessionId, User user, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        return services.GetRequiredService<IMemoryCache>().TryGetValue(Key(sessionId), out FreshSignIn? fresh) && fresh!.Stamp == user.SecurityStamp &&
            !ClockAhead.HasPassed(JustNow, fresh.At, Now(services)) &&
            (fresh.How is ByCode or ByRecoveryCode || !await ShipMode.FollowsAsync(db, user, cancellationToken) ||
             (fresh.How.Split(':') is [_, var provider] && await ShipMode.IsShipAsync(db, provider, fresh.Issuer, cancellationToken))) ? fresh : null;
    }

    private static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, User user, bool justNow, CancellationToken cancellationToken, bool remembered = true, bool own = false)
    {
        var sessionId = caller.SessionId!;
        var db = services.GetRequiredService<HomePortDb>();
        var following = await ShipMode.FollowsAsync(db, user, cancellationToken);
        // What was confirmed for an admin page mustn't also link a sign-in or renew the codes.
        if (remembered && await RememberedAsync(services, sessionId, user, cancellationToken) is { } fresh && (fresh.ForOwn || !own))
        {
            return SignInProofOffer.None with { Confirmed = true, Remembered = fresh };
        }

        var settings = await StepUp.SettingsAsync(services, cancellationToken);
        var code = await HasCodeAsync(services, user, cancellationToken);
        var links = await StepUp.SecondStepLinksAsync(services, user.Id, sessionId, cancellationToken, ask: !code);
        var asked = settings.Required && GroupLevels.Allows(user.GroupId, GroupLevels.CoAdmin);
        // For their own account an unclear one does as well, so there they can always set up a code.
        var unclear = code || !asked || own ? null : await UnclearAsync(services, sessionId, links.Counting, cancellationToken);
        var answer = ConfirmRules.Answer(new ConfirmFacts(code, asked, links.Counting.Count, Unclear: unclear is not null, NotNow: links.NotNow.Count > 0));
        var password = answer is ConfirmsWith.Password or ConfirmsWith.ProviderOrPassword && !following && await HasPasswordAsync(services, user, cancellationToken);
        if (answer != ConfirmsWith.Password)
        {
            return new(answer == ConfirmsWith.Code, password, links.Counting, SecondStep: true, Confirmed: false)
            {
                Unclear = unclear,
                NotNow = answer == ConfirmsWith.Code ? [] : links.NotNow,
                StaySignedIn = answer != ConfirmsWith.Code && (links.NotNow.Count > 0 || (!password && links.Counting.Count == 0)) && await StaysSignedInAsync(services, user, cancellationToken),
            };
        }

        var linked = await StepUp.LinkedProvidersAsync(services, user.Id, sessionId, cancellationToken, links.Taken);
        var nothing = !password && linked.Count == 0;
        return new(false, password, linked, false,
            Confirmed: justNow && nothing && await SignedInJustNowAsync(services, sessionId, following, cancellationToken))
        {
            Following = following,
            StaySignedIn = nothing && await StaysSignedInAsync(services, user, cancellationToken),
        };
    }

    /// <summary>Whether the settings <paramref name="caller"/> signs in with can't be read: then nothing tells them to sign out.</summary>
    public static async Task<bool> StaysSignedInAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        await FindUserAsync(services, caller, cancellationToken) is { } user && await StaysSignedInAsync(services, user, cancellationToken);

    private static async Task<bool> StaysSignedInAsync(IServiceProvider services, User user, CancellationToken cancellationToken)
    {
        if (await StepUp.IsUnreadableAsync(services, user.Id, cancellationToken))
        {
            return true;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        // With a password of HomePort's own, signing in asks the same: it may not count either while the directory's settings are lost.
        return ldap.Damaged && (user.AuthSource == DirectoryIdentity.Provider ||
            (!string.IsNullOrEmpty(user.PasswordHash) && !await ldap.LocalPasswordWorksAsync(db, user, cancellationToken)) ||
            await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken));
    }

    // Sign-in set to the directory only makes every account look like a directory one, also those that never used it.
    private static async Task<bool> HasPasswordAsync(IServiceProvider services, User user, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (ldap.Damaged)
        {
            return !string.IsNullOrEmpty(user.PasswordHash) && await ldap.LocalPasswordWorksAsync(db, user, cancellationToken);
        }

        return await PasswordChange.OfferAsync(db, user, ldap, cancellationToken) switch
        {
            PasswordChangeOffer.Available => true,
            PasswordChangeOffer.Directory => user.AuthSource == DirectoryIdentity.Provider ||
                await db.ExternalLogins.AnyAsync(l => l.UserId == user.Id && l.Provider == DirectoryIdentity.Provider, cancellationToken),
            _ => false,
        };
    }

    private static async Task<bool> HasCodeAsync(IServiceProvider services, User user, CancellationToken cancellationToken) =>
        Totp.IsUsableSecret(await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken));

    private static async Task<bool> SignedInJustNowAsync(IServiceProvider services, string sessionId, bool following, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var now = Now(services);
        var (since, upTo) = (now - JustNow, now + ClockAhead.Slack);
        // Following SHIP, a password or another provider from just before doesn't count.
        var methods = following ? (await ShipMode.ProviderIdsAsync(db, cancellationToken)).Select(OidcSessionInfo.MethodFor).ToList() : null;
        return await db.Sessions.AnyAsync(s => s.Id == sessionId && !s.Revoked && s.Created > since && s.Created <= upTo && (methods == null || methods.Contains(s.Method!)), cancellationToken);
    }

    private static async Task<User?> FindUserAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        caller is { Id: { } id, SessionId: not null }
            ? await services.GetRequiredService<HomePortDb>().Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && !u.Locked && !u.Disabled, cancellationToken)
            : null;

    /// <param name="ForOwn">Asked for on the person's own account page, so it also counts there.</param>
    internal sealed record FreshSignIn(string Stamp, string How, string Issuer, bool ForOwn = false)
    {
        private int _used;

        /// <summary>When it was given, set by <see cref="Keep"/>.</summary>
        public DateTime At { get; init; }

        public bool Use() => Interlocked.Exchange(ref _used, 1) == 0;
    }

    private static string Key(string sessionId) => "sign-in-proof:" + sessionId;

    private static string UnclearKey(string sessionId) => "sign-in-unclear:" + sessionId;
}
