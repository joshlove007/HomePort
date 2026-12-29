using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What testing a path-mode app found: <see cref="Works"/>, or the problems and a hint, in plain words.</summary>
public sealed record AppAddressReport(bool Works, IReadOnlyList<string> Problems, string? Hint)
{
    public string Summary => Works ? "Works" : string.Join(" ", Problems);
}

/// <summary>
/// Tests a path-mode app (docs/gate.md "HomePort bar and app addresses") the way people will use it: its start page as
/// the gate forwards it (prefix kept or stripped), following its redirects as the gate rewrites them with the cookies
/// set on the way, then the root-relative links on the page: those outside the prefix would land on HomePort's own
/// pages, and a few scripts and style sheets under it must answer. It talks to the app directly (the public address needs
/// a signed-in person), with the headers the gate sends and the app's host name and certificate settings. Page bodies are
/// never rewritten, so this is how the editor finds out.
/// </summary>
internal sealed partial class AppAddressTest(HttpClient client, IHttpClientFactory? clients = null)
{
    public const string HelpUrl = Admin.Overview.AdminOverview.RepositoryUrl + "/blob/main/docs/gate.md#homeport-bar-and-app-addresses";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const int MaxRedirects = 5;

    private static readonly string[] ArrApps = ["sonarr", "radarr", "lidarr", "readarr", "prowlarr", "whisparr", "bazarr"];
    private const int MaxAssets = 8;

    /// <param name="app">The path-mode app, as saved.</param>
    /// <param name="publicBase">HomePort's address without a trailing slash, as the app's pages see it.</param>
    /// <param name="appName">The tab's name, for the hint.</param>
    public async Task<AppAddressReport> RunAsync(GatedApp app, string publicBase, string appName, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var publicUri = new Uri(publicBase);
        var publicOrigin = Hosting.SecurityHeaders.Origin(publicUri);
        var run = new Run(app, new Uri(app.BackendUrl), publicUri, app.PathPrefix!);
        var (backend, prefix, strip) = (run.Backend, run.Prefix, app.StripPathPrefix);
        var path = prefix + "/";
        string? html = null;
        string? title = null;
        var hostCookies = false;
        for (var hop = 0; ; hop++)
        {
            using var response = await SendAsync(run, path, cancellationToken);
            if (response is null)
            {
                problems.Add($"{appName} didn't answer at {backend.GetLeftPart(UriPartial.Authority)}.");
                break;
            }

            hostCookies |= SetsHostCookie(response);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location && hop < MaxRedirects)
            {
                var target = GatePathPrefix.Location(location.OriginalString, prefix, strip, publicOrigin, backend, path);
                // A relative redirect ("login") is relative to the page that sent it, as browsers resolve it.
                var next = Uri.TryCreate(new Uri(publicOrigin + path), target, out var resolved) ? resolved : null;
                var onPublic = next is not null && string.Equals(Hosting.SecurityHeaders.Origin(next), publicOrigin, StringComparison.OrdinalIgnoreCase);
                if (next is null || !onPublic || !GatePathPrefix.IsUnder(next.AbsolutePath, prefix))
                {
                    problems.Add($"{appName} redirects to {(next is null ? target : onPublic ? next.PathAndQuery : next.AbsoluteUri)}, outside {prefix}/.");
                    break;
                }

                path = next.PathAndQuery;
                continue;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                problems.Add($"{appName} answers HTTP {(int)response.StatusCode} at {path}.");
                break;
            }

            if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
            {
                html = await response.Content.ReadAsStringAsync(cancellationToken);
                title = TitleTag().Match(html) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
            }

            break;
        }

        if (html is not null)
        {
            await CheckLinksAsync(html, run, path, problems, cancellationToken);
        }

        // The gate drops them in path mode (they'd cover all of HomePort's address): sign-in breaks without them.
        if (hostCookies)
        {
            problems.Add("This app uses __Host- cookies, which can't work under a path; use a subdomain.");
        }

