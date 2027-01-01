using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Transforms;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What the gate makes of a request's path before the app gets it.</summary>
internal static partial class GatePaths
{
    // More rounds of decoding than any chain of servers does.
    private const int MaxDecodings = 4;

    /// <summary>
    /// Whether the gate refuses <paramref name="path"/> because it may climb out of the part of the server that is the
    /// app's: the backend address has a path (<c>http://server/books</c>), or the app keeps its prefix. An app that is the
    /// whole server has nothing to climb out of, so its paths go through as they are.
    /// </summary>
    public static bool Refuses(GateRoute route, string? path) => HasFolder(route) && MayClimb(path);

    /// <summary>Whether the app is only a part of its server.</summary>
    internal static bool HasFolder(GateRoute route) =>
        route.Backend.AbsolutePath != "/" || (route.PathPrefix is not null && !route.StripPathPrefix);

    /// <summary>
    /// Whether some server could read a <c>..</c> part in <paramref name="path"/> (decoded or not). Dots inside a name
    /// (<c>/a..b</c>) aren't one. Control characters and spaces around them don't count, since servers may drop those.
    /// </summary>
    internal static bool MayClimb(string? path)
    {
        for (var round = 0; path is not null && (path.Contains('.') || path.Contains('%')); round++)
        {
            if (path.Split('/', '\\').Any(part => string.Concat(part.Split(';')[0].Where(c => !char.IsControl(c))).Trim() == ".."))
            {
                return true;
            }

            var decoded = Uri.UnescapeDataString(path);
            if (round == MaxDecodings || decoded == path)
            {
                return false;
            }

            path = decoded;
        }

        return false;
    }

    /// <summary>
    /// Passes an encoded slash on as the browser sent it (<c>/api/queues/%2F/orders</c>, <c>/@scope%2Fname</c>). The server
    /// leaves it in the decoded path, where it can't be told from a typed <c>%252F</c>, so YARP would encode its <c>%</c>
    /// again. Every other path is YARP's to send.
    /// </summary>
    public static void KeepEncodedSlashes(RequestTransformContext context)
    {
        if (context.Path.Value?.Contains("%2F", StringComparison.OrdinalIgnoreCase) == true &&
            Encoded(context.HttpContext.Request, context.Path.Value) is { } path)
        {
            context.ProxyRequest.RequestUri = new Uri(context.DestinationPrefix.TrimEnd('/') + path + context.Query.QueryString.ToUriComponent(), UriKind.Absolute);
        }
    }

    /// <summary>
    /// <paramref name="path"/>, the last part of the request's decoded path, encoded with its slashes as they were sent; null
    /// when what was sent doesn't lead to that path.
    /// </summary>
    private static string? Encoded(HttpRequest request, string path)
    {
        if (request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget is not ['/', ..] sent)
        {
            return null;
        }

        // The same steps as the server's: decode, then resolve the dots.
        var sentParts = sent.Split('?')[0][1..].Split('/');
        var parts = new List<(string Decoded, string Encoded)>(sentParts.Length);
        for (var i = 0; i < sentParts.Length; i++)
        {
            var pieces = EncodedSlash().Split(sentParts[i]);
            var decoded = string.Concat(pieces.Select(Decode));
            if (decoded is "." or "..")
            {
                if (decoded == ".." && parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                if (i == sentParts.Length - 1)
                {
                    parts.Add((string.Empty, string.Empty));
                }

                continue;
            }

            parts.Add((decoded, string.Concat(pieces.Select(piece => IsEncodedSlash(piece) ? piece : NotInPaths().Replace(Decode(piece), match => Uri.EscapeDataString(match.Value))))));
        }

        var whole = string.Concat(parts.Select(part => "/" + part.Decoded));
        return whole == request.PathBase.Value + request.Path.Value && whole.EndsWith(path, StringComparison.Ordinal)
            ? string.Concat(parts.TakeLast(path.Count(c => c == '/')).Select(part => "/" + part.Encoded))
            : null;

        static bool IsEncodedSlash(string piece) => piece.Equals("%2F", StringComparison.OrdinalIgnoreCase);
        static string Decode(string piece) => IsEncodedSlash(piece) ? piece : Uri.UnescapeDataString(piece);
    }

    // In a group, so a split keeps it.
    [GeneratedRegex("(%2[Ff])")]
    private static partial Regex EncodedSlash();

    // What YARP escapes in a path too.
    [GeneratedRegex(@"[^A-Za-z0-9\-._~!$&'()*+,;=:@]+")]
    private static partial Regex NotInPaths();
}
