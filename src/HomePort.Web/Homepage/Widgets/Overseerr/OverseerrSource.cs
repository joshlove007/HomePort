using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Homepage.Widgets.Requests;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>Seerr as the request widget talks to it: the client, the API key and the widget's options.</summary>
internal sealed record OverseerrConnection(SeerrClient Client, SeerrCaller Caller, OverseerrSettings Options, string Address);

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

    /// <summary>The most Seerr accounts read to find a caller's own.</summary>
    public const int MaxUsers = 1000;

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

    public static async Task<OverseerrConnection> OpenAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var (sso, apiKey, options) = await ReadSavedAsync(services, cancellationToken);
        return Connect(services, sso, apiKey, options);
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

        var page = await connection.Client.GetRequestsAsync(connection.Caller, take, skip, mediaType, own, cancellationToken);
        // An older Seerr ignores filters it doesn't know, so they're applied here as well.
        var requests = page.Requests
            .Where(r => (mediaType == "all" || r.MediaType == mediaType) && (own is null || r.RequestedBy?.Id == own))
            .Take(take)
            .ToList();
        return (requests, own is null ? page.Total : requests.Count, false);
    }

    /// <summary>
    /// The caller's Seerr account id, matched by the names HomePort vouches for against what the account can't set
    /// itself: a Plex account's email, and the Plex or Jellyfin user name Seerr signs it in with (never Seerr's own
    /// <c>username</c>). Null when there's no single match.
    /// </summary>
    public static async Task<int?> AccountAsync(OverseerrConnection connection, RequestCaller who, CancellationToken cancellationToken)
    {
        if (who.Username is null && who.Email is null)
        {
            return null;
        }

        var users = await connection.Client.GetUsersAsync(connection.Caller, MaxUsers, cancellationToken);
        var accounts = users.Select(u => new RequestAccount(u.Id.ToString(CultureInfo.InvariantCulture), u.VerifiedEmail, u.Names));
        return who.Match(accounts) is { } match ? int.Parse(match.Key, CultureInfo.InvariantCulture) : null;
    }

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
        var requestedBy = request.RequestedBy is { } user ? user.DisplayName ?? (user.Names.Count > 0 ? user.Names[0] : null) : null;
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

            var is4k = connection.Options.Prefer4k && await connection.Client.Has4kServerAsync(connection.Caller, type, cancellationToken);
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
