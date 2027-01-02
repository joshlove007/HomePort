using System.Globalization;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;

namespace HomePort.Web.Dock;

/// <summary>
/// "Does this docked app still know HomePort?" An app that removed HomePort from its list (or was set up again) refuses
/// to be framed, which a browser can't tell from one that's down, so js/dock-host.js asks here when no hello came. Only a
/// clear no counts: the app answered, and its own frame-ancestors leave HomePort out. Anybody who sees the tab may ask,
/// so an answer is kept <see cref="KeepFor"/> and everybody asking meanwhile shares one check. The address HomePort is opened
/// at can come from the request, so another one doesn't get a check of its own: it's told <see cref="DockStanding.Unknown"/>.
/// </summary>
internal sealed class DockKnown(DockFetch fetch, TimeProvider time)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private readonly Lock _sync = new();
    private readonly Dictionary<int, Answer> _answers = [];

    private sealed record Answer(string About, string Host, Task<DockStanding> Standing, DateTime Started);

    public async Task<DockStanding> CheckAsync(int tabId, DockApp app, Uri host, CancellationToken cancellationToken)
    {
        if (app.GatedPaused || app.GatedChanged || DockManifest.FromSnapshot(app.Manifest, app.Origin) is not { } manifest)
        {
            return DockStanding.Unknown;
        }

        // Pairing or checking again, or another page: what was known doesn't count any more.
        var about = string.Create(CultureInfo.InvariantCulture, $"{manifest.EmbedUrl}\n{app.Paired:O}\n{app.LastCheck:O}");
        var origin = DockRules.Origin(host);
        Task<DockStanding> standing;
        lock (_sync)
        {
            // In here: whoever waited for an answer to be kept would otherwise seem to come from before it, and ask again.
            var now = time.GetUtcNow().UtcDateTime;
            if (_answers.GetValueOrDefault(tabId) is { } kept && kept.About == about && now - kept.Started < KeepFor && now >= kept.Started)
            {
                if (kept.Host != origin)
                {
                    return DockStanding.Unknown;
                }

                standing = kept.Standing;
            }
            else
            {
                // For everyone who asks meanwhile, so the first one leaving doesn't end it.
                standing = Task.Run(() => AskAsync(app, manifest, host), CancellationToken.None);
                _answers[tabId] = new Answer(about, origin, standing, now);
            }
        }

        return await standing.WaitAsync(cancellationToken);
    }

    private async Task<DockStanding> AskAsync(DockApp app, DockManifest manifest, Uri host)
    {
        var embed = new Uri(manifest.EmbedUrl);
        var check = await fetch.FramingAsync(embed, host, DockSites.SameSite(embed, host), CancellationToken.None);
        return check.Value is not null ? DockStanding.Known : await fetch.ForgotAsync(check, app, manifest, host, CancellationToken.None) ? DockStanding.Forgotten : DockStanding.Unknown;
    }

    /// <summary>
    /// What the last kept check of this tab said, for when the app itself doesn't answer now: it left HomePort out. Only for
    /// the tab's address as it is and for HomePort on <paramref name="host"/>, since an app may allow one address and not another.
    /// </summary>
    public static bool WasForgotten(TabFrameHints hints, Tab tab, DockApp app, Uri host) => app.LastCheckLeftOut && hints.IsBlocked(tab, host);

    /// <summary>
    /// The app said it knows HomePort on <paramref name="host"/>: a check kept from before that says otherwise goes, so the
    /// tab doesn't open with "isn't paired any more" on the next page or another device. Only a check for that same address,
    /// and only while it's still the last one.
    /// </summary>
    public static async Task ForgiveAsync(IServiceProvider services, Tab tab, DockApp app, Uri host, CancellationToken cancellationToken)
    {
        var settings = services.GetRequiredService<SettingsStore>();
        if (!(await TabFrameHints.LoadAsync(settings, cancellationToken)).IsBlocked(tab, host))
        {
            return;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await DockApps.UpdateAsync(db, settings, async apps =>
        {
            if (apps.Apps.GetValueOrDefault(tab.Id) is not { } current || current.LastCheck != app.LastCheck || current.Paired != app.Paired)
            {
                return false;
            }

            (current.LastCheck, current.LastCheckAllowed, current.LastCheckLeftOut) = (now, true, false);
            await TabFrameHints.RecordAsync(db, settings, tab.Id, tab.Url, host, FrameVerdict.Allowed, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary><c>GET</c>: <c>{"state": "known"|"forgotten"|"unknown"}</c> for a docked tab the caller sees, 404 for any other.</summary>
    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/dock/{id:int}/known", async (int id, HttpContext http, DockKnown known, HomePortOptions options) =>
        {
            var menu = await PortalMenu.GetAsync(http);
            if (menu.PortalTabs.FirstOrDefault(tab => tab.Tab.Id == id && tab.Kind == TabKind.Iframe) is not { } tab || menu.DockFor(tab) is not { } dock)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "no-store";
            var host = DockConnect.HostFor(options, new Uri($"{http.Request.Scheme}://{http.Request.Host}"));
            var state = dock.Pause is null ? await known.CheckAsync(id, dock.App, host, http.RequestAborted) : DockStanding.Unknown;
            if (state == DockStanding.Known)
            {
                await ForgiveAsync(http.RequestServices, tab.Tab, dock.App, host, http.RequestAborted);
            }

            return Results.Ok(new { state = state.ToString().ToLowerInvariant() });
        });
}

/// <summary>What a docked app says about HomePort now.</summary>
internal enum DockStanding
{
    /// <summary>It didn't say: it's down or restarting, say.</summary>
    Unknown,
    Known,
    Forgotten,
}
