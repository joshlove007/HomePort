using HomePort.Web.Auth;

namespace HomePort.Web.Homepage;

/// <summary>HomePort's own homepage routes: each card's data, plus whatever routes the widgets add.</summary>
internal static partial class HomepageEndpoints
{
    public const string DataPath = "/homepage/data/";

    public static void MapHomepageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(DataPath + "{type}", GetDataAsync);
        foreach (var widget in app.ServiceProvider.GetRequiredService<HomepageWidgets>().All)
        {
            widget.Create().MapEndpoints(app);
        }
    }

    /// <summary>
    /// A card's data as JSON, after the item gate: 409 when the item is off, 401 (guest) or 403 (signed in) when the
    /// caller's group may not see it, 422 when the widget isn't set up, 502 when the app couldn't be reached. Errors
    /// are <c>{"error": "..."}</c>.
    /// </summary>
    internal static async Task<IResult> GetDataAsync(string type, HttpContext http, HomepageWidgets widgets, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (widgets.Find(type) is not { } widget || widget.Type != type)
        {
            return Error(StatusCodes.Status404NotFound, "No such homepage widget.");
        }

        var caller = CurrentUser.From(http);
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, caller.GroupId);
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        try
        {
            return Results.Json(await widget.Create().LoadAsync(context!) ?? new { });
        }
        catch (Exception exception) when ((exception is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException) &&
                                          !http.RequestAborted.IsCancellationRequested)
        {
            // The exception text can carry the upstream URL (and with it a token), so only its type is logged.
            LogLoadFailed(loggers.CreateLogger(typeof(HomepageEndpoints)), widget.Type, exception.GetType().Name);
            return Error(StatusCodes.Status502BadGateway, $"{widget.Title} couldn't be reached.");
        }
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Homepage widget '{Type}' couldn't load its data ({Error}).")]
    private static partial void LogLoadFailed(ILogger logger, string type, string error);
}
