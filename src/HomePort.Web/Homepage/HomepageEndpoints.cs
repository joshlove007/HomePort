using System.Text.Json;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Homepage;

/// <summary>HomePort's own homepage routes: each card's data, plus whatever routes the widgets add.</summary>
internal static partial class HomepageEndpoints
{
    public const string DataPath = "/homepage/data/";

    /// <summary>The fixed message a widget's compat route answers with when the widget fails (500).</summary>
    public const string CompatFailureMessage = "Homepage item request failed";

    /// <summary>
    /// Header homepage.js sends with every data request (value <c>1</c>). A page on another site can't add a custom
    /// header without a CORS preflight HomePort never allows, so it can't make HomePort call the apps behind the
    /// widgets with a visitor's cookies.
    /// </summary>
    public const string RequestHeader = "X-HomePort-Homepage";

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
    /// caller's group may not see it, 422 when the widget isn't set up, 400 without <see cref="RequestHeader"/>, 502
    /// when the app couldn't be reached. Errors are <c>{"error": "..."}</c>.
    /// </summary>
    internal static async Task<IResult> GetDataAsync(string type, HttpContext http, HomepageWidgets widgets, ILoggerFactory loggers)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (widgets.Find(type) is not { } widget || widget.Type != type)
        {
            return Error(StatusCodes.Status404NotFound, "No such homepage widget.");
        }

