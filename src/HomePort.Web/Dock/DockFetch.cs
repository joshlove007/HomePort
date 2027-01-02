using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using HomePort.Data;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>
/// How Dock fetches reach apps: the overall time allowed and a handler per fetch, given whether only private LAN
/// addresses may be dialled (plain http) and what to call when a certificate is refused. Tests register a stand-in app.
/// </summary>
internal sealed record DockFetchSettings(TimeSpan Timeout, Func<bool, Action, HttpMessageHandler> CreateHandler)
{
    public Func<GatedApp, HttpMessageHandler>? BackendHandler { get; init; }

    public static DockFetchSettings Default { get; } = new(FrameCheck.Timeout, (privateOnly, certificateRefused) =>
        FrameCheck.CreateHandler(privateOnly ? address => FrameCheck.IsAllowedAddress(address) && DockFetch.IsPrivate(address) : FrameCheck.IsAllowedAddress,
            certificateRefused));
}

/// <summary>Why a look for an app's manifest found none.</summary>
internal enum DockMiss
{
    /// <summary>HomePort doesn't dock that address, whatever is there.</summary>
    Refused,

    /// <summary>Something answered, and it isn't a Dock app.</summary>
    NoManifest,

    /// <summary>No answer, or a server saying that the app behind it is down.</summary>
    Unreachable,

    /// <summary>A Dock manifest that can't be used.</summary>
    Broken,
}

/// <summary>What a fetch found: the value, or a sentence for the admin saying what went wrong.</summary>
internal sealed record DockFetchResult<T>(T? Value, string? Error) where T : class
{
    /// <summary>The app answered and said no (framing refused), as opposed to no usable answer at all.</summary>
    public bool Refused { get; init; }

    /// <summary>The app's own page names who may show it, and HomePort isn't one of them: a stricter <see cref="Refused"/>, never from X-Frame-Options or an error page alone.</summary>
    public bool LeavesHostOut { get; init; }

    /// <summary>For a look at an address: what kind of nothing it found.</summary>
    public DockMiss Miss { get; init; }

    /// <summary>The app was found, but its settings on HomePort's gate stand in the way (<see cref="GateFixes"/> when HomePort can change them).</summary>
    public bool GateProblem { get; init; }

    public DockGateFixes? GateFixes { get; init; }
}

/// <summary>
/// The fetches HomePort makes to an app it docks, only when an admin acts (protocol §10, §11.4): the manifest, its icon
/// and the framing check. All through <see cref="FrameCheck.CreateHandler"/>: no cookies, credentials or proxy, never
/// loopback, link-local, multicast or metadata addresses (checked on the address dialled), certificates validated,
/// 5 seconds in all. https only; http only when HomePort itself is on http and the app is on a private address.
/// </summary>
internal sealed partial class DockFetch(DockFetchSettings settings, ILogger<DockFetch> logger, IServiceScopeFactory? scopes = null)
{
    /// <summary>No connection at all: nothing more is known.</summary>
    public const string CouldNotReach = "HomePort couldn't reach the app. Check the address.";

    public const string ManifestPath = ".well-known/dock-app.json";

