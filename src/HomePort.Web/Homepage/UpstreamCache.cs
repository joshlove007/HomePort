using System.Net;
using System.Security.Cryptography;
using System.Text;
using HomePort.Integrations;
using HomePort.Web.Admin;

namespace HomePort.Web.Homepage;

/// <summary>How a widget's call to its app went.</summary>
internal enum UpstreamOutcome
{
    Ok,

    /// <summary>The app refused the credentials (401 or 403).</summary>
    Refused,

    /// <summary>The app answered, but not with a readable 2xx answer.</summary>
    BadAnswer,

    /// <summary>No answer at all (connection, TLS, timeout).</summary>
    Unreachable,
}

/// <summary>Helpers the monitoring widgets share around <see cref="UpstreamCache{T}"/>.</summary>
internal static class Upstream
{
    /// <summary>
    /// The settings a reading depends on, as one key. A credential only goes in as a hash, so a changed API key is a new
    /// reading but the key itself is never kept in memory twice.
    /// </summary>
    public static string Key(IntegrationServer server, string? credential = null, params string[] more) =>
        string.Join('|', [server.BaseUri.AbsoluteUri, server.DisableCertCheck ? "1" : "0", server.UseCustomCertificate ? "1" : "0",
            credential is null ? "-" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential))), .. more]);

    /// <summary>A failed answer: <see cref="UpstreamOutcome.Refused"/> for 401 and 403, else <see cref="UpstreamOutcome.BadAnswer"/>.</summary>
    public static UpstreamOutcome Failure(HttpStatusCode status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? UpstreamOutcome.Refused : UpstreamOutcome.BadAnswer;

    /// <summary>
    /// What an exception from a fetch means: an answer that couldn't be read is <see cref="UpstreamOutcome.BadAnswer"/>,
    /// anything else (connection, TLS, timeout) <see cref="UpstreamOutcome.Unreachable"/>.
    /// </summary>
    public static UpstreamOutcome OutcomeOf(Exception exception) =>
        exception is HttpRequestException or IOException or OperationCanceledException ? UpstreamOutcome.Unreachable : UpstreamOutcome.BadAnswer;

    /// <summary>A settings page's refresh interval: 0 (load once) or between the homepage's limits; null when it's fine.</summary>
    public static AdminError? CheckRefresh(int refreshMs) =>
        refreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= HomepageRules.MaxRefreshSeconds * 1000)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");

    /// <summary>Whether two configured URLs reach the same address the way the widgets' clients read them; unusable ones must match exactly.</summary>
    public static bool SameAddress(string? before, string? after) =>
        IntegrationServer.TryNormalize(before, out var old) && IntegrationServer.TryNormalize(after, out var next)
            ? string.Equals(old.AbsoluteUri, next.AbsoluteUri, StringComparison.Ordinal)
            : string.Equals((before ?? string.Empty).Trim(), (after ?? string.Empty).Trim(), StringComparison.Ordinal);
}

/// <summary>
/// One shared reading of an app for every viewer of a widget (its card and its compat routes). A reading is kept for
/// as long as the widget says (failures included, so a broken app isn't asked again by every viewer), and only one
/// fetch runs at a time, so however many people (or other sites' pages) ask, the app sees one call per interval. The
/// fetch belongs to no viewer: it runs with its own <see cref="FetchTimeout"/>, so whoever started it leaving doesn't
/// cancel it for the others, and each viewer stops waiting on their own. There is one entry, keyed by the settings it
/// was read with: a key only ever comes from the admin's settings, never from a request.
/// </summary>
internal sealed class UpstreamCache<T>(TimeProvider time) : IDisposable
    where T : class
{
    private readonly SemaphoreSlim _fetch = new(1, 1);
    private readonly Lock _lock = new();
    private (string Key, DateTimeOffset Until, T Value)? _cached;

    /// <summary>How long one shared fetch may take, the body included, before it counts as failed.</summary>
    internal TimeSpan FetchTimeout { get; set; } = IntegrationHttp.DefaultTimeout;

    /// <summary>
    /// The reading for <paramref name="key"/>: cached, or fetched now. Whatever <paramref name="fetch"/> throws
    /// (unreachable, timed out, an answer that couldn't be read) becomes <paramref name="failed"/>'s reading, which is
    /// cached like any other for <paramref name="keepFor"/>.
    /// </summary>
    public async Task<T> GetAsync(
        string key, Func<CancellationToken, Task<T>> fetch, Func<Exception, T> failed, Func<T, TimeSpan> keepFor, CancellationToken cancellationToken)
    {
        if (Cached(key) is { } hit)
        {
            return hit;
        }

        await _fetch.WaitAsync(cancellationToken);
        if (Cached(key) is { } fresh)
        {
            _fetch.Release();
            return fresh;
        }

        // FetchAndKeepAsync releases _fetch when the fetch ends, not when this caller stops waiting, so there's still
        // only one fetch at a time.
        return await FetchAndKeepAsync(key, fetch, failed, keepFor).WaitAsync(cancellationToken);
    }

    public void Dispose() => _fetch.Dispose();

    private async Task<T> FetchAndKeepAsync(string key, Func<CancellationToken, Task<T>> fetch, Func<Exception, T> failed, Func<T, TimeSpan> keepFor)
    {
        try
        {
            T value;
            try
            {
                using var timeout = new CancellationTokenSource(FetchTimeout);
                value = await fetch(timeout.Token);
            }
            catch (Exception exception)
            {
                // The token is the fetch's own, so even a cancellation means it ran out of time.
                value = failed(exception);
            }

            lock (_lock)
            {
                _cached = (key, time.GetUtcNow() + keepFor(value), value);
            }

            return value;
        }
        finally
        {
            _fetch.Release();
        }
    }

    private T? Cached(string key)
    {
        lock (_lock)
        {
            return _cached is { } cached && cached.Key == key && time.GetUtcNow() < cached.Until ? cached.Value : null;
        }
    }
}
