using HomePort.Data;
using HomePort.Integrations.PlexTv;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Sso.Plex;

/// <summary>
/// Linking a Plex account from the account page (Components/Portal/PlexAccountSection.razor), with plex.tv's PIN
/// "forwarding" flow: <c>POST /account/plex/link</c> creates a PIN and goes back to the account page, which sends the
/// browser to Plex's Auth App; Plex returns it to <c>GET /account/plex/callback</c>, which collects the token.
/// <c>POST /account/plex/unlink</c> forgets it. Both POSTs need the page's antiforgery token.
/// </summary>
internal static partial class PlexSsoEndpoints
{
    private const int PollAttempts = 3;
    private static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(1);

    public static void MapPlexSsoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(PlexSso.LinkPath, LinkAsync).RequireGroup(GroupLevels.AnySignedIn);
        app.MapGet(PlexSso.CallbackPath, CallbackAsync);
        app.MapPost(PlexSso.UnlinkPath, UnlinkAsync).RequireGroup(GroupLevels.AnySignedIn);
    }

    private static async Task<IResult> LinkAsync(HttpContext http, IAntiforgery antiforgery, SettingsStore settings, PlexTvClient plex, ILogger<PlexTvClient> logger)
    {
        var cancellationToken = http.RequestAborted;
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var caller = CurrentUser.From(http);
        if (caller is not { Id: { } userId, SessionId: { } sessionId })
        {
            return Results.Unauthorized();
        }

        if (!await EnabledAsync(settings, cancellationToken))
        {
            return Back("disabled");
        }

        PlexPin pin;
        try
        {
            pin = await plex.CreatePinAsync(await PlexSso.ClientIdAsync(http, cancellationToken), cancellationToken);
        }
        catch (PlexTvException exception)
        {
            LogPlexTvFailed(logger, exception, "creating a PIN");
            return Back("error");
        }

        new PlexPendingPin(userId, sessionId, pin.Id, pin.Code).Write(http);
        // Back to the account page rather than straight to plex.tv: CSP form-action stops a form's redirect to another site.
        return Back("continue");
    }

    private static async Task<IResult> CallbackAsync(
        HttpContext http, SettingsStore settings, SecretStore secrets, HomePortDb db, TimeProvider time, PlexTvClient plex, ILogger<PlexTvClient> logger)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CurrentUser.From(http);
        if (!caller.IsSignedIn)
        {
            return ToSignIn();
        }

        if (PlexPendingPin.Read(http, caller) is not { } pending)
        {
            PlexPendingPin.Clear(http);
            return Back("expired");
        }

        if (!await EnabledAsync(settings, cancellationToken))
        {
            PlexPendingPin.Clear(http);
            return Back("disabled");
        }

        PlexPinStatus status;
        try
        {
            var clientId = await PlexSso.ClientIdAsync(http, cancellationToken);
            status = await plex.CheckPinAsync(clientId, pending.Pin, cancellationToken);
            // Plex sends the browser back once the PIN is approved, but its answer can lag a moment behind.
            for (var attempt = 1; attempt < PollAttempts && status.State == PlexPinState.Waiting; attempt++)
            {
                await Task.Delay(PollDelay, time, cancellationToken);
                status = await plex.CheckPinAsync(clientId, pending.Pin, cancellationToken);
            }
        }
        catch (PlexTvException exception)
        {
            LogPlexTvFailed(logger, exception, "checking a PIN");
            return Back("error");
        }

        switch (status.State)
        {
            case PlexPinState.Waiting:
                return Back("pending");
            case PlexPinState.Expired:
                PlexPendingPin.Clear(http);
                return Back("expired");
        }

        PlexPendingPin.Clear(http);
        // plex.tv was asked over the network: the session may have ended, or the account been locked or deleted,
        // meanwhile. The check and the write are one serialized transaction (BEGIN IMMEDIATE), so a user deleted in
        // between can't get users.<id>.plexToken back.
        var userId = pending.UserId;
        var refused = await AdminWrite.RunAsync(db, async () =>
        {
            if (await Sessions.FindActiveAsync(db, pending.SessionId, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } session ||
                session.UserId != userId)
            {
                return AdminError.NotAuthorized;
            }

            // The audit entry is saved with the secret, in the same SaveChanges.
            db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, UserId = userId, Username = session.Username, Action = "user.plex.link" });
            await secrets.SetAsync(PlexSsoSettings.TokenSecretName(userId), status.AuthToken!, cancellationToken);
            return null;
        }, cancellationToken);
        if (refused is not null)
        {
            return ToSignIn();
        }

        await PlexSso.SetCookieAsync(http, userId, cancellationToken);
        return Back("linked");
    }

    private static async Task<IResult> UnlinkAsync(HttpContext http, IAntiforgery antiforgery, SecretStore secrets, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        if (CurrentUser.From(http) is not { Id: { } userId } caller)
        {
            return Results.Unauthorized();
        }

        var refused = await AdminWrite.RunAsync(db, async () =>
        {
            var name = PlexSsoSettings.TokenSecretName(userId);
            if (await db.Secrets.AnyAsync(s => s.Name == name, cancellationToken))
            {
                db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, UserId = userId, Username = caller.Username, Action = "user.plex.unlink" });
                await secrets.RemoveAsync(name, cancellationToken);
            }

            return null;
        }, cancellationToken);
        if (refused is not null)
        {
            return ToSignIn();
        }

        PlexPendingPin.Clear(http);
        await PlexSso.ClearCookieAsync(http, null, cancellationToken);
        return Back("unlinked");
    }

    private static async Task<bool> EnabledAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        (await settings.GetAsync<PlexSsoSettings>(PlexSsoSettings.Section, cancellationToken)).Enabled;

    private static IResult Back(string status) => Results.Redirect(PlexSso.AccountPageWith(status));

    private static IResult ToSignIn() =>
        Results.Redirect($"{AuthSetup.SignInPath}?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(PlexSso.AccountPage)}");

    [LoggerMessage(EventId = 600, Level = LogLevel.Warning, Message = "Plex: plex.tv failed while {Step}")]
    private static partial void LogPlexTvFailed(ILogger logger, Exception exception, string step);
}
