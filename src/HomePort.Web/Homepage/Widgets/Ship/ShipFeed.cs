using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ship;

namespace HomePort.Web.Homepage.Widgets.Ship;

/// <summary>How reading SHIP's metrics went.</summary>
internal enum ShipOutcome
{
    Ok,

    /// <summary>SHIP refused the token HomePort sent (401) or the address (403).</summary>
    Refused,

    /// <summary>SHIP refused the request, and HomePort has no token to send: SHIP's allowed networks didn't let it in.</summary>
    TokenMissing,

    /// <summary>404: SHIP serves no <c>/metrics</c>, so its metrics are off (or the URL isn't SHIP's).</summary>
    MetricsOff,

    /// <summary>Something answered, but not with SHIP's metrics (another app, a redirect, a sign-in page).</summary>
    NotShip,

    /// <summary>The token file can't be read, or the token in it (or stored) isn't one SHIP could accept. Nothing was sent.</summary>
    TokenUnusable,

    /// <summary>No answer: connection, TLS, timeout or a 5xx.</summary>
    Unreachable,
}

/// <summary>
/// What SHIP's metrics said, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>). When SHIP refused
/// the metrics request or its metrics are off, <see cref="BrokerReady"/> is what SHIP's open readiness check
/// (<c>/healthz/ready</c>) said about its broker (null when it didn't say).
/// </summary>
internal sealed record ShipReading(
    ShipOutcome Outcome, ShipMetrics? Metrics = null, ShipCount? SignIns = null, ShipCount? PasswordResets = null, bool? BrokerReady = null);

/// <summary>The token to send: from the file named in the settings when there is one, else the stored secret (null for none).</summary>
internal sealed record ShipToken(string? Value, bool FromFile)
{
    /// <summary>A token file that gave nothing usable, or a token SHIP couldn't accept: never sent.</summary>
    public bool Unusable => FromFile ? !ShipClient.IsUsableToken(Value) : Value is not null && !ShipClient.IsUsableToken(Value);
}

/// <summary>Reads SHIP's metrics with the saved settings and token, for the card and the settings page.</summary>
internal static partial class ShipFeed
{
    public const string ClientName = "ship";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and token, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(ShipSettings Settings, ShipToken Token)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var settings = await services.GetRequiredService<SettingsStore>().GetAsync<ShipSettings>(ShipSettings.Section, cancellationToken);
            return (settings, await TokenAsync(services.GetRequiredService<SecretStore>(), settings.TokenFile, cancellationToken));
        }, cancellationToken);

    /// <summary>The request's snapshot of the saved settings and token: what the gate checked is what the card loads with.</summary>
    public static Task<(ShipSettings Settings, ShipToken Token)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>The token for a token file setting (<c>file:/...</c>, read now) or, without one, the stored secret.</summary>
    public static async Task<ShipToken> TokenAsync(SecretStore secrets, string? tokenFile, CancellationToken cancellationToken)
    {
        var file = tokenFile?.Trim() ?? string.Empty;
        return file.Length > 0
            ? new ShipToken(await secrets.ResolveAsync(ShipSettings.TokenSecret, file, cancellationToken), FromFile: true)
            : new ShipToken(await secrets.GetAsync(ShipSettings.TokenSecret, cancellationToken), FromFile: false);
    }

    /// <summary>The reading for the request's snapshot of the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(ShipSettings Settings, ShipReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (services, cancellationToken) = (context.Services, context.Aborted);
        var (settings, token) = await ReadSavedAsync(context);
        // The gate checked the URL already; a change in between counts as not reachable.
        if (settings.Server() is not { } server)
        {
            return (settings, new ShipReading(ShipOutcome.Unreachable));
        }

        if (token.Unusable)
        {
            return (settings, new ShipReading(ShipOutcome.TokenUnusable));
        }

        var clients = services.GetRequiredService<IntegrationClients>();
        var counts = services.GetRequiredService<ShipDailyCounts>();
        var time = services.GetRequiredService<TimeProvider>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ShipFeed));
        var key = Upstream.Key(server, token.Value);
        // A reading's counts say "today", so one cached just before local midnight isn't served after it; the counters keep
        // their own key, so their baseline carries over.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        var reading = await services.GetRequiredService<UpstreamCache<ShipReading>>().GetAsync(
            Upstream.Key(server, token.Value, today.ToString("O", CultureInfo.InvariantCulture)),
            async fetchToken =>
            {
                // The fetch's own deadline, not a viewer's: running out of it on the optional readiness check keeps the outcome.
                var fetched = await FetchAsync(clients, server, token.Value, fetchToken, caller: CancellationToken.None);
                if (fetched.Metrics is not { } metrics)
                {
                    return fetched;
                }

                // Once per fetch, not per viewer: the cache shares this reading.
                var (signIns, resets) = counts.Observe(key, metrics.SignIns, metrics.PasswordResets, time.GetUtcNow(), time.LocalTimeZone);
                return fetched with { SignIns = signIns, PasswordResets = resets };
            },
            exception => Failed(logger, exception),
            result => result.Outcome == ShipOutcome.Ok ? CacheFor : FailureCacheFor,
            cancellationToken);
        return (settings, reading);
    }

    /// <summary>
    /// One uncached call (two when SHIP refuses the metrics request or its metrics are off: then SHIP's open readiness
    /// check, sent without the token, says whether its broker is connected). Throws when SHIP can't be reached or doesn't
    /// answer in time. <paramref name="caller"/> is the person waiting, when there is one: only their leaving stops the
    /// optional readiness check with an exception; running out of time there keeps the metrics outcome.
    /// </summary>
    public static async Task<ShipReading> FetchAsync(
        IntegrationClients clients, IntegrationServer server, string? token, CancellationToken cancellationToken, CancellationToken caller)
    {
        var client = clients.Create<ShipClient>(ClientName, server);
        var answer = await client.GetMetricsAsync(token, cancellationToken);
        return answer switch
        {
            { Metrics: { } metrics } => new ShipReading(ShipOutcome.Ok, metrics),
            { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                new ShipReading(token is null ? ShipOutcome.TokenMissing : ShipOutcome.Refused, BrokerReady: await ReadyAsync(client, cancellationToken, caller)),
            { Status: HttpStatusCode.NotFound } => new ShipReading(ShipOutcome.MetricsOff, BrokerReady: await ReadyAsync(client, cancellationToken, caller)),
            { Status: >= HttpStatusCode.InternalServerError } => new ShipReading(ShipOutcome.Unreachable),
            _ => new ShipReading(ShipOutcome.NotShip),
        };
    }

    /// <summary>The readiness check's answer, or null when it gave none: it's only a hint next to the card's message.</summary>
    private static async Task<bool?> ReadyAsync(ShipClient client, CancellationToken cancellationToken, CancellationToken caller)
    {
        try
        {
            return await client.GetBrokerReadyAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || (exception is OperationCanceledException && !caller.IsCancellationRequested))
        {
            return null;
        }
    }

    private static ShipReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new ShipReading(ShipOutcome.Unreachable);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SHIP's metrics couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
