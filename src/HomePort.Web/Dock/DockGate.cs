using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>The gated trust level (Dock 1.2 §13.7), separate from ordinary cookie-scope warnings.</summary>
internal sealed record DockGateInfo(GatedApp? App, bool Active, string? Problem, bool ForwardAuthOnly, string? Cookies, IReadOnlyList<string> SharedReaders)
{
    public bool Gated => Active && App is not null;
}

internal static class DockGate
{
    public const string Changed = "Whether HomePort's gate serves this app changed. Pair it again before docking it; you can open it in a new window meanwhile.";
    public const string Paused = "HomePort couldn't verify that its gate is in the public path. Docking is paused; open the app in a new window until the proof passes again.";

    /// <summary>The active gated pairing for a gate host, including its tab for the framed sign-in return.</summary>
    internal static async Task<(DockApp App, DockManifest Manifest, Tab Tab)?> PairingAsync(HttpContext http, GateRoute route)
    {
        if (route.PathPrefix is not null)
        {
            return null;
        }

        var services = http.RequestServices;
        var apps = await DockApps.LoadAsync(services.GetRequiredService<SettingsStore>(), http.RequestAborted);
        foreach (var (id, app) in apps.Apps)
        {
            if (!app.Gated || !Uri.TryCreate(app.Origin, UriKind.Absolute, out var origin) ||
                origin.Scheme != Uri.UriSchemeHttps || !origin.IsDefaultPort || GateSettings.NormalizeHostName(origin.HostName()) != route.Host ||
                DockManifest.FromSnapshot(app.Manifest, app.Origin) is not { } manifest)
            {
                continue;
            }

            var tab = await services.GetRequiredService<HomePortDb>().Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, http.RequestAborted);
            if (tab is not null && DockApps.Applies(tab, app))
            {
                return (app, manifest, tab);
            }
        }

