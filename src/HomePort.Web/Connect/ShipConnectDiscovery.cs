using System.Text.Json;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Dock;
using HomePort.Web.Tabs;

namespace HomePort.Web.Connect;

/// <summary>
/// Reads SHIP's discovery document while connecting, by the rules the docking and the exchange with the same SHIP have: only
/// addresses <see cref="FrameCheck.IsAllowedAddress"/> allows are dialled, redirects stay on SHIP's exact origin (at most
/// <see cref="FrameCheck.MaxRedirects"/>), certificates are checked as always, no cookies and no proxy. The single sign-on pages,
/// where an Admin types the issuer, read with <see cref="OidcHttp"/>'s own client.
/// </summary>
internal static class ShipConnectDiscovery
{
    private const int MaxAnswer = 256 * 1024;

    /// <summary>For <see cref="OidcHttp.GetDiscoveryAsync"/>.</summary>
    public static Func<string, CancellationToken, Task<OidcDiscovery?>> Reader(IServiceProvider services)
    {
        var settings = services.GetRequiredService<DockFetchSettings>();
        return (url, cancellationToken) => ReadAsync(settings, url, cancellationToken);
    }

    /// <summary>Throws like <see cref="OidcHttp.GetDiscoveryAsync"/> when it can't be read.</summary>
    public static async Task<OidcDiscovery?> ReadAsync(DockFetchSettings settings, string url, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(OidcHttp.Timeout);
        using var http = new HttpClient(settings.CreateHandler(false, () => { })) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var address = new Uri(url);
        var origin = DockRules.Origin(address);
        for (var hop = 0; hop <= FrameCheck.MaxRedirects; hop++)
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                address = new Uri(address, location);
                if (DockRules.Origin(address) != origin || !string.IsNullOrEmpty(address.UserInfo))
                {
                    throw new HttpRequestException("SHIP's discovery document is at another address.");
                }

                continue;
            }

            response.EnsureSuccessStatusCode();
            byte[]? bytes;
            try
            {
                bytes = await DockFetch.ReadAsync(response, MaxAnswer, budget.Token);
            }
            catch (IOException exception)
            {
                throw new HttpRequestException("SHIP's discovery document broke off.", exception);
            }

            if (bytes is null)
            {
                throw new JsonException("The discovery document is too long.");
            }

            using var body = new MemoryStream(bytes);
            return await JsonSerializer.DeserializeAsync<OidcDiscovery>(body, JsonSerializerOptions.Web, budget.Token);
        }

        throw new HttpRequestException("SHIP's discovery document redirects too many times.");
    }
}
