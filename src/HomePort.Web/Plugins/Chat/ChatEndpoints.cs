using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Plugins.Chat;

/// <summary>
/// The chat page's own routes under <see cref="BasePath"/>: the newest messages, posting, deleting (Co-Admin and up)
/// and a server-sent event stream of changes. Every route needs chat access; all but the stream also need the
/// <see cref="ChatAccess.ClientHeader"/>.
/// </summary>
internal static class ChatEndpoints
{
    public const string BasePath = "/api/plugins/chat";

    /// <summary>How often an open stream checks that its session still works and its group may still chat.</summary>
    internal static TimeSpan RecheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    public static void MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        // EventSource can't send headers; a stream only reads, and another site can't read it without CORS.
        var chat = app.MapGroup(BasePath).RequireChatAccess();
        chat.MapGet("/messages", ListAsync).RequireChatClient();
        chat.MapPost("/messages", PostAsync).RequireChatClient();
        chat.MapDelete("/messages/{id:long}", DeleteAsync).RequireChatClient();
        chat.MapGet("/stream", Stream);
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db, SettingsStore store)
    {
        var settings = await ChatSettings.ReadAsync(store, http.RequestAborted);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json((await ChatRules.RecentAsync(db, settings, http.RequestAborted)).Select(ChatRules.View));
    }

    private static async Task<IResult> PostAsync(HttpContext http, [FromBody] PostBody body)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var (message, error) = await ChatRules.PostAsync(http.RequestServices, CurrentUser.From(http), body.Text, http.RequestAborted);
        return error is not null
            ? Results.Json(new { error = error.Message }, statusCode: error.Status)
            : Results.Json(ChatRules.View(message!));
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, long id)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var caller = CurrentUser.From(http);
        if (!caller.Meets(GroupLevels.CoAdmin))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var error = await ChatRules.DeleteAsync(http.RequestServices, caller, id, http.RequestAborted);
        return error is null ? Results.NoContent() : Results.Json(new { error = error.Message }, statusCode: error.Status);
    }

    private static IResult Stream(HttpContext http, ChatHub hub)
    {
        var caller = CurrentUser.From(http);
        if (hub.Listen(caller.Id!.Value) is not { } listener)
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        http.Response.Headers.CacheControl = "no-store";
        // Proxies (nginx) would otherwise hold the events back.
        http.Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(EventsAsync(http, caller, listener, http.RequestAborted));
    }

    private static async IAsyncEnumerable<SseItem<object?>> EventsAsync(
        HttpContext http, CurrentUser caller, ChatHub.Listener listener, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var listening = listener;
        var scopes = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var time = http.RequestServices.GetRequiredService<TimeProvider>();
        yield return new SseItem<object?>(null, "ready") { ReconnectionInterval = TimeSpan.FromSeconds(5) };
        // A stop ends the stream at once, or every update would wait for each open chat (QuickStop). The page connects again by itself.
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        // Checked on a clock of its own, so a busy chat can't keep a stream going for someone signed out or demoted.
        var lastCheck = time.GetTimestamp();
        while (!ends.IsCancellationRequested)
        {
            // Cut off for falling behind (ChatHub): ending the response makes the page reconnect and reload.
            if (listener.Lost)
            {
                yield break;
            }

            ChatEvent? next = null;
            var closed = false;
            var untilCheck = RecheckInterval - time.GetElapsedTime(lastCheck);
            if (untilCheck > TimeSpan.Zero)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ends.Token);
                wait.CancelAfter(untilCheck);
                try
                {
                    if (await listener.Reader.WaitToReadAsync(wait.Token))
                    {
                        listener.Reader.TryRead(out next);
                    }
                    else
                    {
                        closed = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    // Time for the check, or the browser went away or HomePort stops (the loop condition notices).
                }
            }

            if (closed || ends.IsCancellationRequested)
            {
                yield break;
            }

            var checkDue = time.GetElapsedTime(lastCheck) >= RecheckInterval;
            if (checkDue)
            {
                if (!await StillAllowedAsync(scopes, time, caller, cancellationToken))
                {
                    yield return new SseItem<object?>(null, "end");
                    yield break;
                }

                lastCheck = time.GetTimestamp();
            }

            if (next is not null)
            {
                yield return new SseItem<object?>(next.Data, next.Type);
            }
            else if (checkDue)
            {
                yield return new SseItem<object?>(null, "ping");
            }
        }
    }

    /// <summary>The session still works and its group may still chat (a sign-out or demotion elsewhere ends the stream).</summary>
    private static async Task<bool> StillAllowedAsync(IServiceScopeFactory scopes, TimeProvider time, CurrentUser caller, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (caller.SessionId is not { } sessionId ||
            await Sessions.FindActiveAsync(db, sessionId, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } session ||
            session.UserId != caller.Id)
        {
            return false;
        }

        var settings = await ChatSettings.ReadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
        return ChatAccess.Check(settings, caller with { GroupId = session.GroupId }) == ChatAccessResult.Allowed;
    }

    internal sealed record PostBody(string? Text);
}
