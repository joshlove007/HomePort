using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>Why SHIP's people and groups couldn't be read. None of these ever means that somebody was removed.</summary>
internal enum ShipFeedFailure
{
    /// <summary>No answer, or SHIP can't read its directory right now.</summary>
    Unreachable,

    /// <summary>Too many reads; try again after <see cref="ShipFeedException.RetryAfter"/>.</summary>
    Busy,

    /// <summary>The client ID or secret is wrong.</summary>
    ClientRefused,

    /// <summary>SHIP doesn't share its people with this app, or has no sign-in provider or feed.</summary>
    NotShared,

    /// <summary>A group in SHIP's settings for HomePort was renamed or deleted, or two share its name. SHIP shares nothing until that's fixed.</summary>
    GroupUnresolved,

    /// <summary>What was being read changed under way. Start again from a new snapshot.</summary>
    Resync,

    /// <summary>A SHIP from before it refused to answer when it can't find a group: it leaves people out without a word.</summary>
    TooOld,

    /// <summary>The answer breaks the contract.</summary>
    BadAnswer,

    /// <summary>SHIP's answer was fine, but HomePort couldn't save it.</summary>
    NotStored,
}

/// <summary>
/// The message says what to fix, and shows on the page and in the audit log. It never holds the secret or a token. Of
/// what SHIP wrote, only the name and id of the person or group it's about (<see cref="ShipSnapshotBuilder.Label"/>).
/// </summary>
internal sealed class ShipFeedException(ShipFeedFailure failure, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    /// <summary>For an answer that can't be used: only what's wrong with it, without the advice around it.</summary>
    public string? Why { get; init; }

    /// <summary>SHIP itself answered <c>invalid_client</c>. <see cref="ShipFeedFailure.ClientRefused"/> alone can also be a proxy's 401, or that there's no secret.</summary>
    public bool SaidInvalidClient { get; init; }

    public ShipFeedFailure Failure => failure;

    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>Where the feed is and how HomePort signs in to it: the client HomePort already uses for SHIP sign-in.</summary>
internal sealed record ShipFeedTarget(string Issuer, string ClientId, string Secret)
{
    /// <summary>The sign-in provider SHIP is set up as.</summary>
    public string ProviderId { get; init; } = OidcPresets.Ship;

    /// <summary>Which connection of that provider this is (<see cref="OidcConnection.IdOf"/>). What was read from it only counts while it has that one.</summary>
    public string Connection { get; init; } = OidcConnection.IdOf(new());

    /// <summary>Which secret from Connect SHIP it is, if it is one (<see cref="Connect.ConnectedSecrets.FindAsync"/>).</summary>
    public DateTime? Connected { get; init; }

    /// <summary>Whether SHIP is still read from here, as saved now. Asked inside the write that saves what was read.</summary>
    public async Task<bool> IsStillAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var store = new SettingsStore(db, TimeProvider.System);
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        return ShipSignIn.Find(config, await ShipSignIn.AddressesAsync(db, store, cancellationToken))?.Id == ProviderId &&
            OidcConnection.IdOf(config.GetProvider(ProviderId)) == Connection;
    }

    public override string ToString() => $"ShipFeedTarget {{ {Issuer} }}";

    /// <summary>The target from the saved SHIP sign-in, or what's still missing. Read together, so a secret never goes with another address.</summary>
    /// <param name="ship">SHIP's address when the caller knows it: a provider there counts as SHIP's although no saved SHIP address names it.</param>
    public static Task<(ShipFeedTarget? Target, string? Missing)> FindAsync(IServiceProvider services, CancellationToken cancellationToken, string? ship = null) =>
        Homepage.SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), () => ReadAsync(services, ship, cancellationToken), cancellationToken);

    private static async Task<(ShipFeedTarget? Target, string? Missing)> ReadAsync(IServiceProvider services, string? ship, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        var addresses = await ShipSignIn.AddressesAsync(services.GetRequiredService<HomePortDb>(), store, cancellationToken);
        if (ShipSignIn.Find(config, ship is null ? addresses : [.. addresses, ship]) is not { } preset)
        {
            return (null, "Set up SHIP sign-in first. HomePort reads people and groups with the same client ID and secret.");
        }

        var provider = config.GetProvider(preset.Id);
        if (ShipSignIn.Origin(preset.DiscoveryUrlFor(provider)) is not { } issuer || !OidcHttp.IsSecureUrl(issuer))
        {
            return (null, $"SHIP needs an https address {OidcHttp.HttpsOnly}.");
        }

        var file = string.IsNullOrWhiteSpace(provider.ClientSecretFile) ? null : provider.ClientSecretFile.Trim();
        var secret = provider.IsPublicClient ? null : await services.GetRequiredService<SecretStore>().ResolveAsync(OidcProviderSettings.SecretName(preset.Id), file, cancellationToken);
        var connected = await Connect.ConnectedSecrets.FindAsync(services.GetRequiredService<HomePortDb>(), preset.Id, provider, cancellationToken);
        return string.IsNullOrEmpty(secret)
            ? (null, connected is null
                ? "SHIP sign-in has no client secret. Make one for HomePort in SHIP and save it with the SHIP sign-in settings."
                : "HomePort can't read its stored secret for SHIP. " + OidcErrors.ConnectAgain)
            : (new ShipFeedTarget(issuer, provider.ClientId.Trim(), secret) { ProviderId = preset.Id, Connection = OidcConnection.IdOf(provider), Connected = connected }, null);
    }
}

