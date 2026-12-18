using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.Tautulli;

/// <summary>
/// Tautulli's API v2 (<c>GET api/v2?cmd=&lt;command&gt;</c>), from its public API reference. Every answer is
/// <c>{"response": {"result": "success" | "error", "message": ..., "data": ...}}</c>. The API key goes in the
/// <c>X-Api-Key</c> header (Tautulli 2.18 and later) and in the <c>apikey</c> parameter (every version); HomePort never
/// logs a request URL or an exception's text, and keeps the key on the server.
/// </summary>
public sealed partial class TautulliClient(HttpClient http)
{
    /// <summary>The stats and tables are a few kilobytes; anything much bigger isn't a sane Tautulli answer.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>Largest image passed on; the homepage image proxy has the same limit.</summary>
    public const int MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>Rows asked for per home stat.</summary>
    public const int StatsCount = 10;

    /// <summary>Libraries asked for from the libraries table.</summary>
    public const int MaxLibraries = 100;

    /// <summary>
    /// One homepage watch statistic of the last 30 days, by its id (<c>top_movies</c>, <c>top_users</c>, ...). Asked
    /// for by id because without one Tautulli only returns the cards switched on for its own dashboard. <c>data</c> is
    /// the stat, <c>{stat_id, stat_type, rows}</c> (older versions that ignore the id answer with the list of all
    /// stats; an empty list means there's no such stat). An id that isn't lower-case letters and underscores gives a
    /// reply without data and isn't sent.
    /// </summary>
    public Task<TautulliReply> GetHomeStatAsync(string apiKey, string statId, CancellationToken cancellationToken) =>
        StatId().IsMatch(statId)
            ? CommandAsync(apiKey, string.Create(CultureInfo.InvariantCulture, $"get_home_stats&time_range=30&stats_count={StatsCount}&stat_id={statId}"), cancellationToken)
            : Task.FromResult(new TautulliReply(HttpStatusCode.BadRequest, null));

    /// <summary>The libraries table: <c>data</c> is <c>{recordsTotal, data: [library rows]}</c>.</summary>
    public Task<TautulliReply> GetLibrariesTableAsync(string apiKey, CancellationToken cancellationToken) =>
        CommandAsync(apiKey, string.Create(CultureInfo.InvariantCulture,
            $"get_libraries_table&length={MaxLibraries}&order_column=section_name&order_dir=asc"), cancellationToken);

    /// <summary>The users with access to the Plex server: <c>data</c> is a list with <c>username</c> and <c>friendly_name</c>.</summary>
    public Task<TautulliReply> GetUsersAsync(string apiKey, CancellationToken cancellationToken) =>
        CommandAsync(apiKey, "get_users", cancellationToken);

    /// <summary>
    /// Plex artwork through Tautulli's <c>pms_image_proxy</c>. <paramref name="path"/> must be one of Plex's own item
    /// artwork paths (<see cref="IsImagePath"/>); null when it isn't, when Tautulli answers non-2xx, or when the image
    /// is bigger than <see cref="MaxImageBytes"/>. Throws like the other calls when Tautulli can't be reached.
    /// </summary>
    public async Task<byte[]?> GetImageAsync(string apiKey, string path, int width, int height, CancellationToken cancellationToken)
    {
        if (!IsImagePath(path))
        {
            return null;
        }

        var command = string.Create(CultureInfo.InvariantCulture, $"pms_image_proxy&img={Uri.EscapeDataString(path)}&width={width}&height={height}");
        var (_, bytes) = await SendAsync(apiKey, command, "image/*", MaxImageBytes, cancellationToken);
        return bytes;
    }

    /// <summary>True for the artwork paths Plex hands out for its items (<c>/library/metadata/123/thumb/1700000000</c>) and nothing else.</summary>
    public static bool IsImagePath(string? path) => path is not null && ImagePath().IsMatch(path);

    /// <summary>
    /// Runs a command. A non-2xx answer, one that isn't Tautulli's envelope, an error result, or a body that can't be
    /// read (broken compression, invalid JSON, too big) all give a reply without data.
    /// </summary>
    private async Task<TautulliReply> CommandAsync(string apiKey, string command, CancellationToken cancellationToken)
    {
        var (status, bytes) = await SendAsync(apiKey, command, "application/json", MaxResponseBytes, cancellationToken);
        return new TautulliReply(status, bytes is null ? null : DataOf(bytes));
    }

    /// <summary><c>response.data</c> when <c>response.result</c> is <c>success</c>, else null.</summary>
    internal static JsonElement? DataOf(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object &&
                   response.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String && result.GetString() == "success" &&
                   response.TryGetProperty("data", out var data)
                ? data.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sends the command and reads at most <paramref name="maxBytes"/> of the body (null when it's longer, unreadable or
    /// the answer isn't 2xx). <see cref="HttpClient.Timeout"/> only covers the headers once they're streamed, so the
    /// whole exchange gets the client's timeout here; running out of it throws <see cref="HttpRequestException"/>, like
    /// an unreachable server. Only the caller's own cancellation passes through as it is.
    /// </summary>
    private async Task<(HttpStatusCode Status, byte[]? Body)> SendAsync(
        string apiKey, string command, string accept, int maxBytes, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v2?apikey={Uri.EscapeDataString(apiKey)}&cmd={command}", UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (http.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(http.Timeout);
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
            {
                return (response.StatusCode, null);
            }

            try
            {
                return (response.StatusCode, await ReadAtMostAsync(response.Content, maxBytes, deadline.Token));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A compressed body that doesn't decompress throws different exceptions per encoding; it's no answer.
                return (response.StatusCode, null);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Tautulli didn't answer in time.");
        }
    }

    private static async Task<byte[]?> ReadAtMostAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length > maxBytes - read)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    [GeneratedRegex(@"^/library/metadata/[0-9]{1,12}/(thumb|art)(/[0-9]{1,12})?\z")]
    private static partial Regex ImagePath();

    [GeneratedRegex(@"^[a-z_]{1,40}\z")]
    private static partial Regex StatId();
}

/// <summary>What Tautulli answered: the status, and <c>response.data</c> when it was a readable success.</summary>
public sealed record TautulliReply(HttpStatusCode Status, JsonElement? Data);
