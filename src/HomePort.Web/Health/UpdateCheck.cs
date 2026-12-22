using System.Text.Json;
using HomePort.Web.Hosting;
using HomePort.Web.Settings;

namespace HomePort.Web.Health;

/// <summary>A newer image than the one running, published at <paramref name="Published"/>.</summary>
internal sealed record UpdateNotice(DateTime Published);

/// <summary>
/// Once a day, compares the running build's image (<c>sha-&lt;commit&gt;</c>) with <c>latest</c> on Docker Hub: newer
/// when <c>latest</c> is another commit's image, pushed later. CI's weekly rebuild of the same commit (base image
/// updates) moves both tags, so it isn't noticed: the docs say to pull regularly anyway. Only builds CI published have
/// such a tag, so a local or development build never shows a notice. Only the two tag names are sent;
/// <see cref="HomePortOptions.UpdateCheck"/> turns it off.
/// </summary>
internal sealed partial class UpdateCheck(IHttpClientFactory clients, HomePortOptions options, TimeProvider time, ILogger<UpdateCheck> logger) : BackgroundService
{
    public const string ClientName = "homeport-update-check";
    public const string TagsUrl = "https://hub.docker.com/v2/namespaces/joshlove007/repositories/homeport/tags/";
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private static readonly TimeSpan FirstCheckAfter = TimeSpan.FromMinutes(2);

    private UpdateNotice? _notice;

    /// <summary>The newer image the last answered check found; null when there's none or nobody asked yet.</summary>
    public UpdateNotice? Notice => Volatile.Read(ref _notice);

    /// <summary>The running build's tag (CI tags each image with its commit's first seven characters); null for other builds.</summary>
    public static string? RunningTag(string commit) =>
        commit.Length >= 7 && commit.All(char.IsAsciiHexDigitLower) ? "sha-" + commit[..7] : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.UpdateCheck || RunningTag(HomePortVersion.Commit) is not { } tag)
        {
            return;
        }

        try
        {
            await Task.Delay(FirstCheckAfter, time, stoppingToken);
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                await CheckAsync(tag, stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Asks Docker Hub once; a check that gets no answer keeps what the last one found.</summary>
    internal async Task CheckAsync(string runningTag, CancellationToken cancellationToken)
    {
        try
        {
            var client = clients.CreateClient(ClientName);
            var running = await ReadTagAsync(client, runningTag, cancellationToken);
            var latest = await ReadTagAsync(client, "latest", cancellationToken);
            // A tag Docker Hub doesn't know (it was cleaned up, or the build was never published) has nothing to compare.
            var newer = running is { } mine && latest is { } current && current.Digest != mine.Digest && current.Updated > mine.Updated;
            Volatile.Write(ref _notice, newer ? new UpdateNotice(latest!.Value.Updated) : null);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException ||
                                          (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogCheckFailed(logger, exception.Message);
        }
    }

    private static async Task<(string Digest, DateTime Updated)?> ReadTagAsync(HttpClient client, string tag, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(TagsUrl + tag, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String && digest.GetString() is { Length: > 0 } text &&
               root.TryGetProperty("last_updated", out var updated) && updated.ValueKind == JsonValueKind.String && updated.TryGetDateTime(out var when)
            ? (text, when.ToUniversalTime())
            : throw new InvalidDataException("Docker Hub's answer has no digest or date.");
    }

    [LoggerMessage(EventId = 2601, Level = LogLevel.Information, Message = "Couldn't ask Docker Hub for a newer HomePort image ({Reason}); trying again tomorrow.")]
    private static partial void LogCheckFailed(ILogger logger, string reason);
}
