using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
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

    /// <summary>What to do when there's nothing to ask for.</summary>
    public string Missing => Following ? SignInProof.NeedsShip : SignInProof.NothingYet;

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
/// Confirming it's them before someone changes who gets in: setting up their two-factor sign-in, an Admin's or Co-Admin's
/// sign-in details, a new Admin, an API token, the sign-in settings. Whoever holds an open session mustn't get to do that. It asks everybody,
/// whatever Admin &gt; Sign-in says about sensitive actions, for the strongest thing they have:
/// <list type="bullet">
/// <item>a HomePort code, or single sign-on with a second step where that stands in for one (<see cref="StepUp"/>);</item>
/// <item>else their password, or a fresh sign-in at a provider that's already linked;</item>
/// <item>else (Plex only, say) this session must have been signed in within <see cref="JustNow"/>, which anyone can do.</item>
/// </list>
/// While HomePort follows SHIP, the provider is that SHIP and nobody else, and there's no password. The Local account is as ever.
/// A fresh sign-in at a provider, or a password given at <see cref="PagePath"/>, is remembered here for <see cref="JustNow"/>,
/// bound to the session and the account's security stamp. A change to an account or a token uses it up; the sign-in settings,
/// a page with several saves, don't. A HomePort code given for those settings counts in the same way
/// (<see cref="CodeCounts"/>), but only on the admin pages and never where each time takes a new one.
/// <para>
/// What Admins do on the admin pages and in the admin API leaves the last one out (<c>justNow: false</c>): they need something
/// to confirm with. On the pages (<see cref="RequireAsync"/>) their second step counts as for any sensitive action
/// (<see cref="FreshCode"/>), at most <see cref="JustNow"/> old.
/// </para>
/// </summary>
internal static class SignInProof
{
    public static readonly string CodePurpose = IdentityProtectionNames.HomePort.LinkCodePurpose;

    /// <summary>The wrong-code limit for what <see cref="AdminCall.ConfirmAsync"/> asks for.</summary>
    public const string SettingsPurpose = "settings-code";

    /// <summary>Where a password is given in a tab of its own, for a form on an admin page (<c>StepUpField</c>).</summary>
    public const string PagePath = "/account/confirm";

    /// <summary>What to do with nothing to confirm with.</summary>
    public const string NothingYet =
        "There's nothing to confirm it's you with yet. Sign out and in again; if you use single sign-on, that can be enough. " +
        "Otherwise set up two-factor sign-in under Account > Security within 10 minutes. The admin command on the server works too.";

    /// <summary>As <see cref="NothingYet"/>, while HomePort follows SHIP: a password or a new code doesn't help then.</summary>
    public const string NeedsShip = "HomePort follows SHIP now, so confirm it's you with SHIP: sign out, choose \"Sign in with SHIP\" and come back here. When SHIP is down, use the Local account at " + LocalAccount.SignInPath + ".";

    // The provider a remembered password has.
    private const string ByPassword = "password";

    public static readonly TimeSpan JustNow = TimeSpan.FromMinutes(10);

