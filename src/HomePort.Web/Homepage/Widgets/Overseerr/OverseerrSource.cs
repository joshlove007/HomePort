using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Homepage.Widgets.Requests;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>
/// Seerr as the request widget talks to it for one request: the client, the API key and the widget's options, plus
/// what was already looked up about the caller (their Seerr account, whether 4K is wanted), so each is asked once.
/// </summary>
internal sealed record OverseerrConnection(SeerrClient Client, SeerrCaller Caller, OverseerrSettings Options, string Address)
{
    internal Dictionary<RequestCaller, Task<int?>> Accounts { get; } = [];

    internal Dictionary<string, Task<bool>> Wants4k { get; } = [];
}

/// <summary>
/// The Seerr request widget's work, for the card, its buttons and the compat routes. Seerr's address, certificate
/// options and API key are single sign-on's (<c>sso.seerr</c>): Organizr has one <c>overseerrURL</c> and
/// <c>overseerrToken</c> for both, and the API key is only ever sent to that address with those options, as the
/// config API and the single sign-on page already enforce.
/// </summary>
internal static class OverseerrSource
{
    public const string ClientName = "overseerr";

    public const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>Seerr accounts are read this many at a time, for at most <see cref="MaxUserPages"/> pages.</summary>
    public const int UserPageSize = 100;

    public const int MaxUserPages = 20;

    /// <summary>When Seerr ignores the list's filters, this many requests at a time are scanned, for at most <see cref="MaxScanPages"/> pages.</summary>
    public const int ScanPageSize = 100;

    public const int MaxScanPages = 10;

    public const string Unlinked = "Your HomePort account isn't linked to a Seerr account (same Plex email, or Plex or Jellyfin user name), so your requests can't be shown here.";

    public const string CantRequest = "Your HomePort account isn't linked to a Seerr account (same Plex email, or Plex or Jellyfin user name), so you can't request from here.";

