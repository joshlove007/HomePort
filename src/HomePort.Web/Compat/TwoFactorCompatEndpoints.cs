using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's two-factor routes (docs/spec/api/index.md "2fa", docs/spec/auth-and-sso.md §2.8) on HomePort's own 2FA,
/// with the rules of <c>/account/security</c>: <c>POST /2fa/google</c> starts a set-up with a new secret once the person
/// confirmed it's them (<see cref="SignInProof"/>; <c>current_password</c> in the body, or as the answer says),
/// <c>POST /2fa</c> checks a code from the app against it, <c>PUT /2fa</c> turns 2FA on (after a checked code) and
/// answers the recovery codes once, <c>DELETE /2fa</c> turns it off with a current code or a recovery code. Unlike
/// Organizr, only a secret HomePort made for this account's set-up is accepted, a stored secret is never returned, and
/// codes count towards limits: set-up codes per account, removal codes towards the sign-in lockout.
/// </summary>
internal static class TwoFactorCompatEndpoints
{
    public const string Type = "google";

    public static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Set-up codes one account may try in <see cref="CodeWindow"/>; a wrong one costs as much as a right one.</summary>
    public const int CodesPerWindow = 10;

    public static readonly TimeSpan CodeWindow = TimeSpan.FromMinutes(15);

    public const int SetupsPerHour = 20;

    public static RouteGroupBuilder MapTwoFactorCompat(this RouteGroupBuilder api)
    {
        api.MapPost("/2fa/{type}", CreateAsync).RequireCompatGroup(GroupLevels.AnySignedIn).RequireCompatFormKey();
        api.MapPost("/2fa", VerifyAsync).RequireCompatGroup(GroupLevels.AnySignedIn).RequireCompatFormKey();
        api.MapPut("/2fa", SaveAsync).RequireCompatGroup(GroupLevels.AnySignedIn);
        api.MapDelete("/2fa", RemoveAsync).RequireCompatGroup(GroupLevels.AnySignedIn);
        return api;
    }

    /// <summary>Where a set-up in progress waits (encrypted, removed with the account).</summary>
    public static string PendingSecretName(int userId) => $"users.{userId.ToString(CultureInfo.InvariantCulture)}.totpPending";

    private static async Task<IResult> CreateAsync(
        string type, HttpContext http, HomePortDb db, SecretStore secrets, PasswordSignIn signIn, RequestLimits limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!IsSupportedType(type))
        {
            return UnsupportedType();
        }

        if (await CallerAsync(http, db, cancellationToken) is not { } user)
        {
            return OrganizrResponse.NotAuthorized();
        }

        if (!limits.TryHit($"2fa-setup:{user.Id.ToString(CultureInfo.InvariantCulture)}", SetupsPerHour, TimeSpan.FromHours(1)))
        {
            return TooMany();
        }

        if (await signIn.HasTwoFactorAsync(user, cancellationToken))
        {
            return AlreadyOn();
        }

        var caller = CompatCaller.From(http);
        var (stamp, problem) = await SignInProof.CheckAsync(http, caller, code: null, (await CompatBody.ReadAsync(http.Request)).Text("current_password"));
        if (stamp is null)
        {
            return await NotConfirmedAsync(http, caller, problem, cancellationToken);
        }

