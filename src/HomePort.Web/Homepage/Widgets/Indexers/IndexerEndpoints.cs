using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Requests;
using Microsoft.AspNetCore.Http.Features;

namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>
/// The search card's own routes, used by js/widgets/indexers.js: <c>GET /homepage/&lt;app&gt;/search?q=</c> and
/// <c>POST /homepage/&lt;app&gt;/download</c> (<c>{"send": "..."}</c>). Each needs homepage.js's header and HomePort's own
/// origin, then the item gate; sending a result on also needs the app's <c>homepage&lt;App&gt;BackholeDownload</c> switch
/// and an Admin or Co-Admin. Nothing reaches the app before they all pass. Errors are <c>{"error": "..."}</c>.
/// </summary>
internal static class IndexerEndpoints
{
    /// <summary>The largest send request read: a Jackett blackhole link or a Prowlarr release token, with room to spare.</summary>
    public const int MaxBody = 16 * 1024;

    public static void Map(IEndpointRouteBuilder app, IndexerApp indexer)
    {
        app.MapGet($"/homepage/{indexer.Type}/search", (HttpContext http, string? q) => SearchAsync(http, indexer, q))
            .WithWidgetErrors(indexer.Type).RequireHomepageHeader();
        app.MapPost($"/homepage/{indexer.Type}/download", (Delegate)((HttpContext http) => SendAsync(http, indexer)))
            .WithWidgetErrors(indexer.Type).RequireHomepageHeader();
    }

    internal static async Task<IResult> SearchAsync(HttpContext http, IndexerApp app, string? q)
    {
        var (saved, failure) = await GateAsync(http, app, send: false);
        if (failure is not null)
        {
            return failure;
        }

        if (RequestGate.Query(q) is not { } query)
        {
            return Error(StatusCodes.Status422UnprocessableEntity, $"Type 2 to {RequestGate.MaxQueryLength} characters to search.");
        }

        var (settings, apiKey) = saved;
        if (settings.Server() is not { } server || !IndexerSource.IsUsableKey(apiKey))
        {
            return Error(StatusCodes.Status502BadGateway, $"{app.Title} didn't accept the API key.");
        }

        var answer = await IndexerSource.SearchAsync(http.RequestServices, app, server, apiKey!, query, http.RequestAborted);
        if (Upstream.Failure(answer.Status) == UpstreamOutcome.Refused && answer.Releases is null)
        {
            return Error(StatusCodes.Status502BadGateway, $"{app.Title} didn't accept the API key.");
        }

        if (answer.Releases is not { } releases)
        {
            return Error(StatusCodes.Status502BadGateway, $"{app.Title} answered, but not with search results.");
        }

        var canSend = settings.BlackholeDownload && CurrentUser.From(http).Meets(GroupLevels.CoAdmin);
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return Results.Json(new
        {
            results = IndexerRows.Card(http.RequestServices, app, server, apiKey!, releases, canSend, now),
            empty = releases.Count == 0,
            more = releases.Count > IndexerRows.MaxCardResults ? $"Showing the {IndexerRows.MaxCardResults} best of {releases.Count} results." : null,
            note = answer.FailedIndexers is > 0 and var failed ? $"{failed} of {answer.Indexers} indexers couldn't search." : null,
            sendLabel = canSend ? app.SendLabel : null,
        });
    }

    internal static async Task<IResult> SendAsync(HttpContext http, IndexerApp app)
    {
        var (saved, failure) = await GateAsync(http, app, send: true);
        if (failure is not null)
        {
            return failure;
        }

        if (await ReadBodyAsync(http.Request) is not { } body || body.Text("send") is not { Length: > 0 } key)
        {
            return Error(StatusCodes.Status422UnprocessableEntity, "Send the result's key as JSON: {\"send\": \"...\"}.");
        }

        var (outcome, message) = await SendSavedAsync(http, app, saved, CurrentUser.From(http), key);
        return outcome == IndexerSendOutcome.Sent
            ? Results.Json(new { message })
            : Error(outcome switch
            {
                IndexerSendOutcome.Invalid => StatusCodes.Status422UnprocessableEntity,
                IndexerSendOutcome.Expired => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status502BadGateway,
            }, message);
    }

