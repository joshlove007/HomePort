using System.Net;
using HomePort.Data;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Gate;

/// <summary>What the gate would do with one request (Admin &gt; Gate &gt; Try a request).</summary>
internal sealed record GateTrial(bool Allowed, string Verdict, IReadOnlyList<string> Reasons)
{
    /// <summary>What the app's header rules do to it, one line a rule; empty when it isn't let in or there are none.</summary>
    public IReadOnlyList<string> Headers { get; init; } = [];
}

/// <summary>Decides a made-up request the way the gate (or a forward-auth check, while it's off) would, without sending it.</summary>
internal static class GateSimulator
{
    public static GateTrial? Try(
        GateConfig config, UnknownHosts hosts, IReadOnlyList<IPNetwork> trustedProxies, Uri address, ForwardAuthIdentity? caller, IPAddress? from)
    {
        var host = new HostString(address.HostName());
        // Decoded as the gate decodes it, so an encoded slash stays encoded.
        var path = new PathString(Uri.UnescapeDataString(address.AbsolutePath.Replace("%2F", "%252F", StringComparison.OrdinalIgnoreCase)));
        // As GateMiddleware picks it: an app's own host first, else a path-mode app on a name HomePort answers for.
        var route = config.Enabled ? config.Match(host) ?? (hosts.IsKnown(host) ? config.MatchPath(path) : null)
            : config.MatchForwardAuth(address.HostName());
        if (route is null)
        {
            return null;
        }

        var reasons = new List<string>();
        if (!config.Enabled)
        {
            reasons.Add("The built-in gate is off: this is what a forward-auth check with app= decides.");
        }

        var access = config.Enabled ? GatePathRules.Access(route, route.AppPath(path))
            : ForwardAuthEndpoints.PagePath(Target(address)) is { } page ? GatePathRules.Access(route, page)
            : GatePathRules.UnknownPathAccess(route);
        var lan = GateRules.IsLan(from, route.LanNetworks, trustedProxies);
        reasons.Add(lan ? "The address counts as this app's local network." : "The address doesn't count as this app's local network.");
        if (access.Refuses(lan))
        {
            reasons.Add("This page can only be opened from the local network; signing in wouldn't help.");
            return new GateTrial(false, "Refused (403): local network only", reasons);
        }

        if (GatePaths.Refuses(route, config.Enabled ? path.Value : Target(address).Split('?')[0]))
        {
            reasons.Add("The path has a \"..\" part, which could lead out of the app's own folder on its server.");
            return new GateTrial(false, config.Enabled ? "Refused (400): not a path of this app" : "Refused (403): not a path of this app", reasons);
        }

        if (route.Maintenance && config.Enabled)
        {
            reasons.Add("The app is in maintenance, which everyone sees.");
            return new GateTrial(false, "Maintenance page (503)", reasons);
        }

        var needsSignIn = access.NeedsSignIn(lan);
        var allowed = caller is not null && GateRules.IsAllowed(route, caller, access);
        reasons.Add(needsSignIn ? "This page needs sign-in from there." : "This page is open from there, signed in or not.");
        if (needsSignIn && !allowed)
        {
            if (caller is null)
            {
                return new GateTrial(false, "Asked to sign in", reasons);
            }

            reasons.Add($"{caller.Username} isn't in a group (or on an allow list) this page lets in.");
            return new GateTrial(false, "Refused (403): not allowed", reasons);
        }

        if (route.Maintenance)
        {
            reasons.Add("The app is in maintenance: a forward-auth check with maintenance=1 shows the maintenance page instead.");
        }

        if (allowed && route.SendIdentityHeaders && (route.Mode != GateMode.Open || needsSignIn))
        {
            reasons.Add($"The app is told it's {caller!.Username}.");
        }

        // Another proxy doesn't run the rules, so with the gate off there's nothing to show.
        return new GateTrial(true, "Let in", reasons)
        {
            Headers = config.Enabled ? GateHeaderRules.Trial(route, address.Scheme == Uri.UriSchemeHttps, from) : [],
        };
    }

    // The path and query as typed (what another proxy passes on), without the fragment a browser never sends.
    private static string Target(Uri address)
    {
        var text = address.OriginalString.Split('#')[0];
        var start = text.IndexOfAny(['/', '?'], text.IndexOf("://", StringComparison.Ordinal) + 3);
        return start < 0 ? "/" : text[start] == '?' ? "/" + text[start..] : text[start..];
    }
}
