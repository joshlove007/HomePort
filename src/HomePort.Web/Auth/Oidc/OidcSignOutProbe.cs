namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Asks SHIP's sign-out address, before a browser is sent there, whether it would send it back. SHIP answers a return
/// address it doesn't know, or an ID token it doesn't take, with a page that leads nowhere. HomePort's server has no SHIP
/// cookies, so asking signs nobody out.
/// </summary>
internal sealed class OidcSignOutProbe(HttpClient http)
{
    public static void Add(IServiceCollection services) => services.AddHttpClient<OidcSignOutProbe>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(3);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        // The address holds the ID token.
        .RemoveAllLoggers();

    /// <param name="ownPage">Whether this SHIP ends with a page of its own that goes on to <paramref name="returnUrl"/>, not only with a redirect.</param>
    public async Task<bool> ComesBackAsync(string url, string returnUrl, bool ownPage, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.Headers.Location is { } location
                ? (int)response.StatusCode is >= 300 and < 400 &&
                  string.Equals(new Uri(new Uri(url), location).GetLeftPart(UriPartial.Path), new Uri(returnUrl).GetLeftPart(UriPartial.Path), StringComparison.Ordinal)
                : ownPage && response.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or UriFormatException)
        {
            return false;
        }
    }
}
