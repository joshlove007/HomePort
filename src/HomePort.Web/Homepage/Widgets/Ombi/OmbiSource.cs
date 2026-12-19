using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ombi;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Ombi;

/// <summary>
/// Ombi as the request widget talks to it for one request: the client, the API key and the settings, plus the caller's
/// Ombi account once it was looked up.
/// </summary>
internal sealed record OmbiConnection(OmbiClient Client, string ApiKey, OmbiSettings Settings)
{
    internal Dictionary<RequestCaller, Task<OmbiUser?>> Accounts { get; } = [];
}

/// <summary>The Ombi request widget's work, for the card, its buttons and the compat routes.</summary>
internal static class OmbiSource
{
    public const string ClientName = "ombi";

    /// <summary>Ombi lists every request in one answer, so this is larger than most widgets need.</summary>
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    public const string Unlinked = "Your HomePort account isn't linked to an Ombi account with the same user name, so your requests can't be shown here.";

    public const string CantRequest = "Your HomePort account isn't linked to an Ombi account with the same user name, so you can't request from here.";

    /// <summary>The saved settings and API key, read as one snapshot that has ended when this returns.</summary>
    public static Task<(OmbiSettings Settings, string? ApiKey)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<OmbiSettings>(OmbiSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(OmbiSettings.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of <see cref="ReadSavedAsync(IServiceProvider, CancellationToken)"/>
    /// (<see cref="HomepageWidgetContext.SnapshotAsync"/>): read in the gate's own snapshot (by the setup check and the
    /// request rule), so the card and the routes talk to Ombi with exactly the settings and key the gate authorized.
    /// </summary>
    public static Task<(OmbiSettings Settings, string? ApiKey)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    public static async Task<OmbiConnection> OpenAsync(HomepageWidgetContext context)
    {
        var (settings, apiKey) = await ReadSavedAsync(context);
        return Connect(context.Services, settings, apiKey);
    }

    /// <summary>The client for <paramref name="settings"/>; throws <see cref="HttpRequestException"/> when the URL or the key is missing.</summary>
    public static OmbiConnection Connect(IServiceProvider services, OmbiSettings settings, string? apiKey)
    {
        if (settings.Server() is not { } server || string.IsNullOrEmpty(apiKey))
        {
            throw new HttpRequestException("Ombi's URL or API key isn't set.");
        }

        var http = services.GetRequiredService<IntegrationClients>().CreateHttpClient(ClientName, server);
        http.MaxResponseContentBufferSize = MaxResponseBytes;
        return new OmbiConnection(new OmbiClient(http), apiKey, settings);
    }

    public static RequestOptions Options(OmbiSettings settings) => new(
        settings.RequestGroupId, settings.LimitUser, settings.Limit, settings.TvDefault, settings.DefaultFilterAvailable, settings.DefaultFilterUnavailable,
        settings.DefaultFilterApproved, settings.DefaultFilterUnapproved, settings.DefaultFilterDenied);

    /// <summary>
    /// The requests <paramref name="who"/> may see, newest first (<paramref name="mediaType"/> <c>movie</c>, <c>tv</c> or
    /// <c>all</c>): everyone's, or only their own when the list is limited to people's own and they aren't a Co-Admin.
    /// <c>Unlinked</c> is true (and the list empty) when their own account can't be found.
    /// </summary>
    public static async Task<(IReadOnlyList<OmbiRequest> Requests, int Total, bool Unlinked)> ListAsync(
        OmbiConnection connection, RequestCaller who, string mediaType, int take, int skip, CancellationToken cancellationToken)
    {
        OmbiUser? own = null;
        if (connection.Settings.LimitUser && !who.IsManager)
        {
            own = await AccountAsync(connection, who, cancellationToken);
            if (own is null)
            {
                return ([], 0, true);
            }
        }

        var all = new List<OmbiRequest>();
        foreach (var type in mediaType == "all" ? new[] { "movie", "tv" } : [mediaType])
        {
            all.AddRange(await connection.Client.GetRequestsAsync(connection.ApiKey, type, cancellationToken));
        }

        var visible = all
            .Where(r => own is null || string.Equals(r.RequestedBy?.UserName, own.UserName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Requested ?? DateTime.MinValue)
            .ThenByDescending(r => r.Id)
            .ToList();
        return (visible.Skip(skip).Take(take).ToList(), visible.Count, false);
    }

    /// <summary>
    /// The caller's Ombi account, matched by the user name HomePort vouches for against Ombi's user name (which only an
    /// Ombi admin or the media server sets). Never by email: Ombi lets every account change its own address. Null when
    /// there's no single match. Ombi sends its whole account list in one answer (it has no pages); one too big for the
    /// response limit fails the call instead of being read in part. Asked once per connection.
    /// </summary>
    public static Task<OmbiUser?> AccountAsync(OmbiConnection connection, RequestCaller who, CancellationToken cancellationToken)
    {
        if (who.Username is null)
        {
            return Task.FromResult<OmbiUser?>(null);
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

    private static async Task<OmbiUser?> LookUpAccountAsync(OmbiConnection connection, RequestCaller who, CancellationToken cancellationToken)
    {
        var users = await connection.Client.GetUsersAsync(connection.ApiKey, cancellationToken);
        var match = who.Match(users.Select(u => new RequestAccount(u.UserName, null, [u.UserName])));
        return match is null ? null : users.First(u => u.UserName == match.Key);
    }

    /// <summary>Whether the caller may request here: the request group, and their own Ombi account or the Co-Admin fallback.</summary>
    public static async Task<bool> CanRequestAsync(OmbiConnection connection, RequestCaller who, CancellationToken cancellationToken) =>
        GroupLevels.Allows(who.GroupId, connection.Settings.RequestGroupId) &&
        (who.IsManager || await AccountAsync(connection, who, cancellationToken) is not null);

    internal static RequestRow Row(OmbiRequest request, bool alias, bool mine)
    {
        var state = request.Denied ? RequestState.Declined : request.Approved || request.Available ? RequestState.Approved : RequestState.Pending;
        var status = state switch
        {
            RequestState.Declined => "Declined",
            _ when request.Available => "Available",
            RequestState.Approved => "Approved",
            _ => "Pending approval",
        };
        var requestedBy = request.RequestedBy?.DisplayName(alias);
        return new RequestRow(request.Id, request.Type, request.Title, request.Year, state, request.Available, status, requestedBy, request.Requested, false, mine);
    }

    /// <summary>
    /// Requests a movie (TMDB id) or series (TVDB id, seasons as <c>ombiTvDefault</c> says) as the caller's own Ombi
    /// account, so Ombi applies that account's roles and limits. Co-Admins and Admins without an account request as the
    /// API key (Ombi's admin); anyone else without one can't.
    /// </summary>
    public static async Task<RequestResult> CreateAsync(OmbiConnection connection, RequestCaller who, string type, int id, CancellationToken cancellationToken)
    {
        var account = await AccountAsync(connection, who, cancellationToken);
        if (account is null && !who.IsManager)
        {
            return new RequestResult(StatusCodes.Status403Forbidden, CantRequest);
        }

        return await RunAsync(() => connection.Client.RequestAsync(
            connection.ApiKey, account?.UserName, type, id, Options(connection.Settings).Seasons, cancellationToken), "Requested");
    }

    /// <summary><c>approve</c>, <c>deny</c>, <c>available</c>, <c>unavailable</c> or <c>delete</c> for a request (a series' child request).</summary>
    public static Task<RequestResult> ManageAsync(OmbiConnection connection, string type, string action, int id, CancellationToken cancellationToken) => action switch
    {
        "delete" => RunAsync(() => connection.Client.DeleteAsync(connection.ApiKey, type, id, cancellationToken), "Deleted"),
        "approve" or "deny" or "available" or "unavailable" => RunAsync(() => connection.Client.SetStatusAsync(connection.ApiKey, type, action, id, cancellationToken), action switch
        {
            "approve" => "Approved",
            "deny" => "Declined",
            "available" => "Marked available",
            _ => "Marked unavailable",
        }),
        _ => Task.FromResult(new RequestResult(StatusCodes.Status422UnprocessableEntity, "Unknown action.")),
    };

    private static async Task<RequestResult> RunAsync(Func<Task<OmbiOutcome>> call, string done)
    {
        try
        {
            var outcome = await call();
            return outcome.Ok ? RequestResult.Done(done) : new RequestResult(StatusCodes.Status409Conflict, outcome.Message ?? "Ombi refused this.");
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            return status == StatusCodes.Status404NotFound
                ? new RequestResult(StatusCodes.Status404NotFound, "Ombi has no such request.")
                : new RequestResult(StatusCodes.Status409Conflict, $"Ombi refused this ({status}).");
        }
    }
}
