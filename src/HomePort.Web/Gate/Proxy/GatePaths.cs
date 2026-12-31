using Microsoft.AspNetCore.Http;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What the gate makes of a request's path before the app gets it.</summary>
internal static class GatePaths
{
    // More rounds of decoding than any chain of servers does.
    private const int MaxDecodings = 4;

    /// <summary>
    /// Whether the gate refuses <paramref name="path"/> because it may climb out of the part of the server that is the
    /// app's: the backend address has a path (<c>http://server/books</c>), or the app keeps its prefix. An app that is the
    /// whole server has nothing to climb out of, so its paths go through as they are.
    /// </summary>
    public static bool Refuses(GateRoute route, string? path) =>
        (route.Backend.AbsolutePath != "/" || (route.PathPrefix is not null && !route.StripPathPrefix)) && MayClimb(path);

    /// <summary>
    /// Whether some server could read a <c>..</c> part in <paramref name="path"/> (decoded or not). Dots inside a name
    /// (<c>/a..b</c>) aren't one.
    /// </summary>
    internal static bool MayClimb(string? path)
    {
        for (var round = 0; path is not null && (path.Contains('.') || path.Contains('%')); round++)
        {
            if (path.Split('/', '\\').Any(part => part.Split(';')[0].TrimEnd() == ".."))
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
}