        var caller = CurrentUser.From(http);
        var print = WidgetPrints.Want(http, widget.Type);
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, caller.GroupId);
        if (failure is not null)
        {
            return Error(failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message);
        }

        if (!HasRequestHeader(http))
        {
            return MissingHeader();
        }

        var upstream = UpstreamReads.Watch(http);
        try
        {
            var data = await widget.Create().LoadAsync(context!) ?? new { };
            var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            var json = JsonSerializer.SerializeToElement(data, data.GetType(), options);
            // A card that says it has nothing to show is a failed load, whatever it read. One whose regions load
            // separately, or that skipped its read, says nothing about its app.
            if (CarriesFailure(json))
            {
                await RecordAsync(http, widget.Type, ok: false, print);
            }
            else if (upstream.Seen)
            {
                await RecordAsync(http, widget.Type, ok: true, print);
            }

            return Results.Json(json, options);
        }
        catch (Exception exception) when (IsWidgetFailure(exception, http))
        {
            // The exception text can carry the upstream URL (and with it a token), so only its type is logged.
            LogLoadFailed(loggers.CreateLogger(typeof(HomepageEndpoints)), widget.Type, exception.GetType().Name);
            await RecordAsync(http, widget.Type, ok: false, print);
            return Error(StatusCodes.Status502BadGateway, $"{widget.Title} couldn't be reached.");
        }
    }

    /// <summary>
    /// For a widget's own data routes (the URL of a separately refreshing <c>data-hp-src</c> region):
    /// <c>app.MapGet(...).RequireHomepageHeader()</c> answers 400 without <see cref="RequestHeader"/>. Put the
    /// widget's gate check first in the handler's filters if guests should see the gate's 401 instead.
    /// </summary>
    public static TBuilder RequireHomepageHeader<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) =>
            HasRequestHeader(context.HttpContext) ? next(context) : ValueTask.FromResult<object?>(MissingHeader()));

    /// <summary>
    /// Whether an exception from a widget hook is the widget's failure (answered like an unreachable app) rather than
    /// the caller going away. Widgets parse whatever their app sends, so anything can come out of them: a refused
    /// connection, a timeout, bad JSON, a duplicate key, a corrupt gzip body, an overflow. Nor is it when HomePort itself
    /// stopped reading the request (<see cref="AdminApi.RequestBody"/>), which answers for itself.
    /// </summary>
    internal static bool IsWidgetFailure(Exception exception, HttpContext http) =>
        exception is not AdminApi.RequestBody.RefusedException && (exception is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested);

    /// <summary>
    /// For every route a widget maps itself (<see cref="HomepageWidgetComponent.MapEndpoints"/> and
    /// <see cref="HomepageWidgetComponent.MapCompat"/>): <c>api.MapGet(...).WithWidgetErrors("plex")</c>. Whatever the
    /// handler throws (except the caller going away) is answered like the framework's own routes: Organizr's error
    /// envelope with a 500 and <see cref="CompatFailureMessage"/> under <c>/api/v2</c>, a 502 <c>{"error": ...}</c>
    /// elsewhere. Only the widget type and the exception's type are logged; its text can hold an upstream URL with a
    /// token, and an unhandled exception would be logged in full. Data reads (<see cref="IsDataLoad"/>) also count
    /// towards the widget's health on the admin Overview (<see cref="WidgetHealth"/>), successes as well as failures.
    /// </summary>
    public static TBuilder WithWidgetErrors<TBuilder>(this TBuilder builder, string type)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var health = IsDataLoad(http.Request.Method, http.GetEndpoint());
            var upstream = health ? UpstreamReads.Watch(http) : null;
            var print = health ? WidgetPrints.Want(http, type) : null;
            try
            {
                var result = await next(context);
                switch ((result as IStatusCodeHttpResult)?.StatusCode)
                {
                    // The route said it failed (a compat 401/422 from the app, see UpstreamReads.Failed), or it answered
                    // 200 with a failure, or a 5xx.
                    case var _ when upstream?.Failed == true:
                    case null or < 400 when health && CarriesFailure(result, http):
                    case >= 500:
                        if (health)
                        {
                            await RecordAsync(http, type, ok: false, print);
                        }

                        break;
                    case null or < 400 when upstream?.Seen == true:
                        await RecordAsync(http, type, ok: true, print);
                        break;
                }

                return result;
            }
            catch (Exception exception) when (IsWidgetFailure(exception, http))
            {
                LogLoadFailed(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HomepageEndpoints)), type, exception.GetType().Name);
                if (health)
                {
                    await RecordAsync(http, type, ok: false, print);
                }

                if (http.Request.Path.StartsWithSegments(CompatEndpoints.BasePath))
                {
                    return OrganizrResponse.Error(CompatFailureMessage, StatusCodes.Status500InternalServerError);
                }

                var title = http.RequestServices.GetRequiredService<HomepageWidgets>().Find(type)?.Title ?? type;
                return Error(StatusCodes.Status502BadGateway, $"{title} couldn't be reached.");
            }
        });

    private static async Task RecordAsync(HttpContext http, string type, bool ok, WantedPrint? print)
    {
        if (http.RequestServices.GetService<WidgetHealth>() is { } health && http.RequestServices.GetService<WidgetPrints>() is { } prints)
        {
            health.Loaded(type, ok, await prints.IfCurrentAsync(type, print?.Print, health));
        }
    }

    // Route words that mark a lookup or a check rather than a card's data.
    private static readonly string[] NotDataLoads = ["test", "search", "metadata", "names"];

    /// <summary>
    /// Whether a widget route reads data a card shows (Plex's recent list, a compat <c>.../queue</c> or <c>.../stats</c>),
    /// as opposed to a connection test, a search, a metadata or name lookup or an action (approve, request): only
    /// reads say whether the widget is loading. Decided by the route's own words, never by what fills its parameters
    /// (a healthchecks tag called "test" is still a read). A good answer counts only when the widget really asked its
    /// app (<see cref="UpstreamReads"/>); gate refusals (4xx) count as neither.
    /// </summary>
    internal static bool IsDataLoad(string method, Endpoint? endpoint) =>
        HttpMethods.IsGet(method) &&
        endpoint is RouteEndpoint route &&
        !route.RoutePattern.PathSegments
            .SelectMany(segment => segment.Parts)
            .OfType<RoutePatternLiteralPart>()
            .Any(literal => NotDataLoads.Contains(literal.Content, StringComparer.OrdinalIgnoreCase));

    internal static bool HasRequestHeader(HttpContext http) => http.Request.Headers[RequestHeader] == "1";

    /// <summary>
    /// Whether a widget's 200 answer has a <c>failure</c> (<see cref="HomepageCardFailure"/>): the card shows a problem
    /// instead of data, so for widget health it's a failed load, not a good one (homepage.js reads it the same way).
    /// </summary>
    internal static bool CarriesFailure(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty("failure", out var failure) &&
        failure.ValueKind == JsonValueKind.String && failure.GetString() is { Length: > 0 };

    /// <summary><see cref="CarriesFailure(JsonElement)"/> for what a route handler returned (a JSON result or a plain object).</summary>
    private static bool CarriesFailure(object? result, HttpContext http)
    {
        var value = result switch
        {
            IValueHttpResult valued => valued.Value,
            IResult => null,
            _ => result,
        };
        if (value is null)
        {
            return false;
        }

        var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        return CarriesFailure(value as JsonElement? ?? JsonSerializer.SerializeToElement(value, value.GetType(), options));
    }

    private static IResult MissingHeader() => Error(StatusCodes.Status400BadRequest, $"Send the {RequestHeader}: 1 header.");

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Homepage widget '{Type}' couldn't load its data ({Error}).")]
    private static partial void LogLoadFailed(ILogger logger, string type, string error);
}
