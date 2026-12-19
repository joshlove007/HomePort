using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>What a feed's server answered: a body (2xx within the size limit), a redirect, or neither.</summary>
internal sealed record IcalAnswer(HttpStatusCode Status, byte[]? Body, Uri? Location, bool TooBig);

/// <summary>
/// Downloads an iCal feed. Made by <c>IntegrationClients</c> like every widget's client: HomePort's User-Agent, a connect
/// and request timeout, no cookie jar (so a visitor's cookies are never sent anywhere), no automatic redirects. The
/// timeout covers the body too, which is read up to a size limit.
/// </summary>
internal sealed class IcalClient(HttpClient http)
{
    public async Task<IcalAnswer> GetAsync(Uri address, string? basicCredentials, int maxBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("text/calendar");
        request.Headers.Accept.ParseAdd("*/*;q=0.5");
        if (basicCredentials is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCredentials);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            return new IcalAnswer(response.StatusCode, null, location.IsAbsoluteUri ? location : new Uri(address, location), false);
        }

        if (!response.IsSuccessStatusCode)
        {
            return new IcalAnswer(response.StatusCode, null, null, false);
        }

        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return new IcalAnswer(response.StatusCode, null, null, true);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return new IcalAnswer(response.StatusCode, null, null, true);
            }

            buffer.Write(chunk, 0, read);
        }

        return new IcalAnswer(response.StatusCode, buffer.ToArray(), null, false);
    }
}

/// <summary>A feed address as HomePort fetches it.</summary>
internal static class IcalAddress
{
    public const int MaxLength = 2000;

    /// <summary>
    /// An http(s) address; <c>webcal://</c> (what calendar apps hand out) means https. A user name and password in the
    /// address are sent as basic authentication instead; the fragment is dropped.
    /// </summary>
    public static bool TryParse(string? text, out Uri address, out string? basicCredentials)
    {
        address = null!;
        basicCredentials = null;
        var value = text?.Trim() ?? string.Empty;
        if (value.Length is 0 or > MaxLength || value.Contains(','))
        {
            return false;
        }

        foreach (var scheme in (string[])["webcal://", "webcals://"])
        {
            if (value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                value = "https://" + value[scheme.Length..];
            }
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        if (uri.UserInfo.Length > 0)
        {
            basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo)));
            (builder.UserName, builder.Password) = (string.Empty, string.Empty);
        }

        address = builder.Uri;
        return true;
    }

    /// <summary>The part of an address that's safe to show: its host.</summary>
    public static string? Host(string? text) => TryParse(text, out var address, out _) ? address.IdnHost : null;

    /// <summary>A redirect HomePort follows: same host, same scheme or http to https.</summary>
    public static bool MayFollow(Uri from, Uri to) =>
        string.Equals(from.IdnHost, to.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        (to.Scheme == from.Scheme || (from.Scheme == Uri.UriSchemeHttp && to.Scheme == Uri.UriSchemeHttps)) &&
        string.IsNullOrEmpty(to.UserInfo);
}
