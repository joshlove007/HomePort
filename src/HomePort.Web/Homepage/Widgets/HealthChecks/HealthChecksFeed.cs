using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.HealthChecks;

namespace HomePort.Web.Homepage.Widgets.HealthChecks;

/// <summary>The checks of every configured project, shared by every viewer for a few seconds (<see cref="UpstreamCache{T}"/>).</summary>
internal sealed record HealthChecksReading(UpstreamOutcome Outcome, IReadOnlyList<HealthCheck> Checks);

/// <summary>One configured project: where its checks endpoint is and its API key.</summary>
internal sealed record HealthChecksInstance(IntegrationServer Server, string ApiKey);

/// <summary>Reads the checks with the saved settings and API keys, for the card, the compat routes and the settings page.</summary>
internal static partial class HealthChecksFeed
{
    public const string ClientName = "healthchecks";

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromSeconds(15);

    /// <summary>The saved settings and API key(s), read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(HealthChecksSettings Settings, string? ApiKeys)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<HealthChecksSettings>(HealthChecksSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(HealthChecksSettings.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and API key(s) (<see cref="HomepageWidgetContext.SnapshotAsync"/>):
    /// what the gate checked is what the card and the compat route load with.
    /// </summary>
    public static Task<(HealthChecksSettings Settings, string? ApiKeys)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check: the URL(s), then one API key per URL. Null when it's set up.</summary>
    public static string? MissingSetting(HealthChecksSettings settings, string? apiKeys) =>
        settings.Servers() is null ? "healthChecksURL"
        : Instances(settings, apiKeys) is null ? "healthChecksToken"
        : null;

    /// <summary>Each URL with its key (the n-th key belongs to the n-th URL); null when a URL is unusable or a key is missing.</summary>
    public static IReadOnlyList<HealthChecksInstance>? Instances(HealthChecksSettings settings, string? apiKeys)
    {
        var keys = HealthChecksSettings.SplitList(apiKeys).ToList();
        return settings.Servers() is { } servers && keys.Count >= servers.Count
            ? [.. servers.Select((server, i) => new HealthChecksInstance(server, keys[i]))]
            : null;
    }

    /// <summary>The checks for the saved settings, from the shared cache or one fetch for everyone.</summary>
    public static async Task<(HealthChecksSettings Settings, HealthChecksReading Reading)> LoadSavedAsync(HomepageWidgetContext context)
    {
        var (services, cancellationToken) = (context.Services, context.Aborted);
        var (settings, apiKeys) = await ReadSavedAsync(context);
        // The gate checked these already; a change in between counts as not reachable.
        if (Instances(settings, apiKeys) is not { } instances)
        {
            return (settings, new HealthChecksReading(UpstreamOutcome.Unreachable, []));
        }

        var tags = settings.TagList();
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HealthChecksFeed));
        var key = string.Join("||", instances.Select(i => Upstream.Key(i.Server, i.ApiKey))) + "||" + string.Join(' ', tags);
        var reading = await services.GetRequiredService<UpstreamCache<HealthChecksReading>>().GetAsync(
            key,
            token => FetchAsync(clients, instances, tags, token),
            exception => Failed(logger, exception),
            result => result.Outcome == UpstreamOutcome.Ok ? CacheFor : FailureCacheFor,
            cancellationToken);
        return (settings, reading);
    }

    /// <summary>
    /// One uncached call per project, at the same time. Any project failing fails the reading (the first failure's kind),
    /// so the card never quietly shows part of the checks. Throws when a project can't be reached or doesn't answer in time.
    /// </summary>
    public static async Task<HealthChecksReading> FetchAsync(
        IntegrationClients clients, IReadOnlyList<HealthChecksInstance> instances, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        var answers = await Task.WhenAll(instances.Select(instance =>
            clients.Create<HealthChecksClient>(ClientName, instance.Server).GetChecksAsync(instance.ApiKey, tags, cancellationToken)));
        if (answers.FirstOrDefault(answer => answer.Checks is null) is { } failed)
        {
            return new HealthChecksReading(Upstream.Failure(failed.Status), []);
        }

        return new HealthChecksReading(UpstreamOutcome.Ok, [.. answers.SelectMany(answer => answer.Checks!).Take(HealthChecksClient.MaxChecks)]);
    }

    private static HealthChecksReading Failed(ILogger logger, Exception exception)
    {
        // The exception text can carry the URL; the type says enough.
        LogFailed(logger, exception.GetType().Name);
        return new HealthChecksReading(Upstream.OutcomeOf(exception), []);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Healthchecks couldn't be read ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
