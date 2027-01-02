using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>
/// Logbook intake under <c>/api/admin/v1/logbook</c> (docs/logbook-events.md). Only a <c>logbook:write</c> bearer token
/// works here, never a session, and every answer is checked in the contract's order, so these routes authorize
/// themselves rather than through <c>RequireAdminApi</c>.
/// </summary>
internal static partial class LogbookEndpoints
{
    public const int BodyLimit = 16_384;

    internal sealed record SourceRegistered(string Source, string State, string HomeportId, string KeyId, int Generation);

    internal sealed record SourceStatus(
        string Source, string State, string HomeportId, string KeyId, int Generation,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DrainingKeyId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OldKeyRetiresAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastHeard);

    internal sealed record KeyRotated(string KeyId, int Generation, string OldKeyRetiresAt);

    public static void MapLogbookApi(this RouteGroupBuilder api)
    {
        var logbook = api.MapGroup("/logbook").WithTags("Logbook")
            .WithMetadata(new AdminApiAccess(AgentScopes.LogbookWrite, GroupLevels.Admin, AdminRisk.Normal));

        logbook.MapPost("/events", AcceptAsync)
            .WithName("logbook.events.send")
            .WithSummary("Send one signed Logbook event")
            .Produces<EventStatus>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        logbook.MapPost("/sources", RegisterAsync)
            .WithName("logbook.sources.register")
            .WithSummary("Register a Logbook source's key with this token; an Admin approves it after comparing six words")
            .Produces<SourceRegistered>(StatusCodes.Status201Created)
            .Produces<SourceRegistered>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        logbook.MapGet("/sources/{installId}", StatusAsync)
            .WithName("logbook.sources.status")
            .WithSummary("This token's own source: its state and current key")
            .Produces<SourceStatus>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        logbook.MapPost("/sources/{installId}/rotations", RotateAsync)
            .WithName("logbook.sources.rotate")
            .WithSummary("Replace this source's signing key, signed with the current one")
            .Produces<KeyRotated>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        logbook.MapDelete("/sources/me", RevokeOwnAsync)
            .WithName("logbook.sources.revoke-token")
            .WithSummary("Revoke the calling token, which ends its registration")
            .Produces(StatusCodes.Status204NoContent);
    }

    internal sealed record EventStatus(string Status);

    // Steps 5 to 13 of §3, after AdmitAsync's 0 to 4.
    private static async Task<IResult> AcceptAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (call, body, problem) = await AdmitAsync(http, "application/cloudevents+json", cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var received = call!.Now;
        var (source, refused) = await ApprovedSourceAsync(call, cancellationToken);
        if (source is null)
        {
            return refused!;
        }

        var signature = LogbookSignature.Read(http.Request.Headers);
        var draining = signature is not null && LogbookRotation.IsDraining(source, received) && signature.KeyId == LogbookKeys.KeyId(source.PreviousKey);
        var key = draining ? source.PreviousKey! : source.CurrentKey;
        if (signature is null || signature.KeyId != LogbookKeys.KeyId(key) || !signature.Verifies(key, "logbook/event/v1\n"u8, body.Span))
        {
            return Problem(StatusCodes.Status400BadRequest, "bad-signature", "The signature doesn't verify with the source's current key.");
        }

        if (LogbookEvents.Parse(body, source.Kind) is not { } parsed)
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid-envelope", "The event isn't in the contract's exact form.");
        }

        if (parsed.Source != source.Source)
        {
            return Problem(StatusCodes.Status400BadRequest, "source-mismatch", "The event's source isn't this registration's.");
        }

        if (http.RequestServices.GetRequiredService<LogbookLimits>().TakeSource(source.Source, parsed.IsHeartbeat) is { } wait)
        {
            return RateLimited(http, wait);
        }

        if (draining && parsed.Time > LogbookRotation.Cutoff(source))
        {
            return Problem(StatusCodes.Status400BadRequest, "bad-signature", "That key was replaced before the event happened.");
        }

        var (status, refusal) = await LogbookIntake.AcceptAsync(
            call.Db, http.RequestServices.GetRequiredService<LogbookCaps>(), source.Id, parsed, body, signature, received, cancellationToken);
        var notifier = http.RequestServices.GetRequiredService<LogbookNotifier>();
        if (refusal is null)
        {
            if (parsed.Critical is not null && status == "accepted")
            {
                notifier.ReserveHasRoom(source.Source);
            }

            return TypedResults.Json(new EventStatus(status!), statusCode: StatusCodes.Status202Accepted);
        }

