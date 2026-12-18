namespace HomePort.Web.Hosting;

// The runtime image has no shell or curl, so Docker's HEALTHCHECK runs the app itself in probe mode.
internal static class HealthProbe
{
    internal static async Task<int> RunAsync(string url)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync(new Uri(url));
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }
}