    /// <summary>The saved connection, API key and options, read as one snapshot that has ended when this returns.</summary>
    public static Task<(SeerrSsoSettings Sso, string? ApiKey, OverseerrSettings Options)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var store = services.GetRequiredService<SettingsStore>();
            var sso = await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
            var file = string.IsNullOrWhiteSpace(sso.ApiKeyFile) ? null : sso.ApiKeyFile.Trim();
            return (sso, await services.GetRequiredService<SecretStore>().ResolveAsync(SeerrSsoSettings.ApiKeySecret, file, cancellationToken),
                await store.GetAsync<OverseerrSettings>(OverseerrSettings.Section, cancellationToken));
        }, cancellationToken);

    /// <summary>
    /// The request's snapshot of <see cref="ReadSavedAsync(IServiceProvider, CancellationToken)"/>
    /// (<see cref="HomepageWidgetContext.SnapshotAsync"/>): read in the gate's own snapshot (by the setup check and the
    /// request rule), so the card and the routes talk to Seerr with exactly the address and key the gate authorized.
    /// </summary>
    public static Task<(SeerrSsoSettings Sso, string? ApiKey, OverseerrSettings Options)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    public static async Task<OverseerrConnection> OpenAsync(HomepageWidgetContext context)
    {
        var (sso, apiKey, options) = await ReadSavedAsync(context);
        return Connect(context.Services, sso, apiKey, options);
    }

    /// <summary>
    /// The client for Seerr at single sign-on's address, with its stricter certificate policy (an https address with an IP
    /// is checked too). Throws <see cref="HttpRequestException"/> when the address or the key is missing.
    /// </summary>
    public static OverseerrConnection Connect(IServiceProvider services, SeerrSsoSettings sso, string? apiKey, OverseerrSettings options)
    {
        if (sso.ApiUrl is not { } url || string.IsNullOrEmpty(apiKey) ||
            IntegrationServer.Create(sso.Url, sso.DisableCertCheck, sso.UseCustomCertificate) is not { } server)
        {
            throw new HttpRequestException("Seerr's URL or API key isn't set.");
        }

        var tls = SsoHttp.TlsFor(server, services.GetRequiredService<CustomCertificateAuthority>().IsAvailable);
        var http = services.GetRequiredService<IntegrationClients>().CreateHttpClient(ClientName, server, tls);
        http.MaxResponseContentBufferSize = MaxResponseBytes;
        return new OverseerrConnection(new SeerrClient(http), new SeerrCaller(url, ApiKey: apiKey), options, url.AbsoluteUri);
    }

    public static RequestOptions Options(OverseerrSettings settings) => new(
        settings.RequestGroupId, settings.LimitUser, settings.Limit, settings.TvDefault, settings.DefaultFilterAvailable, settings.DefaultFilterUnavailable,
        settings.DefaultFilterApproved, settings.DefaultFilterUnapproved, settings.DefaultFilterDenied);

    /// <summary>
    /// The requests <paramref name="who"/> may see, newest first: everyone's, or only their own when the list is limited
    /// to people's own and they aren't a Co-Admin. <c>Unlinked</c> is true (and the list empty) when their own account
    /// can't be found: that never falls back to everyone's.
    /// </summary>
    public static async Task<(IReadOnlyList<SeerrRequest> Requests, int Total, bool Unlinked)> ListAsync(
        OverseerrConnection connection, RequestCaller who, string mediaType, int take, int skip, CancellationToken cancellationToken)
    {
        int? own = null;
        if (connection.Options.LimitUser && !who.IsManager)
        {
            own = await AccountAsync(connection, who, cancellationToken);
            if (own is null)
            {
                return ([], 0, true);
            }
        }

        bool Wanted(SeerrRequest r) => (mediaType == "all" || r.MediaType == mediaType) && (own is null || r.RequestedBy?.Id == own);

        // Only an unfiltered list takes Seerr's page and count as they are. Any filter (media type, the caller's own) is
        // applied and counted here: an older Seerr ignores filters it doesn't know, and a page that happens to match
        // proves nothing (its count would be everyone's, its offsets everyone's).
        if (own is null && mediaType == "all")
        {
            var page = await connection.Client.GetRequestsAsync(connection.Caller, take, skip, mediaType, null, cancellationToken);
            return ([.. page.Requests.Take(take)], page.Total, false);
        }

        // Look through the newest requests (a bounded number) for the wanted ones, page those, and count only them.
        var found = new List<SeerrRequest>();
        var seen = new HashSet<int>();
        for (var scan = 0; scan < MaxScanPages; scan++)
        {
            var batch = await connection.Client.GetRequestsAsync(connection.Caller, ScanPageSize, scan * ScanPageSize, mediaType, own, cancellationToken);
            var fresh = batch.Requests.Where(r => seen.Add(r.Id)).ToList();
            found.AddRange(fresh.Where(Wanted));
            if (batch.Requests.Count < ScanPageSize || fresh.Count == 0)
            {
                break;
            }
        }

        return ([.. found.Skip(skip).Take(take)], found.Count, false);
    }

    /// <summary>
    /// The caller's Seerr account id, matched by the names HomePort vouches for against what the account can't set
    /// itself: a Plex account's email, and the Plex or Jellyfin user name Seerr signs it in with (never Seerr's own
    /// <c>username</c>). Null when there's no single match, or when Seerr's account list couldn't be read in full (a
    /// second account with the same name could be on a page that wasn't read). Asked once per connection.
    /// </summary>
    public static Task<int?> AccountAsync(OverseerrConnection connection, RequestCaller who, CancellationToken cancellationToken)
    {
        if (who.Username is null && who.Email is null)
        {
            return Task.FromResult<int?>(null);
        }

        lock (connection.Accounts)
        {
            if (!connection.Accounts.TryGetValue(who, out var lookup))
            {
                connection.Accounts[who] = lookup = LookUpAccountAsync(connection, who, cancellationToken);
            }

            return lookup;
        }
    }

    private static async Task<int?> LookUpAccountAsync(OverseerrConnection connection, RequestCaller who, CancellationToken cancellationToken)
    {
        var list = await connection.Client.GetUsersAsync(connection.Caller, UserPageSize, MaxUserPages, cancellationToken);
        if (!list.Complete)
        {
            return null;
        }

        var accounts = list.Users.Select(u => new RequestAccount(u.Id.ToString(CultureInfo.InvariantCulture), u.VerifiedEmail, u.Names));
        return who.Match(accounts) is { } match ? int.Parse(match.Key, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Whether a request for <paramref name="mediaType"/> would be a 4K one: <c>overseerrPrefer4K</c> and a 4K server for it. Asked once per connection.</summary>
    public static Task<bool> Wants4kAsync(OverseerrConnection connection, string mediaType, CancellationToken cancellationToken)
    {
        if (!connection.Options.Prefer4k)
        {
            return Task.FromResult(false);
        }

        lock (connection.Wants4k)
        {
            if (!connection.Wants4k.TryGetValue(mediaType, out var lookup))
            {
                connection.Wants4k[mediaType] = lookup = connection.Client.Has4kServerAsync(connection.Caller, mediaType, cancellationToken);
            }

            return lookup;
        }
    }

    /// <summary>Whether the caller may request here: the request group, and their own Seerr account or the Co-Admin fallback.</summary>
    public static async Task<bool> CanRequestAsync(OverseerrConnection connection, RequestCaller who, CancellationToken cancellationToken) =>
        GroupLevels.Allows(who.GroupId, connection.Options.RequestGroupId) &&
        (who.IsManager || await AccountAsync(connection, who, cancellationToken) is not null);

    /// <summary>The card's rows, named from Seerr (cached).</summary>
    public static async Task<List<RequestRow>> RowsAsync(
        OverseerrConnection connection, IReadOnlyList<SeerrRequest> requests, bool mine, OverseerrTitles titles, CancellationToken cancellationToken)
    {
        var names = await titles.GetAsync(connection, requests.Select(r => (r.MediaType, r.TmdbId)), cancellationToken);
        return [.. requests.Select(r => Row(r, names.GetValueOrDefault((r.MediaType, r.TmdbId)), mine))];
    }

    internal static RequestRow Row(SeerrRequest request, SeerrTitle? title, bool mine)
    {
        var state = request.Status switch
        {
            SeerrRequest.Pending => RequestState.Pending,
            SeerrRequest.Declined => RequestState.Declined,
            SeerrRequest.Failed => RequestState.Failed,
            _ => RequestState.Approved,
        };
        var available = request.MediaStatus == SeerrClient.MediaAvailable || request.Status == SeerrRequest.Completed;
        var status = state switch
        {
            RequestState.Pending => "Pending approval",
            RequestState.Declined => "Declined",
            RequestState.Failed => "Failed",
            _ when available => "Available",
            _ => MediaStatus(request.MediaStatus) ?? "Approved",
        };
        var requestedBy = request.RequestedBy is { } user ? user.DisplayName : null;
        return new RequestRow(request.Id, request.MediaType, title?.Title, title?.Year, state, available, status, requestedBy, request.Created, request.Is4k, mine);
    }

    /// <summary>A title's availability in words; null when there's nothing to say (unknown, not requested).</summary>
    internal static string? MediaStatus(int status) => status switch
    {
        SeerrClient.MediaAvailable => "Available",
        SeerrClient.MediaPartiallyAvailable => "Partly available",
        SeerrClient.MediaProcessing => "Processing",
        SeerrClient.MediaPending => "Requested",
        _ => null,
    };

    /// <summary>
    /// Requests a title as the caller's own Seerr account, so Seerr applies that account's permissions, quotas and
    /// auto-approval. Co-Admins and Admins without an account request as the API key's account; anyone else without one
    /// can't. <paramref name="seasons"/>: null for the configured default, empty for every season.
    /// </summary>
    public static async Task<RequestResult> CreateAsync(
        OverseerrConnection connection, RequestCaller who, string type, int tmdbId, List<int>? seasons, CancellationToken cancellationToken)
    {
        var account = await AccountAsync(connection, who, cancellationToken);
        if (account is null && !who.IsManager)
        {
            return new RequestResult(StatusCodes.Status403Forbidden, CantRequest);
        }

        try
        {
            if (type == "tv" && seasons is null)
            {
                seasons = await DefaultSeasonsAsync(connection, tmdbId, cancellationToken);
            }

            var is4k = await Wants4kAsync(connection, type, cancellationToken);
            await connection.Client.CreateRequestAsync(connection.Caller, type, tmdbId, seasons, is4k, account, cancellationToken);
            return RequestResult.Done("Requested");
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            return status switch
            {
                StatusCodes.Status409Conflict => new RequestResult(StatusCodes.Status409Conflict, "This has already been requested."),
                StatusCodes.Status403Forbidden => new RequestResult(StatusCodes.Status409Conflict, "Seerr didn't allow this request (permissions or quota)."),
                _ => new RequestResult(StatusCodes.Status409Conflict, $"Seerr refused the request ({status})."),
            };
        }
    }

    /// <summary>The seasons <c>overseerrTvDefault</c> asks for: empty (every season), or the first or last numbered one.</summary>
    private static async Task<List<int>> DefaultSeasonsAsync(OverseerrConnection connection, int tmdbId, CancellationToken cancellationToken)
    {
        var scope = Options(connection.Options).Seasons;
        if (scope == "all" || await connection.Client.GetTitleAsync(connection.Caller, "tv", tmdbId, cancellationToken) is not { } title)
        {
            return [];
        }

        var numbers = title.Seasons.Select(s => s.Number).Where(n => n > 0).ToList();
        return numbers.Count == 0 ? [] : [scope == "first" ? numbers.Min() : numbers.Max()];
    }

    /// <summary>
    /// <c>approve</c>, <c>deny</c>, <c>delete</c>, or <c>available</c>, <c>unavailable</c>, <c>pending</c> (which set the
    /// requested title's availability) for request <paramref name="id"/>. Only for Co-Admins and Admins.
    /// </summary>
    public static async Task<RequestResult> ManageAsync(OverseerrConnection connection, string action, int id, CancellationToken cancellationToken)
    {
        var client = connection.Client;
        var caller = connection.Caller;
        try
        {
            switch (action)
            {
                case "approve" or "deny":
                    await client.SetRequestStatusAsync(caller, id, action == "approve", cancellationToken);
                    return RequestResult.Done(action == "approve" ? "Approved" : "Declined");
                case "delete":
                    await client.DeleteRequestAsync(caller, id, cancellationToken);
                    return RequestResult.Done("Deleted");
                case "available" or "unavailable" or "pending":
                    if (await client.GetRequestAsync(caller, id, cancellationToken) is not { MediaId: { } mediaId } request)
                    {
                        return new RequestResult(StatusCodes.Status404NotFound, "Seerr has no such request.");
                    }

                    var status = action switch { "available" => "available", "pending" => "pending", _ => "unknown" };
                    await client.SetMediaStatusAsync(caller, mediaId, status, request.Is4k, cancellationToken);
                    return RequestResult.Done(action == "available" ? "Marked available" : action == "pending" ? "Marked pending" : "Marked unavailable");
                default:
                    return new RequestResult(StatusCodes.Status422UnprocessableEntity, "Unknown action.");
            }
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            return status == StatusCodes.Status404NotFound
                ? new RequestResult(StatusCodes.Status404NotFound, "Seerr has no such request.")
                : new RequestResult(StatusCodes.Status409Conflict, $"Seerr refused this ({status}).");
        }
    }
}
