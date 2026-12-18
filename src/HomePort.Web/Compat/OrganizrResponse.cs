using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's response envelope (docs/spec/api/index.md, "Response envelope"):
/// <c>{"response": {"result": "success|error|warning", "message": string|null, "data": any|null}}</c>
/// with the HTTP status mirroring the outcome. Every compat route answers through here.
/// HomePort never emits the optional <c>exceptions</c> member.
/// </summary>
internal static class OrganizrResponse
{
    public const string ContentType = "application/json;charset=UTF-8";

    public const string NotAuthorizedMessage = "Not Authorized";

    /// <summary>
    /// <c>data</c> keeps the property names it's given: Organizr mixes <c>snake_case</c> columns with <c>camelCase</c>
    /// fields, so compat code names them explicitly (anonymous objects, dictionaries or <c>[JsonPropertyName]</c>).
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = null };

    public static IResult Success(object? data = null, string? message = null, int statusCode = StatusCodes.Status200OK) =>
        Create("success", message, data, statusCode);

    public static IResult Error(string message, int statusCode, object? data = null) =>
        Create("error", message, data, statusCode);

    /// <summary>Only used by sign-in to ask for the 2FA code.</summary>
    public static IResult Warning(string message, object? data = null, int statusCode = StatusCodes.Status200OK) =>
        Create("warning", message, data, statusCode);

    /// <summary>The answer to a failed level check: 401, whether or not the caller is signed in.</summary>
    public static IResult NotAuthorized() => Error(NotAuthorizedMessage, StatusCodes.Status401Unauthorized);

    public static IResult EndpointNotFound(string endpoint, string method) =>
        Error("Endpoint Not Found or Defined", StatusCodes.Status404NotFound, new Dictionary<string, string> { ["endpoint"] = endpoint, ["method"] = method });

    internal static Envelope CreateEnvelope(string result, string? message, object? data) => new(new Body(result, message, data));

    private static IResult Create(string result, string? message, object? data, int statusCode) =>
        // Organizr writes an envelope with its 204s too, but web servers drop it and Kestrel refuses to send one.
        statusCode == StatusCodes.Status204NoContent
            ? Results.NoContent()
            : Results.Json(CreateEnvelope(result, message, data), JsonOptions, ContentType, statusCode);

    internal sealed record Envelope([property: JsonPropertyName("response")] Body Response);

    internal sealed record Body(
        [property: JsonPropertyName("result")] string Result,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("data")] object? Data);
}