        var secret = Totp.NewSecret();
        await using (var transaction = await BeginAsync(db, cancellationToken))
        {
            if (await signIn.HasTwoFactorAsync(user, cancellationToken))
            {
                return AlreadyOn();
            }

            // Replaces any set-up in progress; a save or check of the old one waiting for this write then finds it gone.
            await secrets.SetAsync(PendingSecretName(user.Id), new PendingSetup(time.GetUtcNow() + SetupLifetime, null, secret, Users.SessionConsole.Handle(caller.SessionId!), stamp).ToText(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var uri = Totp.OtpAuthUri("HomePort", user.Username, secret);
        // A QR image of its own rather than a link to a QR service, which would see the secret.
        return OrganizrResponse.Success(new Dictionary<string, string> { ["secret"] = secret, ["url"] = QrCode(uri), ["uri"] = uri });
    }

    private static async Task<IResult> VerifyAsync(
        HttpContext http, HomePortDb db, SecretStore secrets, RequestLimits limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.Has("type") && !IsSupportedType(body.Text("type")))
        {
            return UnsupportedType();
        }

        if (await CallerAsync(http, db, cancellationToken) is not { } user)
        {
            return OrganizrResponse.NotAuthorized();
        }

        if ((Missing(body, "secret") ?? Missing(body, "code")) is { } missing)
        {
            return missing;
        }

        // Read, check and write the set-up as one serialized write, so a set-up replaced meanwhile is never written back.
        await using var transaction = await BeginAsync(db, cancellationToken);
        await db.Entry(user).ReloadAsync(cancellationToken);
        var (pending, problem) = await CheckCodeAsync(http, secrets, limits, time, user, body.Text("secret"), body.Text("code"), cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        await secrets.SetAsync(PendingSecretName(user.Id), pending!.ToText(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OrganizrResponse.Success(message: "2FA code verified");
    }

    private static async Task<IResult> SaveAsync(
        HttpContext http, HomePortDb db, SecretStore secrets, PasswordSignIn signIn, RequestLimits limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.Has("type") && !IsSupportedType(body.Text("type")))
        {
            return UnsupportedType();
        }

        if (await CallerAsync(http, db, cancellationToken) is not { } user)
        {
            return OrganizrResponse.NotAuthorized();
        }

        if (Missing(body, "secret") is { } missing)
        {
            return missing;
        }

        // One serialized write (SQLite BEGIN IMMEDIATE), as on the account page: the set-up is read, checked and used up in
        // it, so of two racing saves (or a save racing a new set-up) only one acts, on the set-up that is current; the
        // secret, recovery codes, last used step and new security stamp are saved together.
        var codes = Totp.NewRecoveryCodes();
        await using (var transaction = await BeginAsync(db, cancellationToken))
        {
            await db.Entry(user).ReloadAsync(cancellationToken);
            if (await signIn.HasTwoFactorAsync(user, cancellationToken))
            {
                return AlreadyOn();
            }

            // A code sent along is checked now; without one, POST /2fa must have checked one for this secret.
            PendingSetup? pending;
            var code = body.Text("code") ?? body.Text("tfaCode");
            if (!string.IsNullOrEmpty(code))
            {
                (pending, var problem) = await CheckCodeAsync(http, secrets, limits, time, user, body.Text("secret"), code, cancellationToken);
                if (problem is not null)
                {
                    return problem;
                }
            }
            else
            {
                pending = await PendingAsync(http, secrets, time, user, body.Text("secret"), cancellationToken);
                if (pending is null)
                {
                    return SetupMissing();
                }

                if (pending.CheckedStep is null)
                {
                    return OrganizrResponse.Error("Verify a code from the app first", StatusCodes.Status422UnprocessableEntity);
                }
            }

            user.TotpRecoveryCodes = Totp.HashRecoveryCodes(codes);
            user.TotpLastStep = pending!.CheckedStep;
            user.RotateSecurityStamp();
            AdminAudit.Add(db, CompatCaller.From(http), time, "user.2fa.on", $"{AdminAudit.Describe("User", user.Id, user.Username)} through the API");
            await secrets.SetAsync(PasswordSignIn.TotpSecretName(user.Id), pending.Secret, cancellationToken);
            await secrets.RemoveAsync(PendingSecretName(user.Id), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return OrganizrResponse.Success(new Dictionary<string, IReadOnlyList<string>> { ["recoveryCodes"] = codes }, "2FA enabled");
    }

    private static async Task<IResult> RemoveAsync(
        HttpContext http, HomePortDb db, SecretStore secrets, PasswordSignIn signIn, TimeProvider time, CancellationToken cancellationToken)
    {
        if (await CallerAsync(http, db, cancellationToken) is not { } user)
        {
            return OrganizrResponse.NotAuthorized();
        }

        if (user.IsLocalAccount)
        {
            return OrganizrResponse.Error(LocalAccount.KeepsTwoFactor, StatusCodes.Status409Conflict);
        }

        // As on the account page: a current code or a recovery code, counted towards the sign-in lockout.
        var body = await CompatBody.ReadAsync(http.Request);
        var code = body.Text("code") ?? body.Text("tfaCode");

        // One serialized write (SQLite BEGIN IMMEDIATE): the code is checked against the secret and recovery codes stored
        // now, and they are removed in the same write, so two removals can't both pass and a delayed one can't remove a
        // secret enabled after its check.
        await using var transaction = await BeginAsync(db, cancellationToken);
        await db.Entry(user).ReloadAsync(cancellationToken);
        if (!await signIn.HasTwoFactorAsync(user, cancellationToken))
        {
            return OrganizrResponse.Error("2FA is not enabled", StatusCodes.Status409Conflict);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return OrganizrResponse.Error("code was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var settings = await signIn.GetSettingsAsync(cancellationToken);
        var status = await signIn.CheckTwoFactorAsync(http, settings, user, code, user.SecurityStamp, cancellationToken);
        if (status != SignInStatus.Success)
        {
            // Keeps what the failed check recorded (its audit entry).
            await transaction.CommitAsync(cancellationToken);
            return status == SignInStatus.LockedOut
                ? OrganizrResponse.Error("User is locked out", StatusCodes.Status403Forbidden)
                : OrganizrResponse.Error("Wrong 2FA", StatusCodes.Status422UnprocessableEntity);
        }

        await secrets.RemoveAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken);
        await secrets.RemoveAsync(PendingSecretName(user.Id), cancellationToken);
        user.TotpRecoveryCodes = null;
        user.TotpLastStep = null;
        user.RotateSecurityStamp();
        AdminAudit.Add(db, CompatCaller.From(http), time, "user.2fa.off", $"{AdminAudit.Describe("User", user.Id, user.Username)} through the API");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OrganizrResponse.Success(message: "2FA removed");
    }

    /// <summary>
    /// Checks <paramref name="code"/> against the set-up in progress for <paramref name="secret"/>, counting the attempt.
    /// Returns the set-up with the code's step noted, or the answer to send.
    /// </summary>
    private static async Task<(PendingSetup? Pending, IResult? Problem)> CheckCodeAsync(
        HttpContext http, SecretStore secrets, RequestLimits limits, TimeProvider time, User user, string? secret, string? code, CancellationToken cancellationToken)
    {
        if (!limits.TryHit($"2fa-code:{user.Id.ToString(CultureInfo.InvariantCulture)}", CodesPerWindow, CodeWindow))
        {
            return (null, TooMany());
        }

        if (await PendingAsync(http, secrets, time, user, secret, cancellationToken) is not { } pending)
        {
            return (null, SetupMissing());
        }

        // The newest step any code was checked at: an older code in the window mustn't move it back, or the first code
        // could be used again at sign-in.
        return Totp.Match(pending.Secret, code, time.GetUtcNow(), null) is { } step
            ? (pending with { CheckedStep = Math.Max(step, pending.CheckedStep ?? long.MinValue) }, null)
            : (null, OrganizrResponse.Error("Wrong 2FA", StatusCodes.Status422UnprocessableEntity));
    }

    private static Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);

    // Only for the session that confirmed it, while the account is as it was then.
    private static async Task<PendingSetup?> PendingAsync(HttpContext http, SecretStore secrets, TimeProvider time, User user, string? secret, CancellationToken cancellationToken) =>
        PendingSetup.Parse(await secrets.GetAsync(PendingSecretName(user.Id), cancellationToken)) is { } pending &&
        pending.Expires > time.GetUtcNow() &&
        CompatCaller.From(http).SessionId is { } sessionId && Users.SessionConsole.Handle(sessionId) == pending.Session &&
        pending.Stamp == user.SecurityStamp &&
        secret is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pending.Secret), Encoding.UTF8.GetBytes(secret.Trim().ToUpperInvariant()))
            ? pending
            : null;

    // The signed-in account itself: the API key alone has none.
    private static async Task<User?> CallerAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken) =>
        CompatCaller.From(http).Id is { } id ? await db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken) : null;

    private static bool IsSupportedType(string? type) => string.Equals(type?.Trim(), Type, StringComparison.OrdinalIgnoreCase);

    private static IResult? Missing(CompatBody body, string field) =>
        string.IsNullOrWhiteSpace(body.Text(field)) ? OrganizrResponse.Error($"{field} was not supplied", StatusCodes.Status422UnprocessableEntity) : null;

    private static IResult UnsupportedType() =>
        OrganizrResponse.Error("Only google (TOTP) 2FA is supported", StatusCodes.Status422UnprocessableEntity);

    /// <summary>What to send, or do first, to confirm it's them.</summary>
    private static async Task<IResult> NotConfirmedAsync(HttpContext http, CurrentUser caller, SignInProofProblem problem, CancellationToken cancellationToken)
    {
        if (problem == SignInProofProblem.WrongPassword)
        {
            return OrganizrResponse.Error("current_password isn't right. Nothing was changed.", StatusCodes.Status403Forbidden);
        }

        if (problem == SignInProofProblem.Wait)
        {
            return OrganizrResponse.Error("Too many wrong passwords, or it couldn't be checked right now. Try again in a few minutes.", StatusCodes.Status429TooManyRequests);
        }

        var offer = await SignInProof.OfferAsync(http.RequestServices, caller, cancellationToken);
        var ways = offer.Providers
            .Select(p => $"open {http.Request.PathBase}/oidc/{p.Id}/confirm?{OidcConfirm.SignInsParameter}=1 in this session to sign in with {p.Name} again, then send this again within 5 minutes")
            .ToList();
        if (offer.Password)
        {
            ways.Insert(0, "send your password as current_password");
        }

        return OrganizrResponse.Error(
            "Confirm it's you before setting up 2FA: " +
            (ways.Count > 0 ? string.Join(", or ", ways) : $"sign out and in again, then send this again within {SignInProof.JustNow.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes") + ".",
            StatusCodes.Status403Forbidden);
    }

    private static IResult AlreadyOn() => OrganizrResponse.Error("2FA is already enabled", StatusCodes.Status409Conflict);

    private static IResult SetupMissing() =>
        OrganizrResponse.Error("No 2FA set-up for this secret, or it expired. Start again.", StatusCodes.Status422UnprocessableEntity);

    private static IResult TooMany() => OrganizrResponse.Error("Too many requests. Try again later.", StatusCodes.Status429TooManyRequests);

    private static string QrCode(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return "data:image/png;base64," + Convert.ToBase64String(new PngByteQRCode(data).GetGraphic(6));
    }

    /// <param name="Session">The handle of the session that confirmed it's them.</param>
    /// <param name="Stamp">The security stamp they confirmed it under.</param>
    private sealed record PendingSetup(DateTimeOffset Expires, long? CheckedStep, string Secret, string Session, string Stamp)
    {
        public string ToText() => string.Create(CultureInfo.InvariantCulture, $"{Expires.ToUnixTimeSeconds()}|{CheckedStep}|{Secret}|{Session}|{Stamp}");

        // One without a session and stamp isn't confirmed, so it doesn't count.
        public static PendingSetup? Parse(string? text) =>
            text?.Split('|') is [var expires, var step, var secret, { Length: > 0 } session, { Length: > 0 } stamp] &&
            long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
            Totp.IsUsableSecret(secret)
                ? new PendingSetup(
                    DateTimeOffset.FromUnixTimeSeconds(seconds),
                    long.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out var checkedStep) ? checkedStep : null,
                    secret,
                    session,
                    stamp)
                : null;
    }
}