    public const int MaxIconBytes = 256 * 1024;

    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fc00::/7"),
    ];

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return PrivateNetworks.Any(network => network.Contains(address));
    }

    /// <summary>Where the manifest is for an app at <paramref name="address"/>: its base path (the address's folder) plus the well-known name.</summary>
    public static Uri ManifestUrl(Uri address) => WithPath(address, BaseOf(address).AbsolutePath + ManifestPath);

    /// <summary>
    /// The app's base address: <paramref name="address"/> up to its last <c>/</c>, without query or fragment, always on
    /// <paramref name="address"/>'s own scheme, host and port (a path like <c>//other.example/</c> can't move it).
    /// </summary>
    public static Uri BaseOf(Uri address)
    {
        var path = address.AbsolutePath;
        return WithPath(address, path[..(path.LastIndexOf('/') + 1)]);
    }

    private static Uri WithPath(Uri address, string path) =>
        new UriBuilder(address.Scheme, address.Host, address.Port, path) { Query = string.Empty, Fragment = string.Empty }.Uri;

    /// <summary>
    /// Fetches and checks the manifest of the app at <paramref name="address"/>, as HomePort on <paramref name="host"/>.
    /// One GET, no redirects, at most 64 KiB, JSON in UTF-8 only.
    /// </summary>
    public async Task<DockFetchResult<DockManifest>> ManifestAsync(Uri address, Uri host, CancellationToken cancellationToken)
    {
        if (SchemeProblem(address, host) is { } problem)
        {
            return new(null, problem);
        }

        var route = await RouteAsync(address, cancellationToken);
        var url = ManifestUrl(address);
        var origin = DockRules.Origin(address);
        using var budget = Budget(cancellationToken);
        return await SendAsync(url, null, route, async (response, token) =>
        {
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                return new DockFetchResult<DockManifest>(null, "The app answered with a redirect. HomePort only reads a manifest at its exact address.") { Miss = DockMiss.NoManifest };
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new(null, response.StatusCode == HttpStatusCode.NotFound
                    ? "This app doesn't have a Dock manifest (nothing at /.well-known/dock-app.json), so it can't be docked. You can still add it as an ordinary tab."
                    : $"The app answered {(int)response.StatusCode} instead of its Dock manifest.")
                {
                    // A reverse proxy answers 502 to 504 for an app that's down.
                    Miss = (int)response.StatusCode >= 500 ? DockMiss.Unreachable : DockMiss.NoManifest,
                };
            }

            if (response.Content.Headers.ContentType is not { } type || !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                (type.CharSet is { } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
            {
                return new(null, "The app's manifest isn't sent as JSON in UTF-8 (Content-Type: application/json).") { Miss = DockMiss.NoManifest };
            }

            if (await ReadAsync(response, DockManifest.MaxBytes, token) is not { } bytes)
            {
                return new(null, "The app's manifest is bigger than 64 KiB.") { Miss = DockMiss.Broken };
            }

            string json;
            try
            {
                json = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return new(null, "The app's manifest isn't valid UTF-8.") { Miss = DockMiss.Broken };
            }

            return DockManifest.Parse(json, origin, out var errors, BaseOf(address).AbsoluteUri) is { } manifest
                ? new(manifest, null)
                : new(null, "The app's manifest has problems: " + string.Join(" ", errors.Take(5))) { Miss = DockMiss.Broken };
        }, budget, cancellationToken);
    }

    /// <summary>The manifest's PNG icon, for HomePort's own image checks, or null when it has none or it can't be had.</summary>
    public async Task<byte[]?> IconAsync(DockManifest manifest, Uri host, CancellationToken cancellationToken)
    {
        if (manifest.Icons.FirstOrDefault(icon => icon.Type == "image/png") is not { } icon || !Uri.TryCreate(manifest.Origin + icon.Src, UriKind.Absolute, out var url) ||
            SchemeProblem(url, host) is not null)
        {
            return null;
        }

        using var budget = Budget(cancellationToken);
        var result = await SendAsync(url, null, await RouteAsync(url, cancellationToken), async (response, token) =>
            response.StatusCode == HttpStatusCode.OK && string.Equals(response.Content.Headers.ContentType?.MediaType, "image/png", StringComparison.OrdinalIgnoreCase) &&
            await ReadAsync(response, MaxIconBytes, token) is { } bytes
                ? new DockFetchResult<byte[]>(bytes, null)
                : new DockFetchResult<byte[]>(null, "No usable icon."), budget, cancellationToken);
        return result.Value;
    }

    /// <summary>
    /// The section icons at <paramref name="paths"/> on the app's origin (protocol 1.3 §11.2), by path: SVG or PNG by media
    /// type, at most 256 KiB, no redirects, 5 seconds for all of them. The ones that can't be had are left out.
    /// </summary>
    public async Task<Dictionary<string, (byte[] Bytes, string Extension)>> SectionIconsAsync(string origin, IReadOnlyCollection<string> paths, Uri host,
        CancellationToken cancellationToken)
    {
        var icons = new Dictionary<string, (byte[] Bytes, string Extension)>(StringComparer.Ordinal);
        if (paths.Count == 0 || SchemeProblem(new Uri(origin), host) is not null)
        {
            return icons;
        }

        var route = await RouteAsync(new Uri(origin), cancellationToken);
        using var budget = Budget(cancellationToken);
        var fetches = paths.Distinct(StringComparer.Ordinal).Select(async path =>
        {
            var extension = string.Empty;
            var result = await SendAsync(new Uri(origin + path), null, route, async (response, token) =>
            {
                extension = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
                {
                    "image/svg+xml" => ".svg",
                    "image/png" => ".png",
                    _ => string.Empty,
                };
                return response.StatusCode == HttpStatusCode.OK && extension.Length > 0 && await ReadAsync(response, MaxIconBytes, token) is { } bytes
                    ? new DockFetchResult<byte[]>(bytes, null)
                    : new DockFetchResult<byte[]>(null, "No usable icon.");
            }, budget, cancellationToken, "image/svg+xml, image/png");
            return (path, result.Value, extension);
        }).ToList();
        foreach (var (path, bytes, extension) in await Task.WhenAll(fetches))
        {
            if (bytes is not null)
            {
                icons[path] = (bytes, extension);
            }
        }

        return icons;
    }

    /// <summary>
    /// The framing check that proves a pairing (protocol §10.4): one GET of the embed URL, as a browser asks for a frame
    /// (<c>Sec-Fetch-Dest: iframe</c>), headers only. Redirects are followed only on the app's exact origin, at most 3.
    /// It passes only when the final answer's CSP <c>frame-ancestors</c> allows HomePort's origin.
    /// </summary>
    public async Task<DockFetchResult<DockFraming>> FramingAsync(Uri embed, Uri host, bool sameSite, CancellationToken cancellationToken)
    {
        if (SchemeProblem(embed, host) is { } problem)
        {
            return new(null, problem);
        }

        var origin = DockRules.Origin(embed);
        var url = embed;
        var route = await RouteAsync(embed, cancellationToken);
        using var budget = Budget(cancellationToken);
        for (var hop = 0; hop <= FrameCheck.MaxRedirects; hop++)
        {
            var next = default(Uri);
            var site = DockRules.Origin(url) == DockRules.Origin(host) ? "same-origin" : sameSite && DockSites.SameSite(url, host) ? "same-site" : "cross-site";
            var result = await SendAsync(url, site, route, (response, _) =>
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    next = new Uri(url, location);
                    return Task.FromResult(new DockFetchResult<DockFraming>(null, null));
                }

                return Task.FromResult(route is not null && (int)response.StatusCode is 502 or 503 or 504
                    ? new DockFetchResult<DockFraming>(null, $"HomePort couldn't reach {url.HostName()} through its gate.")
                    : Judge(response, url, host));
            }, budget, cancellationToken);
            if (next is null)
            {
                return result;
            }

            if (DockRules.Origin(next) != origin || !string.IsNullOrEmpty(next.UserInfo))
            {
                return new(null, "The app sent HomePort to another address while checking, so it couldn't tell whether the app allows being shown here.");
            }

            url = next;
        }

        return new(null, "The app redirected too many times while HomePort checked it.");
    }

    /// <summary>
    /// Whether <paramref name="check"/> shows that the docked <paramref name="app"/> no longer knows HomePort: its page leaves
    /// HomePort out, and the app itself is there. A page in its place (maintenance, a proxy's default site) has no manifest of its.
    /// </summary>
    public async Task<bool> ForgotAsync(DockFetchResult<DockFraming> check, DockApp app, DockManifest manifest, Uri host, CancellationToken cancellationToken) =>
        check.LeavesHostOut && (await ManifestAsync(new Uri(app.ManifestBase ?? app.Origin), host, cancellationToken)).Value?.Id == manifest.Id;

    /// <summary>What a page's headers say about being framed by <paramref name="host"/>: allowed only by an explicit CSP <c>frame-ancestors</c>.</summary>
    internal static DockFetchResult<DockFraming> Judge(HttpResponseMessage response, Uri app, Uri host)
    {
        var policies = response.Headers.TryGetValues("Content-Security-Policy", out var csp) ? csp.ToList() : [];
        var lists = FrameCheck.FrameAncestors(policies);
        if (!response.IsSuccessStatusCode && (lists.Count == 0 || !lists.All(sources => FrameCheck.SourcesAllow(sources, app, host))))
        {
            // An error page, often a reverse proxy's (with its own headers) while the app is down: it says nothing about the pairing.
            return new(null, (int)response.StatusCode >= 500
                ? $"{app.HostName()} isn't answering right now (error {(int)response.StatusCode}). Try again in a moment."
                : $"{app.HostName()} answered with error {(int)response.StatusCode} instead of its page, so HomePort can't tell whether it may show it. Check that the app is running, then try again.") { Miss = DockMiss.Unreachable };
        }

        if (lists.Count == 0)
        {
            // No proof for pairing, but only X-Frame-Options can make it a refusal (a bare error page during a restart isn't one).
            return new(null, $"The app doesn't list {DockRules.Origin(host)} in its Content-Security-Policy frame-ancestors yet. Pair it on the app's side, then check again.")
            {
                Refused = FrameCheck.Evaluate(response, app, host).Verdict == FrameVerdict.Blocked,
            };
        }

        if (!lists.All(sources => FrameCheck.SourcesAllow(sources, app, host)))
        {
            return new(null, $"The app doesn't allow {DockRules.Origin(host)} to show it (Content-Security-Policy frame-ancestors). Pair it on the app's side, then check again.")
            {
                Refused = true,
                LeavesHostOut = true,
            };
        }

        // Allowed, but maybe by a wildcard that lets any site show it.
        var named = lists.All(sources => sources.Any(source =>
            !source.Contains('*', StringComparison.Ordinal) && !source.EndsWith(':') && FrameCheck.SourcesAllow([source], app, host)));
        return new(new DockFraming(AnySite: !named), null);
    }

    private static string? SchemeProblem(Uri url, Uri host) => url.Scheme switch
    {
        "https" => null,
        "http" when host.Scheme == Uri.UriSchemeHttp => null,
        "http" => "HomePort is on https, so it only docks apps on https addresses.",
        _ => "Only http:// and https:// addresses can be docked.",
    };

    /// <summary>The time a whole fetch may take, redirects and body included.</summary>
    private CancellationTokenSource Budget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(settings.Timeout);
        return budget;
    }

    private async Task<GatedApp?> RouteAsync(Uri url, CancellationToken cancellationToken)
    {
        if (scopes is null)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var name = GateSettings.NormalizeHostName(url.HostName());
        var config = services.GetRequiredService<GateConfig>();
        if (config.Routes.FirstOrDefault(route => route.PathPrefix is null && route.Host == name) is not { } route)
        {
            return null;
        }

        return await services.GetRequiredService<HomePortDb>().GatedApps.AsNoTracking().FirstOrDefaultAsync(app => app.Id == route.Id, cancellationToken);
    }

    internal static Uri BackendUrl(GatedApp app, Uri publicUrl)
    {
        var backend = new Uri(app.BackendUrl);
        var prefix = backend.AbsolutePath.TrimEnd('/');
        return new UriBuilder(backend.Scheme, backend.Host, backend.Port, prefix + publicUrl.AbsolutePath)
        {
            Query = publicUrl.Query, Fragment = string.Empty,
        }.Uri;
    }

    private static SocketsHttpHandler Backend(GatedApp app, Action certificateRefused)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        if (app.AcceptAnyCertificate)
        {
#pragma warning disable CA5359 // The gate's explicit backend certificate setting applies here too.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
        }
        else
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) =>
            {
                if (errors != SslPolicyErrors.None)
                {
                    certificateRefused();
                }

                return errors == SslPolicyErrors.None;
            };
        }

        return handler;
    }

    private async Task<DockFetchResult<T>> SendAsync<T>(Uri url, string? frameSite, GatedApp? route, Func<HttpResponseMessage, CancellationToken, Task<DockFetchResult<T>>> read,
        CancellationTokenSource budget, CancellationToken cancellationToken, string accept = "application/json") where T : class
    {
        var certificateRefused = false;
        using var http = new HttpClient(route is null ? settings.CreateHandler(url.Scheme == Uri.UriSchemeHttp, () => certificateRefused = true) :
            settings.BackendHandler?.Invoke(route) ?? Backend(route, () => certificateRefused = true)) { Timeout = settings.Timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, route is null ? url : BackendUrl(route, url));
        if (route is not null)
        {
            request.Headers.Host = url.Authority;
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", url.Scheme);
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", url.Authority);
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
        }
        request.Headers.UserAgent.ParseAdd("HomePort");
        if (frameSite is not null && url.Scheme == Uri.UriSchemeHttps)
        {
            // As a browser asks for a page it's about to show in a frame. Apps answer the same frame-ancestors either way (§10.4),
            // but one written before revision 1.0.1 may only send it to frames.
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "iframe");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", frameSite);
        }
        else if (frameSite is null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            // The budget covers the body too: an app trickling it out still ends at the time limit.
            return await read(response, budget.Token);
        }
        catch (Exception exception) when (FrameCheck.IsBlockedAddress(exception))
        {
            return new(default, route is not null ? $"HomePort couldn't reach {url.HostName()} through its gate."
                : url.Scheme == Uri.UriSchemeHttp
                ? "HomePort only docks an http:// app on a private network address, and never one on this computer."
                : "HomePort doesn't contact that address (this computer, link-local or cloud metadata addresses).") { Miss = DockMiss.Unreachable };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(default, route is null ? "The app didn't answer in time." : $"HomePort couldn't reach {url.HostName()} through its gate in time.") { Miss = DockMiss.Unreachable };
        }
        catch (HttpRequestException) when (certificateRefused)
        {
            return new(default, route is null ? "HomePort doesn't trust the app's https certificate." : $"HomePort couldn't reach {url.HostName()} through its gate: it doesn't trust the backend certificate.") { Miss = DockMiss.Unreachable };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            LogUnreachable(logger, url.HostName(), exception.GetType().Name);
            return new(default, route is null ? CouldNotReach : $"HomePort couldn't reach {url.HostName()} through its gate. Check the backend address.") { Miss = DockMiss.Unreachable };
        }
    }

    /// <summary>The body, or null when it's longer than <paramref name="limit"/> bytes (reading stops there).</summary>
    internal static async Task<byte[]?> ReadAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > limit)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    [LoggerMessage(EventId = 1420, Level = LogLevel.Warning, Message = "Dock fetch from {Host} couldn't reach it ({Error})")]
    private static partial void LogUnreachable(ILogger logger, string host, string error);
}

/// <summary>A passed framing check. <see cref="AnySite"/>: the app lets any site show it (a wildcard), worth telling the admin.</summary>
internal sealed record DockFraming(bool AnySite);
