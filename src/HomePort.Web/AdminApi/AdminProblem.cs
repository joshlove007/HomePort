using System.Diagnostics;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The admin API's errors: RFC 9457 problem details (<c>application/problem+json</c>) with a stable <c>code</c> for
/// agents and a <c>title</c> for people. Nothing the caller sent is ever echoed back. See docs/admin-api.md#errors.
/// </summary>
internal static class AdminProblem
{
    public const string TypeBase = "https://github.com/joshlove007/HomePort/blob/main/docs/admin-api.md#errors";

    /// <summary>A generic code for a status, when the refusal didn't name its own.</summary>
    public static string CodeFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "request.invalid",
        StatusCodes.Status401Unauthorized => "auth.required",
        StatusCodes.Status403Forbidden => "auth.forbidden",
        StatusCodes.Status404NotFound => "not-found",
        StatusCodes.Status408RequestTimeout => "request.timeout",
        StatusCodes.Status409Conflict => "conflict",
        StatusCodes.Status412PreconditionFailed => "precondition-failed",
        StatusCodes.Status413PayloadTooLarge => "request.too-large",
        StatusCodes.Status415UnsupportedMediaType => "request.media-type",
        StatusCodes.Status422UnprocessableEntity => "validation",
        StatusCodes.Status428PreconditionRequired => "precondition-required",
        StatusCodes.Status429TooManyRequests => "rate-limited",
        _ => status >= 500 ? "server-error" : "error",
    };

    /// <param name="code">Stable and lower-case dotted (<c>auth.scope</c>, <c>setup.closed</c>); agents may match on it.</param>
    /// <param name="title">Human words, in HomePort's tone. Never a value the caller sent.</param>
    /// <param name="errors">Per-field messages for <c>422</c>, keyed by the field's JSON name.</param>
    /// <param name="extra">More members for the body (an <c>etag</c>, for example). Never a secret.</param>
    /// <param name="detail">What it's about and what to do, for the few codes that document it.</param>
    public static IResult Result(int status, string code, string title, IDictionary<string, string[]>? errors = null, IDictionary<string, object?>? extra = null, string? detail = null)
    {
        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code };
        if (errors is { Count: > 0 })
        {
            extensions["errors"] = errors;
        }

        foreach (var (key, value) in extra ?? new Dictionary<string, object?>())
        {
            extensions[key] = value;
        }

        if (Activity.Current?.Id is { } trace)
        {
            extensions["traceId"] = trace;
        }

        return TypedResults.Problem(detail: detail, statusCode: status, title: title, type: TypeBase, extensions: extensions);
    }

    /// <summary>Writes a problem as the whole response (for middleware and authentication handlers).</summary>
    public static Task WriteAsync(HttpContext http, int status, string code, string title, IDictionary<string, object?>? extra = null) =>
        Result(status, code, title, extra: extra).ExecuteAsync(http);
}
