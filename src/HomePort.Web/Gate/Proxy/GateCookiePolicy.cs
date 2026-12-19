using System.Collections.Concurrent;
using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Which of the browser's cookies an app gets (<see cref="GatedApp.ForwardCookies"/>, docs/gate.md "Headers and cookies").
/// With a shared cookie domain every parent-domain cookie (Seerr's <c>connect.sid</c>, other apps' sessions) reaches
/// every gated host; <see cref="GateCookieForwarding.OnlyNamed"/> passes only the names an admin listed. HomePort's own
/// credentials never pass either way (<see cref="GateTransforms.KeptCookies"/>).
/// </summary>
internal static class GateCookiePolicy
{
    public const int MaxNames = 50;
    public const int MaxNameLength = 128;

    /// <summary>Whether <paramref name="name"/> is on <paramref name="allowList"/>: exactly, or under an entry ending in <c>*</c>.</summary>
    public static bool IsNamed(string name, IReadOnlyList<string> allowList)
    {
        foreach (var entry in allowList)
        {
            if (entry.EndsWith('*') ? name.StartsWith(entry[..^1], StringComparison.Ordinal) : name.Equals(entry, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The allow list as the admin typed it (commas, spaces or lines), once each, at most <see cref="MaxNames"/>. Also
    /// returns why the first bad entry was refused: not a cookie name, a lone <c>*</c>, or one of HomePort's own
    /// credentials (which never pass; the Organizr cookie has its own switch).
    /// </summary>
    public static (List<string> Names, string? Problem) Parse(string? text)
    {
        var names = new List<string>();
        foreach (var entry in GateRules.SplitList(text))
        {
            var name = entry.EndsWith('*') ? entry[..^1] : entry;
            if (name.Length == 0 || !IsCookieName(name) || entry.Length > MaxNameLength)
            {
                return (names, $"Not a cookie name: {entry}. Use names like SonarrAuth or connect.sid; a name may end in * to cover every cookie starting with it.");
            }

            if (GateTransforms.CredentialKind(name, antiforgeryCookie: null, includeCompat: true) is not null)
            {
                return (names, $"{entry} is one of HomePort's own cookies, which apps never get. For the Organizr cookie use \"Pass the Organizr cookie\".");
            }

            names.Add(entry);
        }

        return names.Count > MaxNames ? (names, $"List at most {MaxNames} cookie names.") : (names, null);
    }

    /// <summary>A cookie name as RFC 6265 allows it (an HTTP token).</summary>
    internal static bool IsCookieName(string name) =>
        name.Length is > 0 and <= MaxNameLength && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal));
}

/// <summary>
/// The names of the cookies each app set recently (from its <c>Set-Cookie</c> answers, never values), so Admin > Gate
/// can suggest what an app needs before an admin switches it to <see cref="GateCookieForwarding.OnlyNamed"/>. In memory,
/// at most <see cref="MaxPerApp"/> names per configured app.
/// </summary>
internal sealed class GateAppCookies
{
    public const int MaxPerApp = 20;

    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _names = new();

    public void Record(int appId, string name)
    {
        if (!GateCookiePolicy.IsCookieName(name))
        {
            return;
        }

        var names = _names.GetOrAdd(appId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        if (names.Count < MaxPerApp)
        {
            names.TryAdd(name, 0);
        }
    }

    public IReadOnlyList<string> Seen(int appId) =>
        _names.TryGetValue(appId, out var names) ? [.. names.Keys.Order(StringComparer.Ordinal)] : [];
}