        return null;
    }

    public static async Task<DockGateInfo> ReadAsync(IServiceProvider services, Uri app, Uri host, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var name = GateSettings.NormalizeHostName(app.HostName());
        var entry = await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null).ToListAsync(cancellationToken);
        var found = entry.FirstOrDefault(a => GateSettings.NormalizeHostName(a.Host) == name);
        var signin = await settings.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        var forwardOnly = signin.OrganizrCookieOnlyForForwardAuth(services.GetRequiredService<HomePortOptions>());
        var active = found is { Enabled: true } && gate.ProxyEnabled && services.GetRequiredService<GateConfig>().Enabled;
        return Info(app, host, found, entry, active, signin, forwardOnly);
    }

    private static DockGateInfo Info(Uri app, Uri host, GatedApp? found, IReadOnlyList<GatedApp> entry, bool active, SigninSettings signin, bool forwardOnly)
    {
        var readers = entry.Where(a => a.Enabled && a.Id != found?.Id && !a.HostOnlyCookie).Select(a => a.Host).ToList();
        var cookies = found is null || !active ? null : found.ForwardCookies == GateCookieForwarding.OnlyNamed
            ? (found.CookieAllowList.Count == 0 ? "No app cookies (the list is empty)." : string.Join(", ", found.CookieAllowList))
            : "All cookies the browser sends, except HomePort's own credentials.";
        string? problem = null;
        if (active && app.HostName().EndsWith('.'))
        {
            problem = "Gated docking needs the exact gate host without a trailing dot.";
        }
        else if (active && (app.Scheme != Uri.UriSchemeHttps || !app.IsDefaultPort || host.Scheme != Uri.UriSchemeHttps || !DockSites.SameSite(app.HostName(), host.HostName())))
        {
            problem = "Gated docking needs HomePort and the app on the same site, both over https, at exactly the gate host on the default port.";
        }
        else if (active && found is not null)
        {
            if (!found.PreserveHost) problem = "Turn on Send the public host name for this gate app.";
            else if (found.InjectBar) problem = "Turn off the HomePort bar for this gate app.";
            else if (found.Framing != GateFraming.AppDecides) problem = "Set Showing inside HomePort to Let the app decide for this gate app.";
            else if (found.FixHttpRedirects) problem = "Turn off Fix http:// redirects for this gate app.";
            else if (found.PassPortalCookies) problem = "Turn off Pass the Organizr cookie for this gate app.";
            else if (!found.HostOnlyCookie) problem = "Turn on Host-only cookie for this gate app.";
            else if (!forwardOnly) problem = "Set Where the Organizr cookie signs people in to Only for forward auth (or Automatic with a shared cookie domain).";
            else if (!signin.RetireLegacySessionCookie) problem = "Turn on Retire the legacy homeport_session cookie on Admin > Sign-in before pairing a gated app.";
        }

        return new(active ? found : null, active, problem, forwardOnly, cookies, readers);
    }

    public static string? Refusal(DockGateInfo info, DockManifest manifest, bool acknowledged = false)
    {
        if (info.App is null)
        {
            return null;
        }

        if (info.Problem is { } problem)
        {
            return problem;
        }

        if (!manifest.HostGateAllowed)
        {
            return $"{manifest.Name} doesn't allow gated docking (embed.hostGate must be allowed). HomePort's gate already sees everything it shows.";
        }

        if (!acknowledged)
        {
            return $"Acknowledge that HomePort serves {manifest.Name} through its own gate and can see everything it shows; docking adds no separation.";
        }

        return null;
    }

    /// <summary>Whether this pairing may still dock now: a gate status change requires a new pairing, while a setting or inconclusive proof may recover.</summary>
    public static string? Current(DockGateInfo info, DockApp dock)
    {
        if (dock.Gated != info.Gated || dock.GatedChanged)
        {
            return Changed;
        }

        if (dock.Gated && info.Problem is { } problem)
        {
            return problem;
        }

        return dock.GatedPaused ? Paused : null;
    }

    public static async Task<string?> CurrentAsync(IServiceProvider services, DockApp dock, CancellationToken cancellationToken)
    {
        if (dock.GatedChanged)
        {
            return Changed;
        }

        var options = services.GetRequiredService<HomePortOptions>();
        if (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var host))
        {
            return dock.GatedPaused ? Paused : null;
        }

        return Current(await ReadAsync(services, new Uri(dock.Origin), host, cancellationToken), dock);
    }

    /// <summary>One shared gate/settings snapshot for every dock in a portal menu.</summary>
    internal static async Task<Dictionary<int, string>> CurrentManyAsync(IServiceProvider services, IEnumerable<KeyValuePair<int, DockApp>> docks, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, string>();
        var list = docks.ToList();
        if (list.Count == 0)
        {
            return result;
        }

        var options = services.GetRequiredService<HomePortOptions>();
        if (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var host))
        {
            foreach (var (id, dock) in list.Where(entry => entry.Value.GatedChanged || entry.Value.GatedPaused))
            {
                result[id] = dock.GatedChanged ? Changed : Paused;
            }
            return result;
        }

        var config = services.GetRequiredService<GateConfig>();
        if (!config.Enabled && list.All(entry => !entry.Value.Gated && !entry.Value.GatedChanged && !entry.Value.GatedPaused))
        {
            return result;
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var gate = await settings.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var signin = await settings.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        var entries = await services.GetRequiredService<HomePortDb>().GatedApps.AsNoTracking().Where(app => app.PathPrefix == null).ToListAsync(cancellationToken);
        var forwardOnly = signin.OrganizrCookieOnlyForForwardAuth(options);
        foreach (var (id, dock) in list)
        {
            if (dock.GatedChanged)
            {
                result[id] = Changed;
                continue;
            }
            if (!Uri.TryCreate(dock.Origin, UriKind.Absolute, out var app))
            {
                continue;
            }
            var name = GateSettings.NormalizeHostName(app.HostName());
            var found = entries.FirstOrDefault(entry => GateSettings.NormalizeHostName(entry.Host) == name);
            var active = found is { Enabled: true } && gate.ProxyEnabled && config.Enabled;
            if (Current(Info(app, host, found, entries, active, signin, forwardOnly), dock) is { } pause)
            {
                result[id] = pause;
            }
        }
        return result;
    }

    /// <summary>Gate reloads record a serving transition, so turning it off and on cannot revive an old pairing.</summary>
    internal static Task RecordRoutesAsync(HomePortDb db, SettingsStore settings, IEnumerable<string> current, CancellationToken cancellationToken)
    {
        var after = current.ToHashSet(StringComparer.Ordinal);
        return DockApps.UpdateAsync(db, settings, apps =>
        {
            var changed = false;
            foreach (var dock in apps.Apps.Values)
            {
                if (!Uri.TryCreate(dock.Origin, UriKind.Absolute, out var app))
                {
                    continue;
                }

                var host = GateSettings.NormalizeHostName(app.HostName());
                var serving = after.Contains(host);
                if (!dock.GatedChanged && dock.Gated != serving)
                {
                    dock.GatedChanged = true;
                    dock.GatedPaused = true;
                    changed = true;
                }
            }

            return Task.FromResult(changed);
        }, cancellationToken);
    }

    public static string Notice(string name) => $"HomePort serves {name} through its own gate, so HomePort can see everything {name} shows. Docking adds no separation between them.";
}
