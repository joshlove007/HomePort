namespace HomePort.Web.Admin;

/// <summary>
/// Why an admin change was refused. <see cref="Status"/> is what the Organizr-compatible routes answer with,
/// <see cref="Message"/> is shown to people as well. <see cref="Data"/> is the optional compat payload.
/// </summary>
internal sealed record AdminError(int Status, string Message, object? Data = null)
{
    public static AdminError NotSupplied(string what) => new(StatusCodes.Status422UnprocessableEntity, $"{what} was not supplied");

    public static AdminError OverLimit(int limit) => new(StatusCodes.Status409Conflict, $"String is over limit of: {limit}");

    public static AdminError Invalid(string key) => new(StatusCodes.Status422UnprocessableEntity, $"{key} is invalid");

    /// <summary>The Organizr envelope for this error, for the compat routes.</summary>
    public IResult ToCompatResult() => Compat.OrganizrResponse.Error(Message, Status, Data);

    public static AdminError NotAuthorized { get; } = new(StatusCodes.Status401Unauthorized, Compat.OrganizrResponse.NotAuthorizedMessage);
}