    /// <summary>
    /// Sends a result on with the snapshot the gate checked, and audits it when it worked. The message says what
    /// happened in plain words, never the app's own text (Jackett's errors name server folders).
    /// </summary>
    internal static async Task<(IndexerSendOutcome Outcome, string Message)> SendSavedAsync(
        HttpContext http, IndexerApp app, (IndexerSettings Settings, string? ApiKey) saved, CurrentUser caller, string? key)
    {
        var services = http.RequestServices;
        if (saved.Settings.Server() is not { } server || !IndexerSource.IsUsableKey(saved.ApiKey))
        {
            return (IndexerSendOutcome.Refused, $"{app.Title} didn't accept the API key.");
        }

        var (outcome, indexer) = await IndexerSource.SendAsync(services, app, server, saved.ApiKey!, key, http.RequestAborted);
        if (outcome == IndexerSendOutcome.Sent)
        {
            var db = services.GetRequiredService<HomePortDb>();
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.download",
                app == IndexerApp.Jackett ? $"Jackett search result to the blackhole folder (indexer {indexer})" : $"Prowlarr search result to the download client (indexer {indexer})");
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return (outcome, outcome switch
        {
            IndexerSendOutcome.Sent => app.Sent,
            IndexerSendOutcome.Invalid => $"That isn't one of {app.Title}'s search results. Search again.",
            IndexerSendOutcome.Refused => $"{app.Title} didn't accept the API key.",
            IndexerSendOutcome.Expired => $"{app.Title} no longer has that result. Search again.",
            _ when app == IndexerApp.Jackett => "Jackett couldn't save it. Check that its blackhole folder is set and the indexer works.",
            _ => "Prowlarr couldn't send it. Check its download client and the indexer.",
        });
    }

    /// <summary>
    /// Same origin, then the item gate (and, to send, the app's switch and the Co-Admin level as one gate rule), all
    /// read in the snapshot the route then talks to the app with.
    /// </summary>
    private static async Task<((IndexerSettings Settings, string? ApiKey) Saved, IResult? Failure)> GateAsync(HttpContext http, IndexerApp app, bool send)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return (default, Error(StatusCodes.Status403Forbidden, "Cross-site requests aren't allowed."));
        }

        var user = CurrentUser.From(http);
        var widget = http.RequestServices.GetRequiredService<HomepageWidgets>().Find(app.Type)!;
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, user.GroupId, context => SendRulesAsync(context, app, send));
        if (failure is not null)
        {
            var status = failure.Status == StatusCodes.Status401Unauthorized && user.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status;
            return (default, Error(status, failure.Message));
        }

        return (await IndexerSource.ReadSavedAsync(context!, app), null);
    }

    /// <summary>Sending on as a gate rule: the app's switch (409 when off) and the Co-Admin level (401 below it).</summary>
    internal static async Task<IReadOnlyList<HomepageGateRule>> SendRulesAsync(HomepageWidgetContext context, IndexerApp app, bool send)
    {
        if (!send)
        {
            return [];
        }

        var (settings, _) = await IndexerSource.ReadSavedAsync(context, app);
        return [new HomepageGateRule(app.BlackholeKey, settings.BlackholeDownload, GroupLevels.CoAdmin)];
    }

    /// <summary>A send request's body (JSON, or a form for the compat route), at most <see cref="MaxBody"/> bytes; null when it's bigger.</summary>
    internal static async Task<CompatBody?> ReadBodyAsync(HttpRequest request)
    {
        if (request.ContentLength > MaxBody)
        {
            return null;
        }

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBody;
        }

        try
        {
            return await CompatBody.ReadAsync(request);
        }
        catch (BadHttpRequestException exception) when (exception is not AdminApi.RequestBody.RefusedException)
        {
            return null;
        }
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);
}
