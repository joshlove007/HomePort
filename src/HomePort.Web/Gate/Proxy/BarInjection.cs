using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Transforms;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Experimental HomePort bar (docs/gate.md): for apps with <see cref="GateRoute.InjectBar"/> on, appends
/// a script tag for <c>/.homeport/bar.js</c> (absolute, on the page's origin) to pages opened top-level. Only a <c>GET</c> with
/// <c>Sec-Fetch-Dest: document</c> and no <c>Range</c> is a candidate; the backend is asked for an uncompressed answer,
/// and only a <c>200 text/html</c> that isn't a download is changed: decoded if the backend compressed it anyway,
/// streamed through as it arrives (never buffered whole) with the tag after the last byte, without <c>ETag</c> and
/// <c>Content-Length</c>. The app's CSP is never changed: the tag reuses the page's nonce, and a page whose policy
/// wouldn't run a same-origin script is left alone (<c>X-HomePort-Bar: skipped-csp</c>). A page whose policy wouldn't let
/// it fetch the app list from HomePort (<c>connect-src</c>) gets the bar without its launcher, a plain link to HomePort
/// instead (<c>injected-no-launcher</c>).
/// </summary>
internal static class BarInjection
{
    public const string StatusHeader = "X-HomePort-Bar";

    private const string CandidateItem = "homeport:bar-candidate";
    private const string NoTransformItem = "homeport:bar-no-transform";

    // A backend that sends nothing for this long ends the page (as YARP's activity timeout does for proxied bodies).
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(100);

    // Headers describing the backend's exact bytes, which no longer match once the tag is added.
    private static readonly string[] BodyHeaders =
        [HeaderNames.ContentLength, HeaderNames.ContentEncoding, HeaderNames.ETag, HeaderNames.AcceptRanges, HeaderNames.ContentMD5, "Digest", "Content-Digest", "Repr-Digest"];

    public static ValueTask TransformRequestAsync(RequestTransformContext context)
    {
        var http = context.HttpContext;
        if (GateMiddleware.Route(http) is not { InjectBar: true } || !IsTopLevelDocument(http.Request))
        {
            return ValueTask.CompletedTask;
        }

        if (AsksNotToTransform(http.Request))
        {
            http.Items[NoTransformItem] = true;
            return ValueTask.CompletedTask;
        }

        http.Items[CandidateItem] = true;
        var headers = context.ProxyRequest.Headers;
        // An uncompressed page can be streamed and appended to; every other request keeps the browser's encodings.
        headers.Remove(HeaderNames.AcceptEncoding);
        headers.TryAddWithoutValidation(HeaderNames.AcceptEncoding, "identity");
        // The browser's validators may name a copy from before the button was on (or the app's own ETag): a 304 would
        // keep that copy, so the app is asked for the whole page.
        headers.Remove(HeaderNames.IfNoneMatch);
        headers.Remove(HeaderNames.IfModifiedSince);
        return ValueTask.CompletedTask;
    }

    internal static bool IsTopLevelDocument(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) &&
        request.Headers["Sec-Fetch-Dest"].ToString() == "document" &&
        !request.Headers.ContainsKey(HeaderNames.Range);

    private static bool AsksNotToTransform(HttpRequest request) =>
        CacheControlHeaderValue.TryParse(request.Headers.CacheControl.ToString(), out var cacheControl) && cacheControl.NoTransform;

