using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Hosting;
using HomePort.Web.Users.Avatars;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The authorization code flow with PKCE (docs/spec/auth-and-sso.md §6.2): <see cref="StartAsync"/> sends the browser
/// to the identity provider, <see cref="CompleteAsync"/> handles its redirect back. <see cref="OidcPending"/> carries
/// the state in between.
/// </summary>
internal static partial class OidcFlow
{
    public static string AuthorizePath(string providerId) => $"{OidcPending.CookiePath}/{providerId}/authorize";

    public static string CallbackPath(string providerId) => $"{OidcPending.CookiePath}/{providerId}/callback";

    /// <summary>HomePort's base URL ending in <c>/</c>: the configured public URL, else the one this request came in on.</summary>
    public static string BaseUrl(HttpContext http)
    {
        var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().Address.PublicUrlFor(http);
        return !string.IsNullOrWhiteSpace(publicUrl)
            ? publicUrl.Trim().TrimEnd('/') + "/"
            : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}/";
    }

    /// <summary>The redirect URI to register at the identity provider: <c>&lt;base&gt;api/v2/oidc/&lt;provider&gt;/callback</c>.</summary>
    public static string RedirectUri(string baseUrl, string providerId) => baseUrl.TrimEnd('/') + CallbackPath(providerId);

    /// <summary>True for a path on this site (<c>/tabs</c>), false for anything that could send the browser elsewhere.</summary>
    public static bool IsLocalPath(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\')) && !url.Any(char.IsControl);

    /// <summary>
    /// Starts a sign-in (or, with <paramref name="linkUserId"/>, linking an identity to a signed-in user) and returns the
    /// identity provider URL to send the browser to. Throws when the provider's discovery document can't be read.
    /// </summary>
    public static async Task<string> StartAsync(
        HttpContext http, OidcPreset preset, OidcProviderSettings provider, string? returnUrl, int? linkUserId, OidcStartOptions? options = null)
    {
        var discoveryUrl = preset.DiscoveryUrlFor(provider) ?? throw new OidcConfigurationException("HomePort has no discovery URL for the provider.");
        if (string.IsNullOrWhiteSpace(provider.ClientId))
        {
            throw new OidcConfigurationException("HomePort has no client ID for the provider.");
        }

        var oidc = http.RequestServices.GetRequiredService<OidcHttp>();
        var discovery = await oidc.GetDiscoveryAsync(discoveryUrl, fresh: false, http.RequestAborted);
        if (discovery.MissingField() is { } missing)
        {
            throw OidcConfigurationException.Missing(missing);
        }

        var pending = OidcPending.Create(preset.Id, Now(http), IsLocalPath(returnUrl) ? returnUrl : null, linkUserId,
            http.RequestServices.GetRequiredService<OidcSlots>().Next(http), confirm: options?.Confirm is not null, forSignIns: options?.ForSignIns == true) with
        {
            Retried = options?.Retried == true,
            Recheck = options?.Recheck,
            Confirm = options?.Confirm,
            LinkTicket = options?.LinkTicket,
            ChooseAccount = options?.ChooseAccount == true,
            StayOnError = options?.StayOnError == true,
            SecondStepFor = options?.SecondStepFor,
            SecondStepKey = options?.SecondStepKey,
            Connection = OidcConnection.IdOf(provider),
        };
        pending.Save(http);

        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = provider.ClientId.Trim(),
            ["redirect_uri"] = RedirectUri(BaseUrl(http), preset.Id),
            ["scope"] = string.Join(' ', preset.ScopesFor(provider)),
            ["state"] = pending.State,
            ["nonce"] = pending.Nonce,
            ["code_challenge"] = pending.CodeChallenge,
            ["code_challenge_method"] = "S256",
        };
        if (options?.Prompt is { } prompt)
        {
            parameters["prompt"] = prompt;
        }

        if (options?.AcrValues is { } acrValues)
        {
            parameters["acr_values"] = acrValues;
        }

        if (options?.MaxAge is { } maxAge)
        {
            parameters["max_age"] = maxAge.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (discovery.ClaimsParameterSupported == true)
            {
                // Asked for, not required: a provider may leave auth_time out, and the sign-in still works.
                parameters["claims"] = """{"id_token":{"auth_time":null}}""";
            }
        }

        if (options?.IdTokenHint is { } idTokenHint)
        {
            parameters["id_token_hint"] = idTokenHint;
        }

        return QueryHelpers.AddQueryString(discovery.AuthorizationEndpoint!, parameters);
    }

    /// <summary>The callback: checks everything, signs the user in and redirects home, or shows a readable error page.</summary>
    public static async Task<IResult> CompleteAsync(HttpContext http, string providerId)
    {
        try
        {
            return await CompleteOrThrowAsync(http, providerId);
        }
        catch (OidcSignInException exception)
        {
            LogSignInFailed(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcFlow)), providerId, exception.LogText);
            if (OidcShipStep.Answered(http) is { } asked)
            {
                return OidcShipStep.Failed(http, asked, exception);
            }

            // Linking starts again on the account page; signing in is already done.
            return OidcErrors.Page(exception, retry: http.Items.ContainsKey(typeof(AccountLinkEndpoints)) ? AccountLinkEndpoints.Section : null);
        }
    }

    private static async Task<IResult> CompleteOrThrowAsync(HttpContext http, string providerId)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var query = http.Request.Query;
        string code = query["code"].ToString(), state = query["state"].ToString();
        // Single use: whatever happens next, this attempt's state is gone.
        var pending = OidcPending.Take(http, state);
        var stateMatches = pending?.Matches(providerId, state) == true;
        // An expired cookie is refused on its own, so only fresh ones need recording as used.
        var expired = stateMatches && pending!.IsExpired(Now(http));
        var use = stateMatches && !expired ? pending!.TryConsume(http) : StateUse.AlreadyUsed;
        var firstUse = use == StateUse.Consumed;
        if (stateMatches && pending!.LinkUserId is not null)
        {
            http.Items[typeof(AccountLinkEndpoints)] = true;
        }

        if (stateMatches && pending!.SecondStepFor is not null)
        {
            // Whatever goes wrong from here on ends on the page that says what's left.
            OidcShipStep.Answer(http, pending);
        }

        // A re-check of a signed-in session (prompt=none) that this browser started: its own rules, errors included.
        if (firstUse && pending!.Recheck is not null)
        {
            return await OidcRecheck.CompleteAsync(http, providerId, pending);
        }

        // Confirming a sensitive action: errors included, it goes back to the page and never signs anyone in.
        if (stateMatches && pending!.Confirm is not null)
        {
            return firstUse ? await OidcConfirm.CompleteAsync(http, providerId, pending) : OidcConfirm.Unfinished(http, pending, expired);
        }

        // One whose cookie is gone (answered already, or too many started since): back to where confirming ends, to try again.
        if (pending is null && OidcPending.IsConfirmation(state) && CurrentUser.From(http).SessionId is not null)
        {
            return OidcConfirm.Lost(http, providerId, OidcPending.IsForSignIns(state));
        }

        // A provider that doesn't know the prompt that lets people choose an account: once more without it.
        if (firstUse && pending is { LinkTicket: { } retryTicket, Retried: false } && query["error"].ToString() is "invalid_request" or "account_selection_required" &&
            OidcPresets.Find(providerId) is { } linkPreset)
        {
            var linkConfig = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
            return Results.Redirect(await AccountLinkEndpoints.ToProviderAsync(http, linkPreset, linkConfig.GetProvider(providerId), retryTicket, chooseAccount: false));
        }

        // An older SHIP has no page that shows who's signing in: it asks for the password instead, once.
        if (firstUse && pending is { ChooseAccount: true } && query["error"].ToString() is "invalid_request" or "account_selection_required" &&
            OidcPresets.Find(providerId) is { } chooserPreset)
        {
            var chooserConfig = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
            var chooser = chooserConfig.GetProvider(providerId);
            if (chooserConfig.IsUsable(providerId))
            {
                try
                {
                    var discovery = await Client(http).GetDiscoveryAsync(chooserPreset.DiscoveryUrlFor(chooser) ?? string.Empty, fresh: false, cancellationToken);
                    return Results.Redirect(await StartAsync(http, chooserPreset, chooser, pending.ReturnUrl, linkUserId: null, OidcChooser.Instead(discovery)));
                }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    throw new OidcProviderUnreachableException($"{chooserPreset.NameFor(chooser)} can't be reached right now. Try again in a moment.");
                }
            }
        }

        if (!string.IsNullOrEmpty(query["error"]))
        {
            if (firstUse && pending!.StayOnError)
            {
                // They cancelled: "Try again" shows the sign-in page, also when it normally goes to SHIP by itself.
                OidcSetup.StayOnSignInPage(http);
            }

            if (firstUse && pending!.SecondStepFor is not null)
            {
                return OidcShipStep.Refused(http, pending, query["error_description"]);
            }

            // This person has no second step at SHIP: HomePort asked for one (a link is retried for another reason, above), or
            // SHIP wants one itself, the only time it gives a reason.
            var noSecondStep = firstUse && query["error"] == "access_denied" &&
                               (pending is { Retried: true, LinkTicket: null } || !string.IsNullOrWhiteSpace(query["error_description"]));
            throw await OidcRefusals.ForAnswerAsync(http, providerId, noSecondStep, firstUse ? pending : null);
        }

        if (code.Length == 0 || state.Length == 0)
        {
            throw new OidcSignInException(OidcErrors.MissingCodeOrState);
        }

        if (pending is null)
        {
            throw new OidcSignInException(OidcErrors.StateUsed);
        }

        if (!stateMatches)
        {
            throw new OidcSignInException(OidcErrors.StateInvalid);
        }

        if (expired)
        {
            throw new OidcSignInException(OidcErrors.StateExpired);
        }

        if (use == StateUse.Full)
        {
            throw new OidcSignInException(OidcErrors.TooManySignIns);
        }

        if (!firstUse)
        {
            throw new OidcSignInException(OidcErrors.StateUsed);
        }

        var store = services.GetRequiredService<SettingsStore>();
        var snapshot = await OidcSnapshot.ReadAsync(services, providerId, cancellationToken);
        var config = snapshot.Config;
        var settings = config.Global;
        if (!config.IsUsable(providerId))
        {
            throw new OidcSignInException($"Provider not enabled: {providerId}");
        }

        var preset = OidcPresets.Find(providerId)!;
        var provider = config.GetProvider(providerId);
        var name = preset.NameFor(provider);
        var redeemed = await RedeemAsync(http, snapshot, preset, provider, pending, code);
        var (tokens, claims, identity) = (redeemed.Tokens, redeemed.Claims, redeemed.Identity);
        var db = services.GetRequiredService<HomePortDb>();
        var now = Now(http).UtcDateTime;

        if (pending.LinkUserId is { } linkUserId)
        {
            return await AccountLinkEndpoints.AnsweredAsync(http, providerId, name, identity, linkUserId, pending);
        }

        // What the provider says about the person's display name, principal name and addresses (the identity mapping).
        // With IdTokenOnly the provider can't use Graph, so other addresses come from the token's claims as for any provider.
        var identityDefaults = IdentitySources.Defaults(preset, provider);
        IReadOnlyList<string>? graphOtherMails = null;
        if (provider.Attributes.ReadsGraphOtherMails(identityDefaults) && identity.IdentifiersVouched && !string.IsNullOrEmpty(tokens.AccessToken))
        {
            graphOtherMails = await Client(http).GetEntraOtherMailsAsync(tokens.AccessToken, cancellationToken);
        }

        var attributes = IdentityValues.FromClaims(
            claims, provider.Attributes, identityDefaults, identity.IdentifiersVouched, identity.TrustedEmail, graphOtherMails);

        // With picture sync on, the signed-in hook downloads the picture. A new account doesn't start with the bare claim
        // URL: once the provider's URL changes, sync would take that for a picture somebody picked and never retry.
        // A new account is named by the mapped short user name claim when there is one.
        var avatars = await store.GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        var forAccount = identity with { Username = attributes.Username?.Value ?? identity.Username };
        // The group mapping is saved only once the sign-in has passed its second step (FinishSignInAsync), so a sign-in
        // refused here can't move the account (and its other sessions) into a group that needs one.
        var updateGroups = provider.ShouldUpdateGroups(settings);
        var accountsLogger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcAccounts));
        var accountIdentity = avatars.Sync ? forAccount with { Picture = null } : forAccount;
        // While HomePort follows SHIP, SHIP's directory says who has an account, their names and their level, not this token.
        var following = await ShipMode.IsOnAsync(db, cancellationToken);
        updateGroups &= !following;
        void Announce(User linked) => LinkedSignIns.Announce(db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), linked, name);
        if (pending.SecondStepFor is not null && !following)
        {
            // Turned off meanwhile: before anything is linked or made for whoever this is.
            return OidcShipStep.Refused(http, pending, null);
        }

        var user = following
            ? await ShipAccountSignIn.FindAsync(services, db, providerId, snapshot.Connection, identity, now, cancellationToken)
            : await OidcAccounts.FindOrLinkAsync(
                db, settings, providerId, snapshot.Connection, name, accountIdentity, redeemed.MappedGroup, updateGroups: false, provider.LinkAdmins, now, accountsLogger, cancellationToken, onLinked: Announce);
        if (following)
        {
            await services.GetRequiredService<ShipRoles>().RememberAsync(user!.Id, providerId, snapshot.Connection, identity.Issuer, claims, cancellationToken);
        }

        // Asked in place of a HomePort code: only that person, signed in at SHIP just now with a second step, gets in with it.
        // Anything else is refused here, so it never leads to the code step again or back to SHIP.
        if (pending.SecondStepFor is { } secondStepFor &&
            await OidcShipStep.CheckAsync(db, pending, secondStepFor, user, provider, redeemed, now, cancellationToken) is var (stepProved, answer) && !stepProved)
        {
            var clock = answer is null ? null : OidcSignInTimes.ClockFault(preset, answer, DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs), now);
            if (clock is not null)
            {
                await services.GetRequiredService<OidcSignInTimes>().NoteAsync(preset, provider, clock, OidcAnswer.Refused, cancellationToken);
            }

            await AuditAsync(db, now, secondStepFor, null, "signin.oidc-refused",
                $"{providerId} didn't confirm a second step for this account, asked in place of the HomePort code{OidcSignInTimes.AuditNote(clock)}", cancellationToken);
            return OidcShipStep.Refused(http, pending, null, clock is not null);
        }

        var stamp = user?.SecurityStamp;
        // A first sign-in makes its account only once it has passed its second step; until then this is what it would make.
        var newAccount = user is null ? await OidcAccounts.NewAccountAsync(db, settings, name, accountIdentity, redeemed.MappedGroup, now, cancellationToken) : null;
        var group = user is null
            ? newAccount!.GroupId
            : await OidcAccounts.GroupAfterMappingAsync(db, settings, user, redeemed.MappedGroup, updateGroups, cancellationToken);
        var account = new OidcAccountUpdate(
            identity.Issuer, identity.Subject, snapshot.Connection, redeemed.MappedGroup, updateGroups, DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs), following ? null : attributes);
        // An account found but not linked yet is an admin the provider may link, once the second step passes.
        var linkingAdmin = user is not null && !await db.ExternalLogins.AnyAsync(
            l => l.Provider == providerId && l.Issuer == identity.Issuer && l.Subject == identity.Subject, cancellationToken);
        if (linkingAdmin)
        {
            account = account with { LinkAdminVouched = identity.IdentifiersVouched, PreviewClaims = claims };
        }

        void RememberClaims(User signingIn)
        {
            if (group == GroupLevels.Admin)
            {
                services.GetService<IdentityPreviews>()?.RememberClaims(signingIn.Id, providerId, claims);
            }
        }

        if (user is not null && !linkingAdmin)
        {
            RememberClaims(user);
        }

        var providerTokens = new Dictionary<string, string>();
        // Hooks reach Graph with it (the profile picture); a provider set to use only the ID token never does.
        if (preset.IsEntra && !provider.IdTokenOnly && !string.IsNullOrEmpty(tokens.AccessToken))
        {
            providerTokens["graph"] = tokens.AccessToken;
        }

        if (!string.IsNullOrEmpty(identity.Picture))
        {
            providerTokens["picture"] = identity.Picture;
        }

        // Only names the provider vouches for, for SSO into apps that match people by name (Jellyfin Quick Connect).
        // Following SHIP, somebody may have to keep another name here: the new one is still somebody else's.
        if (identity.TrustedUsername is { } trustedUsername && (!following || Users.UserRules.SameIdentifier(user!.Username, trustedUsername)))
        {
            providerTokens["trustedUsername"] = trustedUsername;
        }

        if (identity.TrustedEmail is { } trustedEmail)
        {
            providerTokens["trustedEmail"] = trustedEmail;
        }

        // The second step, judged on the group the person landed in after group mapping.
        await ShipMode.UseSecondStepAcrAsync(db, providerId, provider, cancellationToken);
        var proved = OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr);
        var counts = await ShipMode.SecondStepCountsAsync(db, providerId, identity.Issuer, provider, cancellationToken);
        var retryAcr = OidcAssurance.RetryAcr(provider, redeemed.Discovery);
        // Linking an admin always asks for their HomePort code when they have one, unless the provider proved a second step.
        var needsCodeAnswer = !(counts && proved) &&
                              (!provider.TrustProviderTwoFactor || linkingAdmin || OidcAssurance.Requires(provider.TwoFactor, group));
        var hasCode = needsCodeAnswer && user is not null && await services.GetRequiredService<PasswordSignIn>().HasTwoFactorAsync(user, cancellationToken);
        // Only SHIP signs people in while HomePort follows it, so its second step is enough whatever the switch says. Without
        // one, whoever has a HomePort code is asked for that right away, since they may have none in SHIP, and only the
        // others go back to SHIP for one. Otherwise this is the switch itself.
        if (following && counts)
        {
            provider.TrustProviderTwoFactor = proved || !hasCode;
        }

        var step = OidcAssurance.Decide(provider, group, proved, pending.Retried, retryAcr is not null, hasCode, linkingAdmin);
        var info = OidcSessionInfo.From(
            providerId, redeemed.IdClaims, step == TwoFactorStep.Continue && provider.TrustProviderTwoFactor && proved ? OidcAssurance.ByProvider : null,
            provider.KeepsIdTokenHint(await ShipSignIn.IsShipAsync(services, preset, cancellationToken)) ? OidcSessionInfo.ProtectIdToken(services, tokens.IdToken) : null, now);
        await services.GetRequiredService<OidcSignInTimes>().NoteAsync(preset, provider, info.TimeFault, pending.SecondStepFor is null ? OidcAnswer.SignIn : OidcAnswer.Confirmed, cancellationToken);
        switch (step)
        {
            case TwoFactorStep.RetryAtProvider:
                return Results.Redirect(await StartAsync(http, preset, provider, pending.ReturnUrl, null, new OidcStartOptions(Prompt: redeemed.Discovery.SupportsPrompt("login") ? "login" : null, AcrValues: retryAcr, Retried: true, StayOnError: pending.StayOnError)));
            case TwoFactorStep.Refuse:
                await AuditAsync(db, now, user?.Id, user?.Username ?? newAccount!.Username, "signin.oidc-refused",
                    $"{providerId} didn't confirm a second sign-in step{(user is null ? "; no account was made" : null)}", cancellationToken);
                throw await OidcRefusals.ForSecondStepAsync(http, preset, provider, following, pending.ReturnUrl);
            case TwoFactorStep.AskHomePortCode:
                // Only an account with a code gets here, so never a new one.
                return Results.Redirect(OidcTwoStep.Begin(http, user!, new OidcTwoStepState(info, providerTokens, pending.ReturnUrl ?? (http.Request.PathBase + "/").ToString(), account)));
        }

        if (user is null)
        {
            user = await OidcAccounts.CreateAsync(
                db, settings, providerId, snapshot.Connection, name, accountIdentity, redeemed.MappedGroup, newAccount!, now, LoggedOut(services, info, account), cancellationToken);
            stamp = user.SecurityStamp;
            RememberClaims(user);
        }

        if (!await FinishSignInAsync(http, user, info, providerTokens, account, stamp!, cancellationToken))
        {
            throw new OidcSignInException(EndedWhileFinishing);
        }

        if (pending.SecondStepKey is { } answered)
        {
            services.GetRequiredService<TwoFactorPending>().Remove(answered);
        }

        return Results.Redirect(pending.ReturnUrl ?? BaseUrl(http));
    }

    /// <summary>
    /// Whether the provider logged this sign-in out since it began (<see cref="OidcRecentLogouts"/>: its sid, or the person
    /// named after it started); a sign-in checks it before it saves anything and again once its session exists.
    /// </summary>
    private static Func<bool> LoggedOut(IServiceProvider services, OidcSessionInfo info, OidcAccountUpdate account)
    {
        var logouts = services.GetRequiredService<OidcRecentLogouts>();
        return () => logouts.Has(info.ProviderId, info.Sid) || logouts.SubjectEndedSince(info.ProviderId, account.Subject, account.Started);
    }

    internal const string EndedWhileFinishing = "Your sign-in was ended while it was being finished (signed out at the provider, or your account changed). Please sign in again.";

    /// <summary>
    /// Saves the group mapping (<paramref name="account"/>), starts the session (with what the provider said about the
    /// sign-in), then saves the provider's names and addresses and runs the signed-in hooks. The account's security
    /// stamp must still be <paramref name="expectedStamp"/>
    /// (as when the sign-in or its two-factor challenge was checked), and the provider mustn't have logged it out meanwhile
    /// (<see cref="OidcRecentLogouts"/>, its sid or the person): both are checked before the mapping is saved and again
    /// once the session exists, which is then revoked at once and false returned. Nothing is saved once the provider has
    /// another connection than the one that answered (<see cref="OidcConnection.CheckAsync"/>). Throws
    /// <see cref="OidcSignInException"/> when the account can't sign in any more, or the group it lands in needs a second
    /// step this sign-in didn't have.
    /// </summary>
    /// <param name="code">HomePort's own code, when that was the second step.</param>
    internal static async Task<bool> FinishSignInAsync(
        HttpContext http, User user, OidcSessionInfo info, Dictionary<string, string> providerTokens, OidcAccountUpdate account, string expectedStamp, CancellationToken cancellationToken, string? code = null)
    {
        var services = http.RequestServices;
        var now = Now(http).UtcDateTime;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        var provider = config.GetProvider(info.ProviderId);
        var name = OidcPresets.Find(info.ProviderId)?.NameFor(provider) ?? info.ProviderId;
        var loggedOut = LoggedOut(services, info, account);

        // HomePort started following SHIP meanwhile. An Admin is only linked by name when it doesn't.
        async Task<bool> MayFinishAsync() =>
            await ShipMode.MayFinishAsync(db, user, account.LinkAdminVouched is null ? info.ProviderId : null, account.Issuer, cancellationToken);
        if (!await MayFinishAsync())
        {
            throw new OidcSignInException(EndedWhileFinishing);
        }

        var (group, stamp) = await OidcAccounts.RefreshAsync(
            db, config.Global, info.ProviderId, account.Connection, name, account.Issuer, account.Subject, account.MappedGroup, account.UpdateGroups, user.Id, now,
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcAccounts)), cancellationToken, expectedStamp, loggedOut: loggedOut,
            // Only while the provider may still link admins.
            linkAdminVouched: provider.LinkAdmins ? account.LinkAdminVouched : null,
            onLinked: linked => LinkedSignIns.Announce(db, services.GetRequiredService<HomePort.Web.Mail.MailOutbox>(), linked, name));
        // A promotion by the mapping may have replaced the stamp; the rest of this sign-in runs under the new one.
        expectedStamp = stamp;
        // The last-Admin rule may have decided differently by the time the mapping was saved.
        if (info.SecondFactor is null && OidcAssurance.Requires(provider.TwoFactor, group))
        {
            throw await OidcRefusals.ForSecondStepAsync(http, OidcPresets.Find(info.ProviderId)!, provider, await ShipMode.IsOnAsync(db, cancellationToken), returnUrl: null);
        }

        var signInPage = await store.GetAsync<OidcSignInPageSettings>(OidcSignInPageSettings.Section, cancellationToken);
        await ShipMode.UseSecondStepAcrAsync(db, info.ProviderId, provider, cancellationToken);
        // The session and its sign-in entry are saved together, so the entry can name the session.
        var session = await Sessions.StartAsync(http, user, signInPage.SessionLifetime,
            new AuditEntry { Time = now, UserId = user.Id, Username = user.Username, Action = "signin.oidc", Detail = $"Signed in with {info.ProviderId}" },
            describe: session =>
            {
                info.ApplyTo(session, now);
                SignInProof.Began(session, user, now, code, provider.TwoFactorAcr);
            },
            check: () => OidcConnection.CheckAsync(db, info.ProviderId, account.Connection, cancellationToken));
        // Read again now the session exists: a logout, "sign out everywhere" or starting to follow SHIP that came
        // meanwhile can't have missed it.
        var stampNow = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken);
        if (stampNow != expectedStamp || loggedOut() || !await MayFinishAsync())
        {
            await db.Sessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            await http.SignOutAsync(AuthSetup.Scheme);
            http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
            return false;
        }

        // The names and addresses only now the sign-in has passed every check: the email is where password recovery goes.
        if (account.Attributes is { } attributes &&
            await IdentitySync.ApplyAsync(
                services.GetRequiredService<IServiceScopeFactory>(), user.Id, info.ProviderId, new IdentityLink(info.ProviderId, account.Issuer, account.Subject), attributes,
                services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(IdentitySync)), cancellationToken, account.Connection) is { } snapshot)
        {
            IdentitySync.Refresh(db, user, snapshot);
        }
        FlowCookies.Delete(http, OidcSetup.NoRedirectCookie, new CookieOptions { Path = "/" });
        // A newly linked admin's claims weren't kept at the callback, before the second step (User attributes preview).
        if (account.PreviewClaims is { } previewClaims && group == GroupLevels.Admin)
        {
            services.GetService<IdentityPreviews>()?.RememberClaims(user.Id, info.ProviderId, previewClaims);
        }
        await services.GetRequiredService<SignInHooks>().RunSignedInAsync(new SignInEvent(http, user, info.Method, null, providerTokens), cancellationToken);
        return true;
    }

    /// <summary>What the callback learned from the provider: tokens, claims, who it is and the group mapping says.</summary>
    internal sealed record Redeemed(OidcDiscovery Discovery, OidcTokens Tokens, JsonElement IdClaims, JsonElement Claims, OidcIdentity Identity, MappedLevel MappedGroup)
    {
        // The generated ToString would print the tokens' claims.
        public override string ToString() => "Redeemed { *** }";
    }

    /// <summary>
    /// Redeems the code and checks everything the provider sent: the ID token (signature against the pinned keys, issuer,
    /// audience, expiry, nonce), userinfo, and the groups (from Microsoft Graph when Entra's token has too many).
    /// Throws <see cref="OidcSignInException"/>, or <see cref="OidcProviderUnreachableException"/> when it's worth trying later.
    /// It's an <see cref="OidcConnectionChangedException"/> whenever the provider's connection changed since <paramref name="pending"/>
    /// began, whatever the old one answered.
    /// </summary>
    internal static async Task<Redeemed> RedeemAsync(HttpContext http, OidcSnapshot snapshot, OidcPreset preset, OidcProviderSettings provider, OidcPending pending, string code)
    {
        if (pending.Connection != snapshot.Connection)
        {
            throw new OidcConnectionChangedException();
        }

        Task CheckConnectionAsync() =>
            OidcConnection.CheckAsync(http.RequestServices.GetRequiredService<HomePortDb>(), preset.Id, snapshot.Connection, http.RequestAborted);
        Redeemed redeemed;
        try
        {
            redeemed = await AskAsync(http, snapshot, preset, provider, pending, code, CheckConnectionAsync);
        }
        catch (OidcSignInException exception) when (exception is not OidcConnectionChangedException)
        {
            // A refusal from a provider HomePort no longer uses says nothing about anybody.
            await CheckConnectionAsync();
            throw;
        }

        await CheckConnectionAsync();
        return redeemed;
    }

    private static async Task<Redeemed> AskAsync(
        HttpContext http, OidcSnapshot snapshot, OidcPreset preset, OidcProviderSettings provider, OidcPending pending, string code, Func<Task> checkConnection)
    {
        var config = snapshot.Config;
        var cancellationToken = http.RequestAborted;
        Task<OidcSender> WhoAsync() => OidcRefusals.WhoAsync(http, config, preset, provider);
        if (snapshot.ConnectedUnreadable)
        {
            // SHIP would only see a request without a secret, and its answer would blame the wrong side.
            throw OidcErrors.UnreadableSecret((await WhoAsync()).Name);
        }

        var client = Client(http);
        OidcDiscovery discovery;
        try
        {
            discovery = await client.GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw OidcErrors.NoAnswer(exception, await WhoAsync());
        }

        if (discovery.MissingField() is { } missing)
        {
            throw OidcErrors.NoAnswer(OidcConfigurationException.Missing(missing), await WhoAsync());
        }

        var clientId = provider.ClientId.Trim();
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri(BaseUrl(http), preset.Id),
            ["client_id"] = clientId,
            ["code_verifier"] = pending.Verifier,
        };
        AddClientAuthentication(http, preset, provider, snapshot.Secret, discovery, form);

        // Once more before anything secret leaves: an address HomePort no longer uses doesn't get its old secret or the code either.
        await checkConnection();
        var connected = http.RequestServices.GetRequiredService<Connect.ConnectedSecrets>();
        OidcTokens tokens;
        try
        {
            tokens = await client.ExchangeCodeAsync(discovery.TokenEndpoint!, form, preset.IsEntra && provider.UsesCertificate, WhoAsync, cancellationToken);
        }
        catch (OidcSignInException exception) when (exception.ClientRefused)
        {
            await connected.RefusedAsync(preset.Id, snapshot.Connected);
            throw;
        }

        await connected.WorkedAsync(preset.Id, snapshot.Connected);
        var idClaims = await IdTokenValidator.ValidateAsync(client, discovery, clientId, tokens.IdToken, pending.Nonce, provider.PinnedKeys, cancellationToken);
        await KnownIssuers.RememberAsync(http.RequestServices, http.RequestServices.GetRequiredService<HomePortDb>(), preset, provider, discovery.Issuer, cancellationToken);
        var claims = idClaims;
        // Entra's userinfo lacks groups and preferred_username, so Entra uses the ID token alone. So does a provider with
        // pinned keys: userinfo isn't signed, and a taken-over website could answer it with any groups or email it likes.
        if (!preset.IsEntra && provider.PinnedKeys.Count == 0 && !string.IsNullOrEmpty(discovery.UserinfoEndpoint) && !string.IsNullOrEmpty(tokens.AccessToken) &&
            await client.GetUserInfoAsync(discovery.UserinfoEndpoint, tokens.AccessToken, cancellationToken) is { } userInfo)
        {
            claims = Merge(idClaims, userInfo);
        }

        var groupClaim = preset.GroupClaimFor(provider, config.Global);
        var identity = OidcIdentity.From(claims, groupClaim, preset, provider);
        var groups = identity.Groups;
        if (preset.IsEntra && OidcIdentity.HasGroupOverage(claims, groupClaim))
        {
            if (provider.IdTokenOnly)
            {
                throw new OidcSignInException(
                    "Your account is in more groups than Microsoft can list in a sign-in, and HomePort is set to use only what the sign-in says, so it can't tell which group you belong in. An admin can have the app registration send only the groups assigned to the application, or turn off \"Use only the signed ID token\".");
            }

            groups = (string.IsNullOrEmpty(tokens.AccessToken) ? null : await client.GetEntraGroupsAsync(tokens.AccessToken, cancellationToken))
                ?? throw new OidcProviderUnreachableException(
                    "Your group memberships couldn't be read in full from Microsoft Graph, so HomePort can't tell which group you belong in. Try again in a moment; if it keeps happening, an admin should check that the app registration has GroupMember.Read.All.");
        }

        var settings = config.Global;
        var table = provider.MappingTable(settings);
        // A group is looked up among all mappings first: a held one never falls through to a shorter form of its name.
        // One that a held mapping finds too waits with it, whichever counts first.
        // Those that no mapping finds are kept too, for as long as the sign-in waits: one may be held back by the time it's saved.
        var matches = groups.Select(group => (Sent: group, Keys: GroupMapper.Keys(table, group)))
            .Select(g => new MappedMatch(g.Sent, g.Keys, g.Keys.Count > 0 ? table[g.Keys[0]] : null, g.Keys.Exists(provider.Holds))).ToList();
        var mapped = MappedLevel.Of(matches, settings.GroupMappingMode);
        return new Redeemed(discovery, tokens, idClaims, claims, identity, mapped);
    }

    private static OidcHttp Client(HttpContext http) => http.RequestServices.GetRequiredService<OidcHttp>();
    /// <summary>
    /// Entra with a certificate signs a client assertion; a public client sends nothing (PKCE alone); otherwise the secret
    /// goes in the form (<c>client_secret_post</c>) if there is one.
    /// </summary>
    private static void AddClientAuthentication(HttpContext http, OidcPreset preset, OidcProviderSettings provider, string? secret, OidcDiscovery discovery, Dictionary<string, string> form)
    {
        if (preset.IsEntra && provider.UsesCertificate)
        {
            var certificates = http.RequestServices.GetRequiredService<EntraCertificate>();
            var certificate = certificates.Current ?? throw new OidcSignInException(
                "HomePort's Entra ID certificate hasn't been created yet. Create it in the single sign-on settings and upload it to the app registration.");
            form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            form["client_assertion"] = certificates.CreateClientAssertion(certificate, form["client_id"], discovery.TokenEndpoint!);
            return;
        }

        if (!provider.IsPublicClient && !string.IsNullOrEmpty(secret))
        {
            form["client_secret"] = secret;
        }
    }

    /// <summary>Userinfo wins (§6.2 step 3), except for the claims that say who issued the token to whom.</summary>
    internal static JsonElement Merge(JsonElement idToken, JsonElement userInfo)
    {
        if (OidcHttp.StringOf(userInfo, "sub") != OidcHttp.StringOf(idToken, "sub"))
        {
            // OpenID Connect Core 5.3.2: a userinfo answer for someone else must not be used.
            return idToken;
        }

        var merged = JsonNode.Parse(idToken.GetRawText())!.AsObject();
        // An email_verified vouches for the email next to it. The ID token's doesn't carry over to a different address
        // from userinfo, and userinfo's only counts when userinfo sends the address it verifies.
        var userInfoEmail = OidcHttp.StringOf(userInfo, "email");
        if (userInfoEmail is not null && userInfoEmail != OidcHttp.StringOf(idToken, "email"))
        {
            merged.Remove("email_verified");
        }

        string[] protectedClaims = ["iss", "aud", "sub", "oid", "tid", "nonce", "exp", "iat", "nbf", "azp"];
        foreach (var property in userInfo.EnumerateObject().Where(p => !protectedClaims.Contains(p.Name, StringComparer.Ordinal)))
        {
            if (property.Name == "email_verified" && userInfoEmail is null)
            {
                continue;
            }

            merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }

        using var document = JsonDocument.Parse(merged.ToJsonString());
        return document.RootElement.Clone();
    }

    private static async Task AuditAsync(HomePortDb db, DateTime now, int? userId, string? username, string action, string detail, CancellationToken cancellationToken)
    {
        db.AuditLog.Add(new AuditEntry { Time = now, UserId = userId, Username = username, Action = action, Detail = detail });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static DateTimeOffset Now(HttpContext http) => http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();

    [LoggerMessage(EventId = 410, Level = LogLevel.Warning, Message = "OIDC sign-in with {Provider} failed: {Reason}")]
    private static partial void LogSignInFailed(ILogger logger, string provider, string reason);
}

/// <summary>Extra authorization request parameters: a re-check (<c>prompt=none</c>) or asking once more for a second step.</summary>
internal sealed record OidcStartOptions(
    string? Prompt = null, string? AcrValues = null, bool Retried = false, string? Recheck = null, string? IdTokenHint = null,
    string? Confirm = null, int? MaxAge = null, bool ForSignIns = false, string? LinkTicket = null, int? SecondStepFor = null, string? SecondStepKey = null, bool ChooseAccount = false, bool StayOnError = false)
{
    // The generated ToString would print the ID token.
    public override string ToString() => $"OidcStartOptions {{ Prompt = {Prompt} }}";
}
