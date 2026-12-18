namespace HomePort.Web.Homepage;

/// <summary>
/// Notes on the current request that HomePort got an answer from another app (any HttpClient from
/// IHttpClientFactory), so widget health only counts a load as good when the widget really read something: a parent
/// card that only holds separately loaded regions, or skips its read because a block is off, counts as neither.
/// </summary>
internal static class UpstreamReads
{
    private static readonly object Key = new();

    /// <summary>Whether a response from another app arrived during <paramref name="http"/>.</summary>
    public static bool Happened(HttpContext http) => http.Items.ContainsKey(Key);

    /// <summary>The handler every factory client gets (HomepageSetup).</summary>
    internal sealed class Mark(IHttpContextAccessor accessor) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (accessor.HttpContext is { } http)
            {
                http.Items[Key] = true;
            }

            return response;
        }
    }
}