    /// <summary>Runs after the gate's other response transforms: once it writes the body, the headers are sent.</summary>
    public static async ValueTask TransformResponseAsync(ResponseTransformContext context)
    {
        var http = context.HttpContext;
        if (GateMiddleware.Route(http) is not { InjectBar: true } || context.ProxyResponse is not { } upstream)
        {
            return;
        }

        var response = http.Response;
        // Top-level pages get the tag and frames don't (nor requests asking for no-transform), so caches must keep the
        // variants apart. A 304 carries it too: it replaces the cached Vary, which would otherwise lose the split.
        if (upstream.StatusCode == System.Net.HttpStatusCode.NotModified)
        {
            AddVaries(response.Headers);
            return;
        }

        if (upstream.StatusCode != System.Net.HttpStatusCode.OK || !IsHtml(response.ContentType, out var utf16))
        {
            return;
        }

        AddVaries(response.Headers);
        if (http.Items.ContainsKey(NoTransformItem) && !IsAttachment(response.Headers.ContentDisposition))
        {
            response.Headers[StatusHeader] = "skipped-no-transform";
            return;
        }

        if (!http.Items.ContainsKey(CandidateItem) || IsAttachment(response.Headers.ContentDisposition))
        {
            return;
        }

        if (upstream.Headers.CacheControl?.NoTransform == true)
        {
            response.Headers[StatusHeader] = "skipped-no-transform";
            return;
        }

        if (utf16)
        {
            response.Headers[StatusHeader] = "skipped-charset";
            return;
        }

        // The page's public origin (after trusted proxy headers): what its CSP's 'self' means, and where the tag points.
        var origin = $"{http.Request.Scheme}://{http.Request.Host.ToUriComponent()}";
        if (!ScriptAllowed(response.Headers.ContentSecurityPolicy, origin, out var nonce))
        {
            response.Headers[StatusHeader] = "skipped-csp";
            return;
        }

        var encoding = response.Headers.ContentEncoding.ToString().Trim().ToLowerInvariant();
        if (encoding is not ("" or "identity" or "gzip" or "x-gzip" or "br" or "deflate"))
        {
            response.Headers[StatusHeader] = "skipped-encoding";
            return;
        }

        foreach (var header in BodyHeaders)
        {
            response.Headers.Remove(header);
        }

        var launcher = ConnectAllowed(response.Headers.ContentSecurityPolicy, SignInLinks.PortalBase(http) + BarApps.Path, origin);
        var route = GateMiddleware.Route(http)!;
        context.SuppressResponseBody = true;
        // A path-mode app's script sits under its prefix, like the rest of the app.
        await CopyWithTagAsync(http, upstream, encoding, Encoding.UTF8.GetBytes(Tag(nonce, origin + route.PathPrefix, BarScript.Version(route), launcher)), launcher ? "injected" : "injected-no-launcher");
    }