    public static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken, bool justNow = true) =>
        await FindUserAsync(services, caller, cancellationToken) is { } user ? await OfferAsync(services, caller, user, justNow, cancellationToken) : SignInProofOffer.None;

    /// <summary>
    /// The security stamp the person was confirmed under, which must still hold when the change is saved, or what's missing.
    /// A code and a remembered sign-in are used up.
    /// </summary>
    public static async Task<(string? Stamp, SignInProofProblem Problem)> CheckAsync(HttpContext http, CurrentUser caller, string? code, string? password, bool justNow = true)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        if (await FindUserAsync(services, caller, cancellationToken) is not { } user)
        {
            return (null, SignInProofProblem.Ask);
        }

        var offer = await OfferAsync(services, caller, user, justNow, cancellationToken);
        if (offer.Confirmed)
        {
            services.GetRequiredService<IMemoryCache>().Remove(Key(caller.SessionId!));
            // Two requests at the same moment can't both use what's remembered.
            return offer.Remembered?.Use() == false ? (null, SignInProofProblem.Ask) : (user.SecurityStamp, default);
        }

        if (offer.Code && !string.IsNullOrWhiteSpace(code))
        {
            return await FreshCode.CheckCodeAsync(AdminCall.ForPage(services, caller), user, code, CodePurpose, cancellationToken) switch
            {
                FreshCodeResult.Ok => (user.SecurityStamp, default),
                FreshCodeResult.Limited => (null, SignInProofProblem.Wait),
                FreshCodeResult.Used => (null, SignInProofProblem.UsedCode),
                _ => (null, SignInProofProblem.WrongCode),
            };
        }

        if (offer.Password && !string.IsNullOrEmpty(password))
        {
            var (stamp, error) = await OwnerConfirmation.CheckAsync(http, user, password, string.Empty);
            return (stamp, error?.Code switch
            {
                _ when error is null => default,
                OwnerConfirmation.PasswordRefused => SignInProofProblem.WrongPassword,
                OwnerConfirmation.DirectoryDown => SignInProofProblem.DirectoryDown,
                _ => SignInProofProblem.Wait,
            });
        }

        return (null, SignInProofProblem.Ask);
    }

    /// <summary>The person just signed in again at a provider that was linked already (<see cref="OidcConfirm"/>).</summary>
    public static void Remember(IServiceProvider services, string sessionId, string stamp, string providerId, string issuer) =>
        services.GetRequiredService<IMemoryCache>().Set(Key(sessionId), new FreshSignIn(stamp, providerId, issuer), JustNow);

    /// <summary>The person just gave their password (<see cref="PagePath"/>).</summary>
    public static void RememberPassword(IServiceProvider services, string sessionId, string stamp) => Remember(services, sessionId, stamp, ByPassword, string.Empty);

    /// <summary>
    /// For a change on an admin page: null when the person confirmed it's them, else the refusal to show. Checked inside the
    /// change's write transaction. <paramref name="purpose"/> names the wrong-code limit.
    /// </summary>
    public static async Task<AdminError?> RequireAsync(AdminCall call, string? code, string purpose, CancellationToken cancellationToken)
    {
        var error = await CheckOnPageAsync(call, code, purpose, cancellationToken);
        if (error is null)
        {
            Forget(call);
        }

        return error;
    }

    /// <summary>
    /// As <see cref="RequireAsync"/>, for work that can't run in this call's transaction and may ask the person something first:
    /// what's remembered stays until <see cref="UsedUp"/>.
    /// </summary>
    public static Task<AdminError?> RequireAndKeepAsync(AdminCall call, string? code, string purpose, CancellationToken cancellationToken) =>
        CheckOnPageAsync(call, code, purpose, cancellationToken);

    /// <summary>The work <see cref="RequireAndKeepAsync"/> was for is done.</summary>
    public static void UsedUp(IServiceProvider services, CurrentUser caller)
    {
        var cache = services.GetRequiredService<IMemoryCache>();
        cache.Remove(Key(caller.SessionId!));
        cache.Remove(CodeKey(caller.SessionId!));
    }

    /// <summary>The person just gave a right code for a setting.</summary>
    public static void RememberCode(AdminCall call, string stamp)
    {
        if (call.Via.Kind == AdminVia.Ui && call.Caller.SessionId is { } sessionId)
        {
            call.Services.GetRequiredService<IMemoryCache>().Set(CodeKey(sessionId), stamp, JustNow);
        }
    }

    /// <summary>Whether a code given in this session within <see cref="JustNow"/> still counts for an account with this security stamp.</summary>
    public static bool CodeCounts(IServiceProvider services, CurrentUser caller, string? stamp) =>
        caller.SessionId is { } sessionId && services.GetRequiredService<IMemoryCache>().TryGetValue(CodeKey(sessionId), out string? given) && given == stamp;

    /// <summary>
    /// For the sign-in settings (<see cref="Confirmation"/>): as <see cref="RequireAsync"/>, but what's remembered counts for
    /// the next save too, and single sign-on as long as an Admin set. With <paramref name="newCode"/> an earlier code doesn't.
    /// </summary>
    public static Task<AdminError?> RequireForSettingsAsync(AdminCall call, string? code, string purpose, CancellationToken cancellationToken, bool newCode = false) =>
        CheckOnPageAsync(call, code, purpose, cancellationToken, forSettings: true, newCode);

    /// <summary>
    /// Whether <paramref name="refusal"/> only means that nobody has confirmed it's them yet, so a page can ask and try again
    /// (<c>ConfirmYouDialog.TryAsync</c>).
    /// </summary>
    public static bool Asks(AdminError refusal) => refusal.Code is "stepup.needs-2fa" or "stepup.code";

    /// <summary>
    /// An admin API call that makes a change which may ask (<see cref="AdminCall.ConfirmAsync"/>), with what its person sent
    /// checked. Before the write transaction: a directory can be slow. Tokens have their own rules.
    /// </summary>
    public static async Task<AdminCall> ForCallAsync(AdminCall call, HttpContext http, string? code, string? password, string what)
    {
        if (call.IsToken)
        {
            return call;
        }

        var (stamp, error) = await ForApiAsync(http, call.Caller, code, password, what);
        // The check may have left the account tracked, as it was before the transaction.
        call.Db.ChangeTracker.Clear();
        return call with { Confirmation = Confirmation.Checked(stamp, error) };
    }

    /// <summary>
    /// As <see cref="RequireAsync"/>, for what a password alone doesn't do while sensitive actions are confirmed: then it takes
    /// a second step (<see cref="FreshCode"/>), at most <see cref="JustNow"/> old. A code is a new one each time.
    /// </summary>
    public static async Task<AdminError?> RequireSecondStepAsync(AdminCall call, User owner, string? code, string purpose, CancellationToken cancellationToken)
    {
        if ((await StepUp.SettingsAsync(call.Services, cancellationToken)).Required)
        {
            return FreshCode.Refusal(await FreshCode.CheckAsync(call, owner, code, purpose, cancellationToken, JustNow));
        }

        var error = await CheckOnPageAsync(call, code, purpose, cancellationToken, newCode: true);
        if (error is null)
        {
            Forget(call);
        }

        return error;
    }

    /// <summary>The refusal under the action's own codes: <c>stepup.code</c> as <c>token.high-code</c>, say.</summary>
    public static AdminError? Named(this AdminError? refusal, string prefix) =>
        refusal is null ? null : refusal with { Code = refusal.Code?.Replace("stepup.", prefix, StringComparison.Ordinal) };

    /// <summary><see cref="RequireAsync"/>, then <paramref name="change"/>. A change that's refused leaves a remembered sign-in for the next try.</summary>
    public static async Task<AdminError?> GuardAsync(AdminCall call, string? code, string purpose, Func<Task<AdminError?>> change, CancellationToken cancellationToken)
    {
        var error = await CheckOnPageAsync(call, code, purpose, cancellationToken) ?? await change();
        if (error is null)
        {
            Forget(call);
        }

        return error;
    }

    /// <summary>
    /// For an admin API call from a session: the stamp to pass to <see cref="StillAsync"/> in the write transaction, or why not.
    /// The names are the body's fields.
    /// </summary>
    public static async Task<(string? Stamp, AdminError? Error)> ForApiAsync(
        HttpContext http, CurrentUser caller, string? code, string? password, string what, string codeField = "code", string passwordField = "currentPassword")
    {
        var (stamp, problem) = await CheckAsync(http, caller, code, password, justNow: false);
        return stamp is not null ? (stamp, null) : (null, await RefusalAsync(http, caller, problem, what, codeField, passwordField, justNow: false));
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
        HttpContext http, CurrentUser caller, SignInProofProblem problem, string what, string codeField, string passwordField, bool justNow)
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

        var offer = await OfferAsync(http.RequestServices, caller, http.RequestAborted, justNow);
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
            : justNow ? $"Confirm it's you before {what}: sign out and in again, then send this again within {Minutes(JustNow)} minutes."
            : offer.Missing,
            Code: "stepup.confirm");
    }

    private static string Minutes(TimeSpan time) => time.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // For the sign-in settings, single sign-on counts as long as an Admin set, and while no second step is asked for, someone
    // with nothing else needs only a sign-in just now, as for setting up their own code.
    private static async Task<AdminError?> CheckOnPageAsync(AdminCall call, string? code, string purpose, CancellationToken cancellationToken, bool forSettings = false, bool newCode = false)
    {
        if (call.IsToken || await FindUserAsync(call.Services, call.Caller, cancellationToken) is not { } user)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Your session has ended. Reload the page.", Code: "stepup.forbidden");
        }

        if (await RememberedAsync(call.Services, call.Caller.SessionId!, user, cancellationToken) is not null)
        {
            return null;
        }

        var (atMost, justNow) = Rule(await StepUp.SettingsAsync(call.Services, cancellationToken), forSettings);
        var status = await StepUp.StatusAsync(call.Services, call.Caller, cancellationToken, atMost);
        if (status.Counting is not null)
        {
            return null;
        }

        if (status.HasCode)
        {
            if (!newCode && call.Via.Kind == AdminVia.Ui && CodeCounts(call.Services, call.Caller, user.SecurityStamp))
            {
                return null;
            }

            var result = await FreshCode.CheckCodeAsync(call, user, code, purpose, cancellationToken);
            if (result == FreshCodeResult.Ok && forSettings && !newCode)
            {
                RememberCode(call, user.SecurityStamp);
            }

            return FreshCode.Refusal(result);
        }

        var offer = await OfferAsync(call.Services, call.Caller, user, justNow, cancellationToken);
        return offer.Confirmed ? null
            : new AdminError(StatusCodes.Status409Conflict, offer.SignInAgain ? offer.Missing : "Confirm it's you first.", Code: "stepup.needs-2fa");
    }

    /// <summary>
    /// How old single sign-on may be at most besides the setting, and whether a sign-in just now does for someone with nothing
    /// to confirm with. The same for the form that asks (<c>StepUpField</c>).
    /// </summary>
    public static (TimeSpan? AtMost, bool JustNow) Rule(StepUpSettings settings, bool forSettings) =>
        (forSettings && settings.Required ? null : JustNow, forSettings && !settings.Required);

    private static void Forget(AdminCall call) => UsedUp(call.Services, call.Caller);

    // While following SHIP, only a sign-in there counts.
    private static async Task<FreshSignIn?> RememberedAsync(IServiceProvider services, string sessionId, User user, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        return services.GetRequiredService<IMemoryCache>().TryGetValue(Key(sessionId), out FreshSignIn? fresh) && fresh!.Stamp == user.SecurityStamp &&
            (!await ShipMode.FollowsAsync(db, user, cancellationToken) || await ShipMode.IsShipAsync(db, fresh.Provider, fresh.Issuer, cancellationToken)) ? fresh : null;
    }

    private static async Task<SignInProofOffer> OfferAsync(IServiceProvider services, CurrentUser caller, User user, bool justNow, CancellationToken cancellationToken)
    {
        var sessionId = caller.SessionId!;
        var db = services.GetRequiredService<HomePortDb>();
        var following = await ShipMode.FollowsAsync(db, user, cancellationToken);
        if (await RememberedAsync(services, sessionId, user, cancellationToken) is { } remembered)
        {
            return SignInProofOffer.None with { Confirmed = true, Remembered = remembered };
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
            Confirmed: justNow && !password && linked.Count == 0 && await SignedInJustNowAsync(services, sessionId, following, cancellationToken)) { Following = following };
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

    internal sealed record FreshSignIn(string Stamp, string Provider, string Issuer)
    {
        private int _used;

        public bool Use() => Interlocked.Exchange(ref _used, 1) == 0;
    }

    private static string Key(string sessionId) => "sign-in-proof:" + sessionId;

    private static string CodeKey(string sessionId) => "sign-in-proof-code:" + sessionId;
}