/// <summary>
/// Reads SHIP's directory feed: a token with HomePort's own client (<c>client_credentials</c>), then every page of a
/// snapshot. The secret and the token only ever go to SHIP's own address, and redirects aren't followed.
/// </summary>
internal sealed partial class ShipFeed(HttpClient http, Connect.ConnectedSecrets connected, ILogger<ShipFeed> logger)
{
    public const string Scope = "ship.directory.read";

    /// <summary>The largest answer HomePort reads for one page.</summary>
    public const int MaxPageBytes = 5 * 1024 * 1024;

    private const int PageSize = 500;

    // How much of one item that's too large is read, to say which one it is.
    private const int LabelBytes = 64 * 1024;

    // An empty page is allowed, an endless row of them isn't.
    private const int MaxEmptyPages = 100;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    // A snapshot that changed while it was read is read again, but not forever.
    private const int MaxAttempts = 3;

    // For all pages together, so a slow SHIP can't keep a read going forever.
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMinutes(2);

    public static void Add(IServiceCollection services) =>
        services.AddHttpClient<ShipFeed>(client =>
        {
            client.Timeout = RequestTimeout;
            client.MaxResponseContentBufferSize = MaxPageBytes;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

    /// <summary>Everyone and every group, complete and checked, or a <see cref="ShipFeedException"/>.</summary>
    public Task<ShipSnapshot> ReadSnapshotAsync(ShipFeedTarget target, CancellationToken cancellationToken) =>
        ReadAsync(target, async (token, limit) =>
        {
            var snapshot = await SettledAsync(target, token, limit);
            LogRead(logger, snapshot.People.Count, snapshot.Groups.Count);
            return snapshot;
        }, cancellationToken);

    /// <summary>
    /// What changed since <paramref name="cursor"/>, complete and checked. <see cref="ShipFeedFailure.Resync"/> when SHIP
    /// can't go on from it: only a snapshot helps then.
    /// </summary>
    public Task<ShipChanges> ReadChangesAsync(ShipFeedTarget target, string cursor, CancellationToken cancellationToken) =>
        ReadAsync(target, (token, limit) => ChangesAsync(target, token, cursor, limit), cancellationToken);

    private async Task<T> ReadAsync<T>(ShipFeedTarget target, Func<string, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        if (!OidcHttp.IsSecureUrl(target.Issuer))
        {
            throw new ShipFeedException(ShipFeedFailure.NotShared, $"SHIP needs an https address {OidcHttp.HttpsOnly}.");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReadTimeout);
        try
        {
            var token = await TokenAsync(target, limit.Token);
            await connected.WorkedAsync(target.ProviderId, target.Connected);
            return await read(token, limit.Token);
        }
        catch (ShipFeedException exception)
        {
            LogFailed(logger, exception.Failure);
            if (exception.SaidInvalidClient)
            {
                await connected.RefusedAsync(target.ProviderId, target.Connected);
            }

            throw;
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            LogFailed(logger, ShipFeedFailure.BadAnswer);
            throw ShipSnapshotBuilder.Bad("a page is too large");
        }
        catch (InvalidOperationException)
        {
            // Text with half a character in it (a lone surrogate), in any field of any answer.
            LogFailed(logger, ShipFeedFailure.BadAnswer);
            throw ShipSnapshotBuilder.Bad("it has text that can't be read");
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogUnreachable(logger, exception);
            throw new ShipFeedException(ShipFeedFailure.Unreachable, "SHIP can't be reached. Check that it's running and that HomePort's server can open its address.");
        }
    }

    private async Task<string> TokenAsync(ShipFeedTarget target, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = Scope,
            ["client_id"] = target.ClientId,
            ["client_secret"] = target.Secret,
        });
        using var response = await http.PostAsync(new Uri(target.Issuer + "/oidc/token"), content, cancellationToken);
        var body = await JsonAsync(response, cancellationToken);
        var error = OidcHttp.StringOf(body, "error");
        ThrowIfTrouble(response, error);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ShipFeedException(ShipFeedFailure.NotShared, "SHIP's sign-in provider is off. In SHIP, open Settings, Apps (sign in with SHIP) and turn it on.");
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized || error == "invalid_client")
        {
            throw new ShipFeedException(ShipFeedFailure.ClientRefused, "SHIP refused HomePort's client ID or secret. Make a new secret for HomePort in SHIP and save it with the SHIP sign-in settings.")
            {
                SaidInvalidClient = OidcHttp.IsClientRefusal(response.StatusCode, error),
            };
        }

