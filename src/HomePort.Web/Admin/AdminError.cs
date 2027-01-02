namespace HomePort.Web.Admin;

/// <summary>
/// Why an admin change was refused. <see cref="Status"/> is what the Organizr-compatible routes answer with,
/// <see cref="Message"/> is shown to people as well. <see cref="Data"/> is the optional compat payload.
/// </summary>
/// <param name="Code">
/// A stable, lower-case dotted code for the admin API's problem details (<c>token.scope-not-allowed</c>), which agents
/// may match on; null uses one from the status (<see cref="AdminApi.AdminProblem.CodeFor"/>).
/// </param>
internal sealed record AdminError(int Status, string Message, object? Data = null, string? Code = null)
{
    /// <summary>For the admin API's <c>detail</c>, where its contract promises one: what it's about and what to do.</summary>
    public string? Detail { get; init; }

    /// <summary>Set when it only means that the person has to confirm it's them first: what a page asks for.</summary>
    public Auth.ConfirmAsk? Ask { get; init; }

    /// <summary>More members its contract promises, such as <c>name</c>. Never a secret.</summary>
    public IDictionary<string, object?>? Extra { get; init; }

    /// <summary>How long to wait before trying again: the answer's <c>Retry-After</c>.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>
    /// This refusal as RFC 9457 problem details for <c>/api/admin/v1</c>. <see cref="Data"/> (the compat payload) is never
    /// included, and neither is anything the caller sent.
    /// </summary>
    public IResult ToProblem()
    {
        var code = Code ?? AdminApi.AdminProblem.CodeFor(Status);
        if (RetryAfter is { } wait)
        {
            return AdminApi.ETags.WithHeader((this with { RetryAfter = null }).ToProblem(), "Retry-After",
                ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return Data is AdminApi.ETags.CurrentETag current
            ? AdminApi.ETags.With(AdminApi.AdminProblem.Result(Status, code, Message, extra: new Dictionary<string, object?> { ["etag"] = current.Value }), current.Value)
            : AdminApi.AdminProblem.Result(Status, code, Message,
                Data is AdminApi.ApiBody.InvalidField field ? new Dictionary<string, string[]> { [field.Name] = [Message] } : null, extra: Extra, detail: Detail);
    }

    public static AdminError NotSupplied(string what) => new(StatusCodes.Status422UnprocessableEntity, $"{what} was not supplied");

    public static AdminError OverLimit(int limit) => new(StatusCodes.Status409Conflict, $"String is over limit of: {limit}");

    public static AdminError Invalid(string key) => new(StatusCodes.Status422UnprocessableEntity, $"{key} is invalid");

    /// <summary>The Organizr envelope for this error, for the compat routes.</summary>
    public IResult ToCompatResult() => Compat.OrganizrResponse.Error(Message, Status, Data);

    public static AdminError NotAuthorized { get; } = new(StatusCodes.Status401Unauthorized, Compat.OrganizrResponse.NotAuthorizedMessage);
}
