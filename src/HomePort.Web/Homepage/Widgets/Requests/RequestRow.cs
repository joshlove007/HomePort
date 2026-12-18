using System.Globalization;
using HomePort.Data;

namespace HomePort.Web.Homepage.Widgets.Requests;

internal enum RequestState
{
    Pending,
    Approved,
    Declined,
    Failed,
}

/// <summary>One request as the request cards show it, whichever app it came from.</summary>
internal sealed record RequestRow(
    int Id, string Type, string? Title, string? Year, RequestState State, bool Available, string Status, string? RequestedBy, DateTime? Requested, bool Is4k, bool Mine);

/// <summary>A request widget's list options, from its settings section.</summary>
internal sealed record RequestOptions(
    int RequestGroupId, bool LimitUser, int Limit, string TvDefault,
    bool ShowAvailable, bool ShowUnavailable, bool ShowApproved, bool ShowUnapproved, bool ShowDenied)
{
    /// <summary>The most requests HomePort asks an app for at once, whatever the setting says.</summary>
    public const int MaxLimit = 100;

    public int ListLimit => Math.Clamp(Limit, 1, MaxLimit);

    /// <summary>The <c>DefaultFilter...</c> settings: the request's availability and its approval must both be shown.</summary>
    public bool Shows(RequestRow row) =>
        (row.Available ? ShowAvailable : ShowUnavailable) &&
        row.State switch
        {
            RequestState.Pending => ShowUnapproved,
            RequestState.Declined => ShowDenied,
            _ => ShowApproved,
        };

    /// <summary><c>all</c>, <c>first</c> or <c>last</c>; anything else counts as <c>all</c>.</summary>
    public string Seasons => TvDefault?.Trim().ToLowerInvariant() is "first" or "last" ? TvDefault.Trim().ToLowerInvariant() : "all";
}

/// <summary>What a request change came to: 200 with a message, or a status and why not.</summary>
internal sealed record RequestResult(int Status, string Message)
{
    public bool Ok => Status == StatusCodes.Status200OK;

    public static RequestResult Done(string message) => new(StatusCodes.Status200OK, message);

    public IResult ToCompat() => Ok ? Compat.OrganizrResponse.Success(message: Message) : Compat.OrganizrResponse.Error(Message, Status);

    public IResult ToNative() => Ok ? Results.Json(new { ok = true, message = Message }) : Results.Json(new { error = Message }, statusCode: Status);
}

/// <summary>
/// The request cards' JSON (both apps): the rows the settings let through, at most <see cref="MaxRows"/>, and what the
/// caller may do. Who asked for a title is only named to Co-Admins and Admins, and to the person who asked.
/// </summary>
internal static class RequestCard
{
    public const int MaxRows = 50;

    public const string OpenTheHomepage = "Open the homepage to see the requests.";

    /// <summary>
    /// The card. <paramref name="canRequest"/> is the widget's own answer (the request group, and the caller's account in
    /// the app or the Co-Admin fallback), so the search box only shows to people whose requests would go through.
    /// </summary>
    public static object Build(string title, IReadOnlyList<RequestRow> rows, RequestCaller caller, RequestOptions options, string? notice, bool canRequest)
    {
        var visible = rows.Where(options.Shows).ToList();
        var hidden = visible.Count - MaxRows;
        return new
        {
            title,
            notice,
            canRequest,
            canManage = caller.IsManager,
            empty = visible.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            requests = visible.Take(MaxRows).Select(row => Row(row, caller)).ToList(),
        };
    }

    /// <summary>The card for a request from another site: nothing from the app, which was never asked.</summary>
    public static object CrossSite(string title) => new
    {
        title,
        notice = OpenTheHomepage,
        canRequest = false,
        canManage = false,
        empty = false,
        more = (string?)null,
        requests = Array.Empty<object>(),
    };

    /// <summary>A search result for the card: <paramref name="canRequest"/> is false for titles that are already there or requested.</summary>
    public static object SearchRow(int id, string type, string title, string? year, string? status, bool canRequest) => new
    {
        id = id.ToString(CultureInfo.InvariantCulture),
        type,
        typeLabel = type == "tv" ? "Series" : "Movie",
        title,
        year,
        status,
        canRequest,
    };

    private static object Row(RequestRow row, RequestCaller caller) => new
    {
        id = row.Id.ToString(CultureInfo.InvariantCulture),
        type = row.Type,
        typeLabel = row.Type == "tv" ? "Series" : "Movie",
        title = row.Title ?? "Unknown title",
        year = row.Year,
        status = row.Status,
        pending = row.State == RequestState.Pending,
        declined = row.State is RequestState.Declined or RequestState.Failed,
        available = row.Available,
        requestedBy = caller.IsManager ? row.RequestedBy : row.Mine ? "You" : null,
        requested = row.Requested?.ToString("O", CultureInfo.InvariantCulture),
        is4k = row.Is4k,
        canApprove = caller.IsManager && row.State == RequestState.Pending,
        canDelete = caller.IsManager,
    };
}