        if (refusal.Code == "critical-store-full")
        {
            notifier.ReserveFull(source.Source);
        }

        if (refusal.Status == StatusCodes.Status503ServiceUnavailable)
        {
            http.Response.Headers.RetryAfter = "600";
        }

        return Problem(refusal.Status, refusal.Code, refusal.Title);
    }

    // Step 5: this token's registration, approved.
    private static async Task<(LogbookSource? Source, IResult? Problem)> ApprovedSourceAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var tokenId = call.Via.TokenId;
        var source = await call.Db.LogbookSources.AsNoTracking().FirstOrDefaultAsync(s => s.TokenId == tokenId, cancellationToken);
        return source?.State switch
        {
            LogbookSourceState.Approved => (source, null),
            null => (null, Problem(StatusCodes.Status403Forbidden, "source-unregistered", "This token has no registration.")),
            LogbookSourceState.Pending => (null, Problem(StatusCodes.Status403Forbidden, "source-pending", "An Admin hasn't approved this source yet.")),
            _ => (null, Problem(StatusCodes.Status403Forbidden, "source-revoked", "An Admin revoked this source.")),
        };
    }

    private static async Task<IResult> RotateAsync(HttpContext http, string installId, CancellationToken cancellationToken)
    {
        var (call, body, problem) = await AdmitAsync(http, "application/json", cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var (source, refused) = await ApprovedSourceAsync(call!, cancellationToken);
        if (source is null)
        {
            return refused!;
        }

        var homeportId = await LogbookSources.HomeportIdAsync(call!.Db, http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken);
        var (accepted, refusal) = await LogbookRotation.RotateAsync(
            call, source.Id, installId, homeportId, body, LogbookSignature.Read(http.Request.Headers), cancellationToken);
        if (accepted is not null)
        {
            return TypedResults.Ok(new KeyRotated(accepted.KeyId, accepted.Generation, Time(accepted.OldKeyRetires)));
        }

        if (refusal!.RetryAt is not { } at)
        {
            return Problem(refusal.Status, refusal.Code, refusal.Title);
        }

        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((at - call.Now).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return AdminProblem.Result(refusal.Status, refusal.Code, refusal.Title,
            extra: new Dictionary<string, object?> { ["oldKeyRetiresAt"] = Time(at) });
    }

    private static async Task<IResult> RegisterAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (call, body, problem) = await AdmitAsync(http, "application/json", cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        if (LogbookSources.Parse(body) is not { } registration)
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid-envelope", "The registration isn't in the contract's exact form.");
        }

        var (status, source, refusal) = await LogbookSources.RegisterAsync(call!, registration, cancellationToken);
        if (refusal is not null)
        {
            return Problem(refusal.Status, refusal.Code, refusal.Title);
        }

        var answer = new SourceRegistered(source!.Source, StateName(source.State),
            await LogbookSources.HomeportIdAsync(call!.Db, http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken),
            LogbookKeys.KeyId(source.CurrentKey), source.Generation);
        return TypedResults.Json(answer, statusCode: status);
    }

    private static async Task<IResult> StatusAsync(HttpContext http, string installId, CancellationToken cancellationToken)
    {
        var (call, _, problem) = await AdmitAsync(http, null, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var tokenId = call!.Via.TokenId;
        if (await call.Db.LogbookSources.AsNoTracking().FirstOrDefaultAsync(s => s.TokenId == tokenId, cancellationToken) is not { } source)
        {
            return Problem(StatusCodes.Status403Forbidden, "source-unregistered", "This token has no registration yet.");
        }

        if (!InstallId().IsMatch(installId) || source.Source != $"{ItemOwners.Name(call.OwnerScope!.Value)}://{installId}")
        {
            return Problem(StatusCodes.Status404NotFound, "not-found", "That isn't this token's source.");
        }

        var draining = LogbookRotation.IsDraining(source, call.Now);
        return TypedResults.Ok(new SourceStatus(source.Source, StateName(source.State),
            await LogbookSources.HomeportIdAsync(call.Db, http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken),
            LogbookKeys.KeyId(source.CurrentKey), source.Generation,
            draining ? LogbookKeys.KeyId(source.PreviousKey) : null, draining ? Time(source.PreviousKeyRetires!.Value) : null,
            source.LastHeard is { } heard ? Time(heard) : null));
    }

    private static async Task<IResult> RevokeOwnAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (call, _, problem) = await AdmitAsync(http, null, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        // Under the write lock, where the token is checked again: of two at once, the second is refused and notes nothing.
        if (await AdminWrite.RunAsync(call!.Db, () => ApiTokensAdmin.RevokeAsync(call, call.Via.TokenId!.Value, null, cancellationToken), cancellationToken) is not { } error)
        {
            return TypedResults.NoContent();
        }

        // A token that stopped working while this waited is refused as at step 2, without saying why, like an event or a rotation.
        return SaveCheck.Refused(http)
            ? Problem(StatusCodes.Status401Unauthorized, "auth.token-refused", "The token was refused.")
            : Problem(error.Status, error.Code ?? AdminProblem.CodeFor(error.Status), error.Message);
    }

    /// <summary>Steps 0 to 4 of §3, in order: size, media type, token, the per-token limit, scope.</summary>
    private static async Task<(AdminCall? Call, ReadOnlyMemory<byte> Body, IResult? Problem)> AdmitAsync(
        HttpContext http, string? mediaType, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> body = default;
        if (mediaType is not null)
        {
            if (await ReadBodyAsync(http.Request, cancellationToken) is not { } read)
            {
                return (null, default, Problem(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The body is larger than 16,384 bytes."));
            }

            if (!IsMediaType(http.Request, mediaType))
            {
                return (null, default, Problem(StatusCodes.Status415UnsupportedMediaType, "request.media-type", $"Send {mediaType}, uncompressed."));
            }

            body = read;
        }

        var result = AgentAuth.Bearer(http.Request) is null ? null : await http.AuthenticateAsync(AgentAuth.Scheme);
        if (result is not { Succeeded: true } || AgentAuth.CallerFrom(result.Principal) is not { IsToken: true } caller)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return (null, default, result is null
                ? Problem(StatusCodes.Status401Unauthorized, "auth.required", "Send the source's token as Authorization: Bearer hp_...")
                : Problem(StatusCodes.Status401Unauthorized, "auth.token-refused", "The token was refused."));
        }

        http.User = result.Principal;
        if (http.RequestServices.GetRequiredService<LogbookLimits>().Take(caller.Key) is { } wait)
        {
            return (null, default, RateLimited(http, wait));
        }

        if (!caller.Scopes!.Contains(AgentScopes.LogbookWrite) || !LogbookSources.IsSenderKind(caller.OwnerScope))
        {
            const string Refused = "This route needs a logbook:write token of Rigging or SHIP.";
            await AdminApiRefusals.RecordAsync(http, caller, Refused);
            return (null, default, Problem(StatusCodes.Status403Forbidden, "auth.scope", Refused));
        }

        return (AgentAuth.CallFor(http), body, null);
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > BodyLimit)
        {
            return null;
        }

        var buffer = new byte[BodyLimit + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return length > BodyLimit ? null : buffer[..length];
    }

    // Exactly one Content-Type, the media type with at most charset=utf-8, and no Content-Encoding (§2.1).
    internal static bool IsMediaType(HttpRequest request, string mediaType) =>
        request.Headers.ContentType is [{ } value] && !request.Headers.ContainsKey("Content-Encoding") &&
        Regex.IsMatch(value.Trim(), $"^{Regex.Escape(mediaType)}([ \\t]*;[ \\t]*charset=(\"utf-8\"|utf-8))?\\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static IResult Problem(int status, string code, string title) => AdminProblem.Result(status, code, title);

    private static IResult RateLimited(HttpContext http, int seconds)
    {
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Problem(StatusCodes.Status429TooManyRequests, "rate-limited", "Too many requests. Wait for the time in Retry-After.");
    }

    private static string StateName(LogbookSourceState state) => state switch
    {
        LogbookSourceState.Approved => "approved",
        LogbookSourceState.Revoked => "revoked",
        _ => "pending",
    };

    internal static string Time(DateTime time) => time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    [GeneratedRegex("^[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex InstallId();
}