    /// <summary>
    /// A UTF-16 or UTF-32 byte order mark, which overrides the header's charset (HTML's encoding sniffing): an ASCII tag
    /// can't be appended to such a page. <paramref name="start"/> is the page's first (up to) four bytes.
    /// </summary>
    internal static bool HasWideByteOrderMark(ReadOnlySpan<byte> start) =>
        start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ||
        start.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ||
        start.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]);

    private static async Task CopyWithTagAsync(HttpContext http, HttpResponseMessage upstream, string encoding, byte[] tag, string status)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        idle.CancelAfter(IdleTimeout);
        var output = http.Response.Body;
        try
        {
            await using var raw = await upstream.Content.ReadAsStreamAsync(idle.Token);
            await using var body = encoding switch
            {
                "gzip" or "x-gzip" => new GZipStream(raw, CompressionMode.Decompress),
                "br" => new BrotliStream(raw, CompressionMode.Decompress),
                "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
                _ => raw,
            };
            var buffer = new byte[16 * 1024];

            // The first bytes decide (nothing is sent before): a wide byte order mark means the page passes untouched.
            var read = 0;
            int got;
            while (read < 4 && (got = await body.ReadAsync(buffer.AsMemory(read), idle.Token)) > 0)
            {
                read += got;
            }

            var wide = HasWideByteOrderMark(buffer.AsSpan(0, read));
            http.Response.Headers[StatusHeader] = wide ? "skipped-charset" : status;
            while (read > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                await output.FlushAsync(idle.Token);
                idle.CancelAfter(IdleTimeout);
                read = await body.ReadAsync(buffer, idle.Token);
            }

            if (!wide)
            {
                await output.WriteAsync(tag, idle.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
        {
            // Cut the connection so the browser sees a broken page, not a complete one.
            http.Abort();
        }
    }

    /// <summary>
    /// The tag appended to the page, with the page's nonce when its CSP has one. The script's URL is absolute on the page's
    /// own <paramref name="origin"/>: a relative one would follow the page's <c>&lt;base href&gt;</c>, possibly to another site.
    /// <paramref name="version"/> changes with the app's bar settings, so a changed style shows at once despite caching.
    /// Without <paramref name="launcher"/> the bar draws no launcher (the page may not fetch from HomePort).
    /// </summary>
    internal static string Tag(string? nonce, string origin, string version, bool launcher = true)
    {
        var source = WebUtility.HtmlEncode($"{origin}{BarScript.Path}?v={version}");
        var nonceAttribute = nonce is null ? string.Empty : $" nonce=\"{WebUtility.HtmlEncode(nonce)}\"";
        var launcherAttribute = launcher ? string.Empty : " data-homeport-launcher=\"off\"";
        return $"<script src=\"{source}\"{nonceAttribute}{launcherAttribute} async></script>";
    }

    /// <summary>
    /// Whether the enforced CSP (every header value, each possibly holding comma-separated policies) lets the page load a
    /// script from its own <paramref name="origin"/>, and the nonce the tag must carry for that, if any. Every policy has
    /// to allow it: by its nonce (one nonce that all nonce-carrying policies share), or, without
    /// <c>'strict-dynamic'</c>, by <c>'self'</c>, <c>*</c>, the page's scheme or its origin. Hash-only and
    /// <c>'strict-dynamic'</c> policies without a nonce don't. Nothing is ever added to the policy (a nonce would switch
    /// off the app's <c>'unsafe-inline'</c>).
    /// </summary>
    internal static bool ScriptAllowed(StringValues csp, string origin, out string? nonce)
    {
        nonce = null;
        List<string>? shared = null;
        foreach (var policy in csp.SelectMany(value => (value ?? string.Empty).Split(',')))
        {
            if (ScriptSources(policy) is not { } sources)
            {
                continue;
            }

            var nonces = sources.Select(NonceOf).OfType<string>().ToList();
            if (nonces.Count > 0)
            {
                shared = shared is null ? nonces : [.. shared.Intersect(nonces, StringComparer.Ordinal)];
                if (shared.Count == 0)
                {
                    return false;
                }

                continue;
            }

            if (sources.Contains("'strict-dynamic'", StringComparer.OrdinalIgnoreCase) || !sources.Any(source => AllowsOrigin(source, origin)))
            {
                return false;
            }
        }

        nonce = shared?[0];
        return true;
    }

    /// <summary>
    /// Whether every enforced policy lets the page fetch <paramref name="target"/> (the bar's app list on HomePort):
    /// <c>connect-src</c>, else <c>default-src</c>, allows it by <c>*</c>, its scheme, or a host source matching its
    /// host, port and path. <c>'self'</c> never does (HomePort is another origin). Anything unclear counts as blocked: the
    /// bar then just links to HomePort.
    /// </summary>
    internal static bool ConnectAllowed(StringValues csp, string target, string pageOrigin)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var url) || !Uri.TryCreate(pageOrigin, UriKind.Absolute, out var page))
        {
            return false;
        }

        return csp.SelectMany(value => (value ?? string.Empty).Split(','))
            .Select(policy => Sources(policy, "connect-src", "default-src"))
            .All(sources => sources is null || sources.Any(source => SourceAllows(source, url, page)));
    }

    /// <summary>One CSP source expression against a URL other than the page's own (<c>'self'</c> and keywords never match).</summary>
    internal static bool SourceAllows(string source, Uri url, Uri page)
    {
        if (source == "*")
        {
            return url.Scheme is "http" or "https";
        }

        if (source.StartsWith('\''))
        {
            return source.Equals("'self'", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Hosting.SecurityHeaders.Origin(url), Hosting.SecurityHeaders.Origin(page), StringComparison.Ordinal);
        }

        var schemeEnd = source.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0 && source.EndsWith(':'))
        {
            return SchemeMatches(source[..^1], url);
        }

        var scheme = schemeEnd < 0 ? page.Scheme : source[..schemeEnd];
        var rest = schemeEnd < 0 ? source : source[(schemeEnd + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var path = slash < 0 ? string.Empty : Uri.UnescapeDataString(rest[slash..]);
        var authority = slash < 0 ? rest : rest[..slash];
        var colon = authority.LastIndexOf(':');
        var host = (colon < 0 ? authority : authority[..colon]).ToLowerInvariant();
        var port = colon < 0 ? null : authority[(colon + 1)..];
        var target = url.IdnHost.ToLowerInvariant();

        // A bare "*" host only with a scheme ("https://*"), and then only that very scheme: never read more into it.
        var anyHost = host == "*";
        if (anyHost && (schemeEnd < 0 || !scheme.Equals(url.Scheme, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var hostMatches = anyHost || (host.StartsWith("*.", StringComparison.Ordinal) ? target.EndsWith(host[1..], StringComparison.Ordinal) : host == target);
        var portMatches = port switch
        {
            null => url.IsDefaultPort,
            "*" => true,
            _ => int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) &&
                 (number == url.Port || (number == 80 && url.Scheme == "https" && url.Port == 443)),
        };
        var pathMatches = path.Length == 0 || (path.EndsWith('/') ? url.AbsolutePath.StartsWith(path, StringComparison.Ordinal) : url.AbsolutePath == path);
        return SchemeMatches(scheme, url) && hostMatches && portMatches && pathMatches;
    }

    // An http source also allows https (browsers upgrade the match).
    private static bool SchemeMatches(string scheme, Uri url) =>
        scheme.Equals(url.Scheme, StringComparison.OrdinalIgnoreCase) || (scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && url.Scheme == "https");

    /// <summary>The source list that governs <c>&lt;script src&gt;</c> in one policy, or null when it doesn't restrict scripts.</summary>
    private static List<string>? ScriptSources(string policy) => Sources(policy, "script-src-elem", "script-src", "default-src");

    /// <summary>The source list of the first of <paramref name="names"/> one policy has (its fallback order), or null.</summary>
    private static List<string>? Sources(string policy, params string[] names)
    {
        var directives = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var directive in policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = directive.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries);
            // Browsers keep the first of a repeated directive.
            directives.TryAdd(parts[0], [.. parts.Skip(1)]);
        }

        return names.Select(directives.GetValueOrDefault).FirstOrDefault(sources => sources is not null);
    }

    private static string? NonceOf(string source)
    {
        const string prefix = "'nonce-";
        if (source.Length <= prefix.Length + 1 || !source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || source[^1] != '\'')
        {
            return null;
        }

        var value = source[prefix.Length..^1];
        return value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '-' or '_' or '=') ? value : null;
    }

    private static bool AllowsOrigin(string source, string origin)
    {
        if (source == "*" || source.Equals("'self'", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var page))
        {
            return false;
        }

        return source.Equals(page.Scheme + ":", StringComparison.OrdinalIgnoreCase) ||
               source.TrimEnd('/').Equals(origin, StringComparison.OrdinalIgnoreCase) ||
               (page.IsDefaultPort && source.Equals(page.Host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>An HTML page; <paramref name="utf16"/> when its charset isn't ASCII-compatible (the tag can't simply be appended).</summary>
    internal static bool IsHtml(string? contentType, out bool utf16)
    {
        utf16 = false;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var type) || !type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var charset = HeaderUtilities.RemoveQuotes(type.Charset).Value?.Trim() ?? string.Empty;
        utf16 = charset.StartsWith("utf-16", StringComparison.OrdinalIgnoreCase) || charset.StartsWith("utf-32", StringComparison.OrdinalIgnoreCase) ||
                charset.StartsWith("ucs", StringComparison.OrdinalIgnoreCase) || WideCharsetLabels.Contains(charset);
        return true;
    }

    // The WHATWG Encoding Standard's other labels for UTF-16LE and UTF-16BE (browsers decode those pages as UTF-16).
    private static readonly HashSet<string> WideCharsetLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "unicode", "unicodefeff", "unicodefffe", "csunicode", "iso-10646-ucs-2",
    };

    private static bool IsAttachment(StringValues disposition) =>
        ContentDispositionHeaderValue.TryParse(disposition.ToString(), out var value) &&
        value.DispositionType.Equals("attachment", StringComparison.OrdinalIgnoreCase);

    private static void AddVaries(IHeaderDictionary headers)
    {
        AddVary(headers, "Sec-Fetch-Dest");
        AddVary(headers, HeaderNames.CacheControl);
    }

    private static void AddVary(IHeaderDictionary headers, string name)
    {
        var present = headers.Vary.SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries));
        if (!present.Any(existing => existing == "*" || existing.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            headers.Vary = StringValues.Concat(headers.Vary, name);
        }
    }
}
