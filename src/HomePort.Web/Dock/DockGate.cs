using HomePort.Data;
using HomePort.Web.Admin;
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

    /// <summary>The settings behind <see cref="Problem"/> that HomePort can change itself, all of them; empty when it takes something else.</summary>
    public IReadOnlyList<DockGateFix> Fixes { get; init; } = [];
}

/// <summary>A setting that gated docking needs another way.</summary>
internal enum DockGateSetting
{
    PreserveHost,
    InjectBar,
    Framing,
    FixHttpRedirects,
    PassPortalCookies,
    HostOnlyCookie,
    OrganizrCookieForwardAuthOnly,
    RetireLegacySessionCookie,
}

/// <summary>One change "Fix it" makes: <paramref name="Change"/> says it, and what people notice, in plain words.</summary>
internal sealed record DockGateFix(DockGateSetting Setting, string Problem, string Change);

/// <summary>What "Fix it" changes for the app at <paramref name="App"/>.</summary>
internal sealed record DockGateFixes(Uri App, string Name, IReadOnlyList<DockGateFix> Changes);

internal static class DockGate
{
    public const string Changed = "Whether HomePort's gate serves this app changed. Pair it again before docking it; you can open it in a new window meanwhile.";
    public const string SetUpAgain = "An admin has to set this up again. You can open it in a new window meanwhile.";
    public const string PairAgain = "HomePort's gate serves this app, and it has to pair with HomePort again before it's shown here. An Admin does that on the Tabs page; you can open it in a new window meanwhile.";
    public const string Moved = "This tab was docked through its app on HomePort's gate and opens another address now, so it waits until an Admin pairs it again or undocks it on the Tabs page; you can open it in a new window meanwhile.";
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
        var pairings = (await DockApps.LoadAsync(settings, cancellationToken)).Apps.Where(dock => dock.Value is { Gated: true, GatedChanged: false } &&
            Uri.TryCreate(dock.Value.Origin, UriKind.Absolute, out var origin) && DockRules.Origin(origin) == DockRules.Origin(app)).ToDictionary();
        // Only while its tab still docks it: an entry left behind by a tab that opens another way says nothing.
        var paired = pairings.Count > 0 && (await db.Tabs.AsNoTracking().Where(tab => pairings.Keys.Contains(tab.Id)).ToListAsync(cancellationToken))
            .Any(tab => DockApps.Applies(tab, pairings[tab.Id]));
        return Info(app, host, found, entry, active, signin, forwardOnly, paired);
    }

    // paired: it's docked through the gate already, so it goes on where HomePort took the two for one site at the time.
    private static DockGateInfo Info(Uri app, Uri host, GatedApp? found, IReadOnlyList<GatedApp> entry, bool active, SigninSettings signin, bool forwardOnly, bool paired)
    {
        var readers = entry.Where(a => a.Enabled && a.Id != found?.Id && !a.HostOnlyCookie).Select(a => a.Host).ToList();
        var cookies = found is null || !active ? null : found.ForwardCookies == GateCookieForwarding.OnlyNamed
            ? (found.CookieAllowList.Count == 0 ? "No app cookies (the list is empty)." : string.Join(", ", found.CookieAllowList))
            : "All cookies the browser sends, except HomePort's own credentials.";
        string? problem = null;
        List<DockGateFix> fixes = [];
        if (active && app.HostName().EndsWith('.'))
        {
            problem = "Gated docking needs the exact gate host without a trailing dot.";
        }
        else if (active && (app.Scheme != Uri.UriSchemeHttps || !app.IsDefaultPort || host.Scheme != Uri.UriSchemeHttps ||
            !(DockSites.SameSite(app, host) || (paired && DockSites.LookedLikeOneSite(app.HostName(), host.HostName())))))
        {
            problem = "Gated docking needs HomePort and the app on the same site, both over https, at exactly the gate host on the default port.";
        }
        else if (active && found is not null)
        {
            // Every setting that's in the way, so "Fix it" says and changes them in one go.
            void Needs(bool isSo, DockGateSetting setting, string say, string change)
            {
                if (!isSo)
                {
                    fixes.Add(new(setting, say, change));
                }
            }

            Needs(found.PreserveHost, DockGateSetting.PreserveHost, "Turn on Send the public host name for this gate app.",
                $"Admin > Gate: HomePort tells the app its public name, {found.Host}.");
            Needs(!found.InjectBar, DockGateSetting.InjectBar, "Turn off the HomePort bar for this gate app.",
                $"Admin > Gate: the HomePort bar on {found.Host} goes off. Inside HomePort it isn't needed; in a window of its own the app no longer has it.");
            Needs(found.Framing is GateFraming.AppDecides or GateFraming.AppOrHomePort, DockGateSetting.Framing,
                "Set Showing inside HomePort to Let the app decide, or else only HomePort for this gate app.",
                "Admin > Gate: the app itself decides which sites may show it, instead of the gate. Until it's docked, only HomePort can show pages where the app doesn't say; " +
                "once it's docked, the gate leaves those as the app sends them." +
                (found.ExtraFrameAncestors.Count > 0 ? $" The other sites allowed to embed it ({string.Join(", ", found.ExtraFrameAncestors)}) stop counting wherever the app decides." : string.Empty));
            Needs(!found.FixHttpRedirects, DockGateSetting.FixHttpRedirects, "Turn off Fix http:// redirects for this gate app.",
                "Admin > Gate: HomePort stops correcting http:// redirects from the app.");
            Needs(!found.PassPortalCookies, DockGateSetting.PassPortalCookies, "Turn off Pass the Organizr cookie for this gate app.",
                "Admin > Gate: the app no longer gets people's Organizr cookie.");
            Needs(found.HostOnlyCookie, DockGateSetting.HostOnlyCookie, "Turn on Host-only cookie for this gate app.",
                $"Admin > Gate: {found.Host} gets a sign-in cookie of its own instead of the shared one.");
            Needs(forwardOnly, DockGateSetting.OrganizrCookieForwardAuthOnly,
                "Set Where the Organizr cookie signs people in to Only for forward auth (or Automatic with a shared cookie domain).",
                "Admin > Sign-in: the Organizr cookie only opens apps behind the gate, no longer HomePort itself. Anyone signed in to HomePort with just that cookie signs in again.");
            Needs(signin.RetireLegacySessionCookie, DockGateSetting.RetireLegacySessionCookie,
                "Turn on Retire the legacy homeport_session cookie on Admin > Sign-in before pairing a gated app.",
                "Admin > Sign-in: HomePort stops accepting its old sign-in cookie (homeport_session). Anyone who still has only that one, maybe you, signs in again.");
            problem = fixes.FirstOrDefault()?.Problem;
        }

        return new(active ? found : null, active, problem, forwardOnly, cookies, readers) { Fixes = fixes };
    }

    public static string? Refusal(DockGateInfo info, DockManifest manifest, bool acknowledged = false)
    {
        if (info.App is null)
        {
            return null;
        }

        // Before the settings: changing them wouldn't help.
        if (!manifest.HostGateAllowed)
        {
            return $"{manifest.Name} doesn't allow gated docking (embed.hostGate must be allowed). HomePort's gate already sees everything it shows.";
        }

        if (info.Problem is { } problem)
        {
            return problem;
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
            if (Current(Info(app, host, found, entries, active, signin, forwardOnly, dock.Gated), dock) is { } pause)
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

    /// <summary>
    /// "Fix it" in the tab editor: changes the settings in <paramref name="shown"/>, which the person read first, the way
    /// Admin &gt; Gate and Admin &gt; Sign-in save them. Anything else that came to stand in the way meanwhile isn't changed
    /// unseen. Confirms it's them first, as those pages do. Run inside the caller's write transaction, then reload the gate.
    /// </summary>
    public static async Task<AdminError?> FixAsync(AdminCall call, Uri app, Uri host, IReadOnlyCollection<DockGateSetting> shown, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return DockConnect.AdminsOnly;
        }

        var info = await ReadAsync(call.Services, app, host, cancellationToken);
        if (info.App is not { } entry || info.Problem is null)
        {
            // Fixed elsewhere meanwhile, or not on the gate any more.
            return null;
        }

        if (info.Fixes.Count == 0 || info.Fixes.Any(fix => !shown.Contains(fix.Setting)))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Its settings were changed elsewhere meanwhile. Close this and open it again to see what's needed now.");
        }

        if (await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken) is { } refused)
        {
            return refused;
        }

        var needed = info.Fixes.Select(fix => fix.Setting).ToHashSet();
        if (needed.Any(setting => setting is not (DockGateSetting.OrganizrCookieForwardAuthOnly or DockGateSetting.RetireLegacySessionCookie)))
        {
            var form = GateAdmin.ToForm(entry, (await call.Db.Users.Select(u => u.Id).ToListAsync(cancellationToken)).ToHashSet(),
                (await call.Db.Groups.Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet());
            form.PreserveHost = true;
            form.InjectBar = false;
            // Not plain "Let the app decide": an app that says nothing would be open to any site, for good if it's never docked.
            form.Framing = needed.Contains(DockGateSetting.Framing) ? GateFraming.AppOrHomePort : form.Framing;
            form.FixHttpRedirects = false;
            form.PassPortalCookies = false;
            form.HostOnlyCookie = true;
            if (await GateAdmin.SaveAppAsync(call.Db, call.Caller, call.Time, call.Services.GetRequiredService<HomePortOptions>(), form, (group, token) => call.ConfirmAsync(group, token),
                    call.Services.GetRequiredService<SecretStore>()) is { } invalid)
            {
                return invalid;
            }
        }

        var (forwardOnly, retire) = (needed.Contains(DockGateSetting.OrganizrCookieForwardAuthOnly), needed.Contains(DockGateSetting.RetireLegacySessionCookie));
        if (forwardOnly || retire)
        {
            var settings = call.Services.GetRequiredService<SettingsStore>();
            var signin = await settings.GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
            signin.OrganizrCookieForwardAuthOnly = forwardOnly ? true : signin.OrganizrCookieForwardAuthOnly;
            signin.RetireLegacySessionCookie |= retire;
            var changed = new[] { forwardOnly ? nameof(SigninSettings.OrganizrCookieForwardAuthOnly) : null, retire ? nameof(SigninSettings.RetireLegacySessionCookie) : null };
            AdminAudit.Add(call, "signin.settings", $"Sign-in settings for docking {entry.Host}: {string.Join(", ", changed.OfType<string>())}");
            await settings.SaveAsync(SigninSettings.Section, signin, cancellationToken);
        }

        return null;
    }

    public static string Notice(string name) => $"HomePort serves {name} through its own gate, so HomePort can see everything {name} shows. Docking adds no separation between them.";
}
