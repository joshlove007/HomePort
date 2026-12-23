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
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastHeard);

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
        var tokenId = call.Via.TokenId;
        var source = await call.Db.LogbookSources.AsNoTracking().FirstOrDefaultAsync(s => s.TokenId == tokenId, cancellationToken);
        if (source is not { State: LogbookSourceState.Approved })
        {
            return source?.State switch
            {
                null => Problem(StatusCodes.Status403Forbidden, "source-unregistered", "This token has no registration."),
                LogbookSourceState.Pending => Problem(StatusCodes.Status403Forbidden, "source-pending", "An Admin hasn't approved this source yet."),
                _ => Problem(StatusCodes.Status403Forbidden, "source-revoked", "An Admin revoked this source."),
            };
        }

        if (LogbookSignature.Read(http.Request.Headers) is not { } signature || signature.KeyId != LogbookKeys.KeyId(source.CurrentKey) ||
            !signature.Verifies(source.CurrentKey, "logbook/event/v1\n"u8, body.Span))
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

        var (status, refusal) = await LogbookIntake.AcceptAsync(call.Db, source.Id, parsed, body, signature, received, cancellationToken);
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

        return TypedResults.Ok(new SourceStatus(source.Source, StateName(source.State),
            await LogbookSources.HomeportIdAsync(call.Db, http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken),
            LogbookKeys.KeyId(source.CurrentKey), source.Generation, source.LastHeard is { } heard ? Time(heard) : null));
    }

    private static async Task<IResult> RevokeOwnAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var (call, _, problem) = await AdmitAsync(http, null, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        return await ApiTokensAdmin.RevokeAsync(call!, call!.Via.TokenId!.Value, null, cancellationToken) is { } error
            ? Problem(error.Status, error.Code ?? AdminProblem.CodeFor(error.Status), error.Message)
            : TypedResults.NoContent();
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