        return problems.Count == 0
            ? new AppAddressReport(true, [], null)
            : new AppAddressReport(false, problems, hostCookies
                ? "Give it a subdomain: set up the wildcard address on Admin > Gate."
                : Hint(appName + " " + title + " " + backend.Port, prefix));
    }

    private async Task CheckLinksAsync(string html, Run run, string page, List<string> problems, CancellationToken cancellationToken)
    {
        var prefix = run.Prefix;
        // Relative links resolve against the base's folder: with <base href="/app"> (no slash), "x.js" is /x.js. A base on a
        // third party (a CDN) sends them there, which is fine; one naming the app itself or HomePort over another scheme
        // or port is the app getting its own address wrong.
        var publicOrigin = Hosting.SecurityHeaders.Origin(run.Public);
        if (BaseTag().Match(html) is { Success: true } baseTag &&
            Uri.TryCreate(new Uri(publicOrigin + page), WebUtility.HtmlDecode(baseTag.Groups[1].Value).Trim(), out var baseUrl) &&
            Uri.TryCreate(baseUrl, "./", out var probe))
        {
            var onPublic = string.Equals(Hosting.SecurityHeaders.Origin(probe), publicOrigin, StringComparison.OrdinalIgnoreCase);
            if (onPublic ? !GatePathPrefix.IsUnder(probe.AbsolutePath, prefix)
                : probe.Host.Equals(run.Public.Host, StringComparison.OrdinalIgnoreCase) || probe.Host.Equals(run.Backend.Host, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Its pages set <base href=\"{baseTag.Groups[1].Value}\">, so their links " +
                    (onPublic ? $"point outside {prefix}/." : $"go to {probe.GetLeftPart(UriPartial.Authority)} instead of {publicOrigin}."));
            }
        }

        var rootLinks = LinkAttribute().Matches(html)
            .Select(match => WebUtility.HtmlDecode(match.Groups[2].Value).Trim())
            .Where(url => url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var outside = rootLinks.Where(url => !GatePathPrefix.IsUnder(url, prefix))
            .Select(url => "/" + AppSlugs.FirstSegment(url) + (url.TrimStart('/').Contains('/', StringComparison.Ordinal) ? "/" : string.Empty))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (outside.Count > 0)
        {
            problems.Add($"It links to {string.Join(", ", outside.Take(3))} at the site root, outside {prefix}/.");
        }

        foreach (var asset in rootLinks.Where(url => GatePathPrefix.IsUnder(url, prefix) && IsAsset(url)).Take(MaxAssets))
        {
            using var response = await SendAsync(run, asset, cancellationToken);
            if (response is null || !response.IsSuccessStatusCode)
            {
                problems.Add($"{asset.Split('?')[0]} answers {(response is null ? "nothing" : $"HTTP {(int)response.StatusCode}")}.");
            }
        }
    }

    private static bool SetsHostCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var fields) &&
        fields.Any(field => GateTransforms.SetCookieName(field).StartsWith(GatePathPrefix.HostCookiePrefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsAsset(string url) =>
        url.Split('?')[0] is var path && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
                                          path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase));

    /// <summary>One request for a public path, as the gate forwards it (prefix kept or stripped, HomePort's host and prefix named).</summary>
    private async Task<HttpResponseMessage?> SendAsync(Run run, string publicPath, CancellationToken cancellationToken)
    {
        var (app, backend, publicUri, prefix) = (run.App, run.Backend, run.Public, run.Prefix);
        var appPath = app.StripPathPrefix && GatePathPrefix.IsUnder(publicPath, prefix) ? publicPath[prefix.Length..] : publicPath;
        if (!appPath.StartsWith('/'))
        {
            appPath = "/" + appPath;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(backend.GetLeftPart(UriPartial.Path).TrimEnd('/') + appPath));
        request.Options.Set(BackendConnect.AllowLocal, app.AllowLocalBackend);
        if (app.PreserveHost)
        {
            request.Headers.Host = publicUri.Authority;
        }

        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", publicUri.Scheme);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", publicUri.Authority);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", prefix);
        request.Headers.Accept.ParseAdd("text/html,*/*");
        var address = new Uri(Hosting.SecurityHeaders.Origin(publicUri) + publicPath);
        // Only the cookies the gate would pass on to this app.
        var onlyNamed = app.ForwardCookies == GateCookieForwarding.All ? null : app.CookieAllowList;
        if (GateTransforms.KeptCookies([run.Cookies.GetCookieHeader(address)], app.PassPortalCookies, antiforgeryCookie: null, onlyNamed) is { Length: > 0 } cookies)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        try
        {
            var sender = app.AcceptAnyCertificate && clients is not null ? clients.CreateClient(GateHealth.UnverifiedClient) : client;
            var response = await sender.SendAsync(request, cancellationToken);
            run.Keep(response, address);
            return response;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // One test run: the app and the cookies a browser would hold by now (on HomePort's address, as the gate rewrites them).
    private sealed record Run(GatedApp App, Uri Backend, Uri Public, string Prefix)
    {
        public CookieContainer Cookies { get; } = new();

        public void Keep(HttpResponseMessage response, Uri address)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var fields))
            {
                return;
            }

            foreach (var field in fields)
            {
                if (GatePathPrefix.CookiePath(field, Prefix, App.StripPathPrefix, Backend.AbsolutePath.TrimEnd('/')) is { } kept)
                {
                    try
                    {
                        Cookies.SetCookies(address, kept);
                    }
                    catch (CookieException)
                    {
                        // A browser would refuse this one too.
                    }
                }
            }
        }
    }

    /// <summary>What to change for a well-known app, by its name, page title or port; a general hint otherwise.</summary>
    internal static string Hint(string seen, string prefix)
    {
        var text = seen.ToLowerInvariant();
        var arr = ArrApps.FirstOrDefault(name => text.Contains(name, StringComparison.Ordinal));
        if (text.Contains("jellyfin", StringComparison.Ordinal) || text.Contains("8096", StringComparison.Ordinal))
        {
            return $"Jellyfin: set Dashboard > Networking > Base URL to {prefix} and restart Jellyfin (keep the prefix), or use a subdomain.";
        }

        if (arr is not null)
        {
            var name = char.ToUpperInvariant(arr[0]) + arr[1..];
            return $"{name}: set Settings > General > URL Base to {prefix} and restart it (keep the prefix), or use a subdomain.";
        }

        if (text.Contains("qbittorrent", StringComparison.Ordinal))
        {
            return "qBittorrent has no base URL setting, but its web UI only uses relative links: turn on Strip the prefix.";
        }

        if (text.Contains("portainer", StringComparison.Ordinal))
        {
            return "Portainer works behind a stripped prefix: turn on Strip the prefix.";
        }

        if (text.Contains("home assistant", StringComparison.Ordinal) || text.Contains("home-assistant", StringComparison.Ordinal) || text.Contains("8123", StringComparison.Ordinal))
        {
            return "Home Assistant can't run under a path: give it a subdomain (set up the wildcard address on Admin > Gate).";
        }

        if (text.Contains("vaultwarden", StringComparison.Ordinal) || text.Contains("bitwarden", StringComparison.Ordinal))
        {
            return $"Vaultwarden: set DOMAIN to HomePort's address followed by {prefix} (for example https://homeport.example.com{prefix}) and restart it (keep the prefix).";
        }

        return $"Set the app's base URL (also called URL base or root path) to {prefix} and keep the prefix, turn on Strip the prefix if it only uses relative links, or use a subdomain.";
    }

    [GeneratedRegex(@"<title[^>]*>([^<]*)</title>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"<base\s[^>]*href\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BaseTag();

    [GeneratedRegex(@"\s(src|href)\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LinkAttribute();
}
