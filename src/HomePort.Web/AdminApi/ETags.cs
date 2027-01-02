using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using HomePort.Web.Admin;

namespace HomePort.Web.AdminApi;

/// <summary>
/// Optimistic concurrency for the admin API. Every single resource answers an <c>ETag</c> (a hash of what it returns);
/// <c>PUT</c>, <c>PATCH</c> and <c>DELETE</c> take <c>If-Match</c>, and a mismatch is <c>412</c> with the current ETag,
/// so an agent never overwrites a change it didn't see. <c>If-Match</c> is optional, except for settings (<see cref="Missing"/>). See docs/admin-api.md#etags.
/// </summary>
internal static class ETags
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The strong ETag of <paramref name="view"/>: <c>"&lt;base64url SHA-256 of its JSON&gt;"</c>, quotes included. Hash
    /// what the API returns (secrets appear there only as their write-only shape), so equal answers get equal tags.
    /// </summary>
    public static string For<T>(T view) =>
        "\"" + Base64Url.EncodeToString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(view, Json))) + "\"";

    /// <summary>
    /// Whether an <c>If-Match</c> header value allows a change to a resource whose ETag is <paramref name="current"/>:
    /// no header, <c>*</c>, or one of its tags equal to <paramref name="current"/> (strong comparison, so a weak
    /// <c>W/</c> tag never matches).
    /// </summary>
    public static bool Allows(string? ifMatch, string current)
    {
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            return true;
        }

        return ifMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(tag => tag == "*" || string.Equals(tag, current, StringComparison.Ordinal));
    }

    /// <summary>
    /// For <c>*Admin</c> classes: null when <paramref name="ifMatch"/> allows the change, else the <c>412</c> refusal
    /// carrying the current ETag (<see cref="AdminError.ToProblem"/> puts it in the body and the <c>ETag</c> header).
    /// </summary>
    public static AdminError? Mismatch(string current, string? ifMatch) =>
        Allows(ifMatch, current)
            ? null
            : new AdminError(StatusCodes.Status412PreconditionFailed,
                "It changed since you read it. Read it again, check the change still makes sense, and send the new ETag in If-Match.",
                new CurrentETag(current), "precondition-failed");

    /// <summary>For settings, which are always changed from what was read: the <c>428</c> without a real <c>If-Match</c>, or null.</summary>
    public static AdminError? Missing(string? ifMatch) =>
        string.IsNullOrWhiteSpace(ifMatch) || ifMatch.Split(',', StringSplitOptions.TrimEntries).Contains("*")
            ? new AdminError(StatusCodes.Status428PreconditionRequired,
                "Send the ETag of the settings you read in If-Match (not *), so you don't undo a change you haven't seen.")
            : null;

    /// <summary><paramref name="result"/> with an <c>ETag</c> header.</summary>
    public static IResult With(IResult result, string etag) => WithHeader(result, "ETag", etag);

    public static IResult WithHeader(IResult result, string name, string value) => new HeaderResult(result, name, value);

    /// <summary>The current ETag a <c>412</c> carries, in <see cref="AdminError.Data"/>.</summary>
    internal sealed record CurrentETag(string Value);

    private sealed class HeaderResult(IResult inner, string name, string value) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers[name] = value;
            return inner.ExecuteAsync(httpContext);
        }
    }
}
