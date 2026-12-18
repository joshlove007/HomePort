using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HomePort.Integrations.PlexTv;

/// <summary>A PIN plex.tv made for linking an account. <see cref="Code"/> goes into the Auth App URL; keep both private.</summary>
public sealed record PlexPin(long Id, string Code)
{
    public override string ToString() => $"PlexPin {{ Id = {Id} }}";
}

public enum PlexPinState
{
    /// <summary>Nobody has approved it yet.</summary>
    Waiting,

    /// <summary>Approved: <see cref="PlexPinStatus.AuthToken"/> holds the person's Plex token.</summary>
    Claimed,

    /// <summary>plex.tv no longer knows it (it expired or was used).</summary>
    Expired,
}

/// <summary>What a PIN check found. Never log the token.</summary>
public sealed record PlexPinStatus(PlexPinState State, string? AuthToken = null)
{
    public override string ToString() => $"PlexPinStatus {{ State = {State} }}";
}

/// <summary>plex.tv couldn't be reached or answered something unexpected. The message never holds a token or PIN code.</summary>
public sealed class PlexTvException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// plex.tv's PIN sign-in, from Plex's public "Authenticating with Plex" guide: create a PIN, send the person to the Auth
/// App with its code, then check the PIN until it carries their token. Register as a typed client and apply
/// <see cref="Configure"/>; don't let the handler follow redirects.
/// </summary>
public sealed partial class PlexTvClient(HttpClient http)
{
    public const string Product = "HomePort";
    public static readonly Uri BaseAddress = new("https://plex.tv/");
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const long MaxResponseBytes = 64 * 1024;

    private const string AuthApp = "https://app.plex.tv/auth#?";

    /// <summary>Settings for the registered <see cref="HttpClient"/>: base address, timeout, response size limit, JSON.</summary>
    public static void Configure(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.BaseAddress = BaseAddress;
        client.Timeout = Timeout;
        client.MaxResponseContentBufferSize = MaxResponseBytes;
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Product);
    }

    /// <summary>Creates a strong (long-lived) PIN for this HomePort install, which Plex knows as <paramref name="clientId"/>.</summary>
    public async Task<PlexPin> CreatePinAsync(string clientId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, "api/v2/pins", clientId);
        request.Content = new FormUrlEncodedContent([new("strong", "true")]);
        var pin = await SendAsync<PinResponse>(request, cancellationToken) ?? throw new PlexTvException("plex.tv didn't create a PIN.");
        if (pin.Id <= 0 || pin.Code is null || !PinCodeShape().IsMatch(pin.Code))
        {
            throw new PlexTvException("plex.tv answered with a PIN HomePort can't use.");
        }

        return new PlexPin(pin.Id, pin.Code);
    }

    /// <summary>Whether <paramref name="pin"/> was approved yet, and with which token.</summary>
    public async Task<PlexPinStatus> CheckPinAsync(string clientId, PlexPin pin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pin);
        using var request = Request(HttpMethod.Get, $"api/v2/pins/{pin.Id}?code={Uri.EscapeDataString(pin.Code)}", clientId);
        var answer = await SendAsync<PinResponse>(request, cancellationToken);
        if (answer is null)
        {
            return new PlexPinStatus(PlexPinState.Expired);
        }

        if (string.IsNullOrEmpty(answer.AuthToken))
        {
            return new PlexPinStatus(PlexPinState.Waiting);
        }

        return IsTokenShaped(answer.AuthToken)
            ? new PlexPinStatus(PlexPinState.Claimed, answer.AuthToken)
            : throw new PlexTvException("plex.tv answered with a token HomePort can't use.");
    }

    /// <summary>
    /// The Auth App URL the browser opens to approve <paramref name="pin"/>; plex.tv then sends it on to
    /// <paramref name="forwardUrl"/>. The parameters go in the fragment, as Plex's guide describes.
    /// </summary>
    public static string AuthUrl(string clientId, PlexPin pin, string forwardUrl)
    {
        ArgumentNullException.ThrowIfNull(pin);
        return AuthApp +
               $"clientID={Uri.EscapeDataString(clientId)}" +
               $"&code={Uri.EscapeDataString(pin.Code)}" +
               $"&context%5Bdevice%5D%5Bproduct%5D={Uri.EscapeDataString(Product)}" +
               $"&forwardUrl={Uri.EscapeDataString(forwardUrl)}";
    }

    /// <summary>Plex tokens are short URL-safe strings; anything else isn't stored or put in a cookie.</summary>
    public static bool IsTokenShaped(string? token) => token is not null && TokenShape().IsMatch(token);

    private static HttpRequestMessage Request(HttpMethod method, string path, string clientId)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Add("X-Plex-Product", Product);
        request.Headers.Add("X-Plex-Client-Identifier", clientId);
        return request;
    }

    // Null for 404 (plex.tv doesn't know the PIN); throws for anything else that isn't a readable success, redirects included.
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new PlexTvException($"plex.tv answered {(int)response.StatusCode}.");
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException ||
                                          (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new PlexTvException("plex.tv couldn't be reached or answered something unreadable.", exception);
        }
    }

    private sealed record PinResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("authToken")] string? AuthToken);

    [GeneratedRegex(@"^[A-Za-z0-9]{1,64}\z")]
    private static partial Regex PinCodeShape();

    [GeneratedRegex(@"^[A-Za-z0-9_.~-]{8,200}\z")]
    private static partial Regex TokenShape();
}