        if (error is "unauthorized_client" or "invalid_scope" or "unsupported_grant_type")
        {
            throw NotShared();
        }

        // The token goes in a header, so it has to look like one.
        return response.IsSuccessStatusCode && OidcHttp.StringOf(body, "access_token") is { Length: > 0 and <= 8192 } token && token.All(c => c is > ' ' and < '\x7f')
            ? token
            : throw ShipSnapshotBuilder.Bad("it gave no access token");
    }

    private async Task<ShipSnapshot> SettledAsync(ShipFeedTarget target, string token, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var pages = await PagesAsync(target, token, cancellationToken);
                // On the last attempt Build decides: only a group missing inside another is let through, and that freezes its level.
                if (pages.Settled || attempt == MaxAttempts)
                {
                    return pages.Build();
                }
            }
            catch (ShipFeedException exception) when (exception.Failure == ShipFeedFailure.Resync && attempt < MaxAttempts)
            {
                // 410: SHIP's settings for HomePort changed, or it restarted. Only a new snapshot helps, whatever the reason.
            }
        }
    }

    private async Task<ShipSnapshotBuilder> PagesAsync(ShipFeedTarget target, string token, CancellationToken cancellationToken)
    {
        var builder = new ShipSnapshotBuilder();
        string? next = null;
        var (size, empty) = (PageSize, 0);
        do
        {
            // The same page token goes with any size.
            var from = next is null ? null : $"&page={Uri.EscapeDataString(next)}";
            JsonElement page;
            int bytes;
            try
            {
                (page, bytes) = await PageAsync(target, token, $"snapshot?limit={size}{from}", cancellationToken);
            }
            catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                // Many big groups together. Fewer at a time, down to one.
                if (size == 1)
                {
                    throw await TooLargeAsync(target, token, $"snapshot?limit=1{from}", cancellationToken);
                }

                size /= 2;
                continue;
            }

            next = builder.Add(page);
            if (page.GetProperty("items").GetArrayLength() == 0 && ++empty > MaxEmptyPages)
            {
                throw ShipSnapshotBuilder.Bad("it has too many empty pages");
            }

            // Past the big ones, larger pages again: SHIP only answers so many reads a minute.
            size = bytes < MaxPageBytes / 4 ? Math.Min(size * 2, PageSize) : size;
        }
        while (next is not null || !builder.Started);

        return builder;
    }

    // One person or group that doesn't fit on a page of its own. Its name comes long before its members end.
    private async Task<ShipFeedException> TooLargeAsync(ShipFeedTarget target, string token, string call, CancellationToken cancellationToken)
    {
        using var request = Request(target, token, call);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var start = new byte[LabelBytes];
        var read = await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancellationToken);
        return new ShipFeedException(ShipFeedFailure.BadAnswer,
            $"SHIP's answer can't be used: {ShipSnapshotBuilder.LabelOfFirst(start.AsSpan(0, read)) ?? "one person or group"} is too large for HomePort to read. If it's a group, give it fewer members in SHIP, " +
            "or leave it out of the groups HomePort may see. Until then nobody's access changes.");
    }

    private async Task<ShipChanges> ChangesAsync(ShipFeedTarget target, string token, string cursor, CancellationToken cancellationToken)
    {
        // The last word on each person or group counts.
        var items = new Dictionary<Guid, ShipItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { cursor };
        for (var pages = 1; ; pages++)
        {
            var (body, _) = await PageAsync(target, token, $"changes?limit={PageSize}&cursor={Uri.EscapeDataString(cursor)}", cancellationToken);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array ||
                !body.TryGetProperty("more", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw ShipSnapshotBuilder.Bad("its changes have no list of items");
            }

            cursor = ShipSnapshotBuilder.Token(body, "cursor") ?? throw ShipSnapshotBuilder.Bad("its changes have no cursor");
            foreach (var json in list.EnumerateArray())
            {
                var item = ShipSnapshotBuilder.Read(json);
                items[item.Id] = item;
            }

            if (more.ValueKind == JsonValueKind.False)
            {
                return new ShipChanges(items.Values, cursor);
            }

            if (!seen.Add(cursor) || pages > ShipSnapshotBuilder.MaxItems / PageSize * 4 || items.Count > ShipSnapshotBuilder.MaxItems)
            {
                throw ShipSnapshotBuilder.Bad("its changes never end");
            }
        }
    }

    private static HttpRequestMessage Request(ShipFeedTarget target, string token, string call) =>
        new(HttpMethod.Get, new Uri(target.Issuer + "/api/directory/v1/" + call)) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };

    private async Task<(JsonElement Page, int Bytes)> PageAsync(ShipFeedTarget target, string token, string call, CancellationToken cancellationToken)
    {
        using var request = Request(target, token, call);
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await JsonAsync(response, cancellationToken);
        ThrowIfTrouble(response, OidcHttp.StringOf(body, "error"));
        return response.StatusCode switch
        {
            // Buffered already, so this only looks at how much there was.
            HttpStatusCode.OK => (body, (await response.Content.ReadAsByteArrayAsync(cancellationToken)).Length),
            HttpStatusCode.Gone => throw new ShipFeedException(ShipFeedFailure.Resync, ShipSnapshotBuilder.KeepsChanging),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw NotShared(),
            HttpStatusCode.NotFound => throw new ShipFeedException(ShipFeedFailure.NotShared, $"SHIP has no directory feed for HomePort. Update SHIP if it's an older one, then {TurnOn}."),
            // A cursor SHIP can't read at all: start again, as with 410.
            HttpStatusCode.BadRequest when call.StartsWith("changes", StringComparison.Ordinal) => throw new ShipFeedException(ShipFeedFailure.Resync, ShipSnapshotBuilder.KeepsChanging),
            _ => throw ShipSnapshotBuilder.Bad($"it answered {(int)response.StatusCode}"),
        };
    }

    // What's the same for the token and the feed: SHIP having trouble, and an address that isn't SHIP's own.
    private static void ThrowIfTrouble(HttpResponseMessage response, string? error)
    {
        var status = (int)response.StatusCode;
        if (status == 429)
        {
            var retry = response.Headers.RetryAfter?.Delta;
            throw new ShipFeedException(ShipFeedFailure.Busy, "SHIP got too many requests. Try again in a minute.", retry);
        }

        if (error == "group_unresolved")
        {
            throw new ShipFeedException(ShipFeedFailure.GroupUnresolved,
                "SHIP can't find one of the groups in its settings for HomePort, or two groups share its name. In SHIP, open Settings, Apps (sign in with SHIP) and correct the group names for the HomePort app. SHIP's broker log says which group. Nobody loses access because of this.");
        }

        if (status >= 500 || error == "temporarily_unavailable")
        {
            throw new ShipFeedException(ShipFeedFailure.Unreachable,
                "SHIP can't read its people and groups right now. Try again in a minute. If it keeps happening, check SHIP's own status page.",
                response.Headers.RetryAfter?.Delta);
        }

        if (status is >= 300 and < 400)
        {
            throw new ShipFeedException(ShipFeedFailure.NotShared, "SHIP's address sends HomePort somewhere else. Use the address SHIP itself uses in the SHIP sign-in settings.");
        }
    }

    private static ShipFeedException NotShared() =>
        new(ShipFeedFailure.NotShared, $"SHIP doesn't share its people and groups with HomePort yet. To allow it, {TurnOn}.");

    private const string TurnOn = "open Settings, Apps (sign in with SHIP) in SHIP and turn on \"Directory feed (read-only)\" for the HomePort app";

    // A page that isn't JSON (a proxy's error page) reads as nothing, and the status then decides.
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    [LoggerMessage(EventId = 780, Level = LogLevel.Information, Message = "SHIP directory: read {People} people and {Groups} groups")]
    private static partial void LogRead(ILogger logger, int people, int groups);

    [LoggerMessage(EventId = 781, Level = LogLevel.Warning, Message = "SHIP directory: the read failed ({Failure})")]
    private static partial void LogFailed(ILogger logger, ShipFeedFailure failure);

    [LoggerMessage(EventId = 782, Level = LogLevel.Warning, Message = "SHIP directory: SHIP couldn't be reached")]
    private static partial void LogUnreachable(ILogger logger, Exception exception);
}
