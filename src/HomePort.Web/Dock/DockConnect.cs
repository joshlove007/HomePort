using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>
/// The admin side of docking an app (protocol §10, §11.4): finding its manifest, pairing, the framing check that proves
/// it, and saving the docked tab. Admins only; every fetch is rate-limited with the frame checks and audited (host and
/// port only).
/// </summary>
internal static class DockConnect
{
    public static readonly AdminError AdminsOnly = new(StatusCodes.Status403Forbidden, "Only Admins can dock apps.");

    /// <summary>
    /// The address HomePort pairs as (its origin is <c>host_origin</c>): <c>HomePort__PublicUrl</c> when set, else the
    /// address the admin is using.
    /// </summary>
    public static Uri HostFor(HomePortOptions options, Uri current) =>
        Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var configured) ? new Uri(DockRules.Origin(configured) + "/") : new Uri(DockRules.Origin(current) + "/");

    /// <summary>Fetches and checks the manifest for the app at <paramref name="address"/>.</summary>
    public static async Task<DockFetchResult<DockManifest>> FindAsync(IServiceProvider services, CurrentUser caller, string? address, Uri host, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return new(null, AdminsOnly.Message);
        }

        if (!FrameCheck.IsCheckableUrl(address, out var url) || address!.Contains('{', StringComparison.Ordinal))
        {
            return new(null, "Enter the app's own address, such as https://ship.example.com, without variables.");
        }

        if (await DockSites.RefusalAsync(services, url, host, cancellationToken) is { } refusal)
        {
            return new(null, refusal);
        }

        if (!services.GetRequiredService<FrameCheckGate>().TryStart(admin.Id!.Value))
        {
            return new(null, FrameCheckGate.LimitMessage);
        }

        var result = await services.GetRequiredService<DockFetch>().ManifestAsync(url, host, cancellationToken);
        if (result.Value is { } manifest && !manifest.SupportedVersions.Intersect(DockGrants.Versions).Any())
        {
            result = new(null, $"This app speaks Dock version {string.Join(", ", manifest.SupportedVersions)}, and HomePort speaks version 1.") { Miss = DockMiss.Broken };
        }

        // Only for an app that can dock at all: nobody should change settings for one that can't. One that doesn't allow
        // gated docking is shown, with that as the reason (DockGate.Refusal).
        if (result.Value is { HostGateAllowed: true } gated && await DockGate.ReadAsync(services, new Uri(gated.Origin), host, cancellationToken) is { App: not null, Problem: { } problem } gate)
        {
            result = new(null, problem) { GateProblem = true, GateFixes = gate.Fixes.Count == 0 ? null : new(new Uri(gated.Origin), gated.Name, gate.Fixes) };
        }

        Audit(services, admin, "tab.dock.manifest", $"Dock manifest from {Target(url)}: {(result.Value is null && !result.GateProblem ? "refused" : "ok")}");
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    /// <summary>The manifest's PNG icon, stored through HomePort's own image checks, as a tab icon reference; null if there's none.</summary>
    public static async Task<string?> CopyIconAsync(IServiceProvider services, DockManifest manifest, Uri host, CancellationToken cancellationToken)
    {
        var bytes = await services.GetRequiredService<DockFetch>().IconAsync(manifest, host, cancellationToken);
        if (bytes is null || IconFiles.Sniff(bytes) != ".png" || !Users.Avatars.ImageCheck.IsWellFormed(bytes, ".png"))
        {
            return null;
        }

        using var stream = new MemoryStream(bytes);
        return await IconFiles.SaveAsync(services.GetRequiredService<HomePortOptions>(), stream, cancellationToken);
    }

    /// <summary>
    /// Starts pairing (protocol §10.2): checks the tab as it would be saved, stores the pairing with a fresh
    /// <c>state</c>, and returns the app's approval page to open at the top level.
    /// </summary>
    /// <param name="extra">Gets the <c>state</c> and says what else to ask for in the same start (<see cref="Connect.ShipConnect"/>).</param>
    public static async Task<(string? Url, string? Error)> StartAsync(IServiceProvider services, CurrentUser caller, Uri host, DockManifest manifest, DockRequest request,
        Tab draft, Confirmation confirmation, CancellationToken cancellationToken, Func<string, IReadOnlyList<(string Name, string Value)>>? extra = null)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return (null, AdminsOnly.Message);
        }

        if (manifest.PairingPath is null)
        {
            return (null, $"{manifest.Name} has no pairing page. Ask its admin to add HomePort by hand, then use \"Already allowed\".");
        }

        var db = services.GetRequiredService<HomePortDb>();
        var copy = CopyOf(draft);
        copy.Name = copy.Name.Trim();
        copy.Url = manifest.EmbedUrl;
        if (await TabRules.ValidateAsync(db, copy, cancellationToken) is { } invalid)
        {
            return (null, invalid.Message);
        }

        if (await DockSites.RefusalAsync(services, new Uri(manifest.Origin), host, cancellationToken) is { } refusal)
        {
            return (null, refusal);
        }

        var gate = await DockGate.ReadAsync(services, new Uri(manifest.Origin), host, cancellationToken);
        if (DockGate.Refusal(gate, manifest, request.GatedAcknowledged) is { } gatedRefusal)
        {
            return (null, gatedRefusal);
        }
        request = request with { Gated = gate.Gated };

        if (gate.Gated && !services.GetRequiredService<FrameCheckGate>().TryStart(admin.Id!.Value))
        {
            return (null, FrameCheckGate.LimitMessage);
        }
        if (gate.Gated && await ProofAsync(services, new Uri(manifest.Origin), cancellationToken) is { } proof)
        {
            if (draft.Id != 0)
            {
                await PauseAsync(services, draft.Id, proof == DockGate.Changed, cancellationToken);
            }
            return (null, proof);
        }

        if (await DockApps.ConflictAsync(db, services.GetRequiredService<SettingsStore>(), manifest, draft.Id, cancellationToken) is { } conflict)
        {
            return (null, conflict);
        }

        if (!request.Gated && (await DockSites.ReachingCookiesAsync(services, new Uri(manifest.Origin).HostName(), cancellationToken)).Any(c => c.SignIn) && !request.WeakerIsolationAccepted)
        {
            return (null, "Tick the box accepting that the app receives HomePort's sign-in first.");
        }

        if (await ConfirmAsync(services, admin, confirmation, cancellationToken) is { } unconfirmed)
        {
            return (null, unconfirmed.Message);
        }

        // Kept as the editor had it, for going back there (its address isn't always the page the app is shown at).
        copy.Url = draft.Url;
        var state = services.GetRequiredService<DockPairing>().Start(admin, host, manifest, request, copy, connect: extra is not null);
        Audit(services, admin, "tab.dock.start", $"Started pairing tab {copy.Name} with {manifest.Origin}: {DockRules.Join(request.Capabilities)}");
        await db.SaveChangesAsync(cancellationToken);
        return (DockPairing.PairingUrl(host, manifest, request, state, extra?.Invoke(state)), null);
    }

    /// <summary>
    /// The end of a pairing (protocol §10.4): grants only what was asked for and came back, and saves the docked tab only
    /// once the framing check passes. <paramref name="returned"/> is the app's space-separated <c>capabilities</c>, and
    /// <paramref name="returnedSurfaces"/> its <c>surfaces</c> (1.1). The pairing is used up once the tab is docked: when
    /// the app didn't answer, or anything else went wrong on the way, it can be tried again
    /// (<see cref="DockOutcome.CanRetry"/>). One try at a time, which is limit enough: these don't count as address checks.
    /// </summary>
    public static async Task<DockOutcome> FinishAsync(IServiceProvider services, CurrentUser caller, string? state, string? result, string? returned,
        string? returnedSurfaces, CancellationToken cancellationToken, string? gated = null, bool connect = false)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return DockOutcome.Failed(AdminsOnly.Message);
        }

        var pairing = services.GetRequiredService<DockPairing>();
        if (pairing.Look(state, admin).Pending is { } asked && asked.Connect != connect)
        {
            return DockOutcome.Failed(ConnectsElsewhere);
        }

        var (turn, pending) = pairing.Begin(state, admin);
        if (turn != DockTurn.Open || pending is null)
        {
            return turn == DockTurn.Busy
                ? DockOutcome.Failed("HomePort is already finishing this pairing. Give it a moment, then try again.") with { CanRetry = true }
                : DockOutcome.Failed(turn switch
                {
                    DockTurn.Done => $"This pairing was already used: {pending!.Manifest.Name} was docked as the tab {pending.Draft.Name}.",
                    DockTurn.Over => "This pairing has expired. Start again from the tab.",
                    _ => "This pairing has expired or was already used. Start again from the tab.",
                });
        }

        var end = DockTurn.Open;
        try
        {
            var outcome = await FinishAsync(services, admin, pending, result, returned, returnedSurfaces, gated, cancellationToken);
            end = outcome.Succeeded ? DockTurn.Done : outcome.CanRetry ? DockTurn.Open : DockTurn.Over;
            return outcome;
        }
        finally
        {
            pairing.End(pending, end);
        }
    }

    public const string ConnectsElsewhere = "This belongs to connecting the app, which saves the tab itself once everything is checked. Go on there.";

    private static async Task<DockOutcome> FinishAsync(IServiceProvider services, CurrentUser admin, PendingDock pending, string? result, string? returned,
        string? returnedSurfaces, string? gated, CancellationToken cancellationToken)
    {
        if (result != "allowed")
        {
            return DockOutcome.Failed(result == "denied"
                ? $"{pending.Manifest.Name}'s admin didn't approve it. Nothing was changed."
                : $"{pending.Manifest.Name} couldn't finish pairing. Nothing was changed.");
        }

        if ((gated == "1") != pending.Request.Gated)
        {
            return DockOutcome.Failed("The app didn't acknowledge the same gated trust level HomePort asked for. Nothing was changed.");
        }

        var approved = DockRules.Tokens(returned);
        var grants = pending.Request.Capabilities.Where(approved.Contains).ToList();
        // An allowed return without surfaces grants none (§10.4).
        var surfaces = grants.Contains("surfaces") ? pending.Request.Surfaces.Where(DockRules.Tokens(returnedSurfaces).Contains).ToList() : [];
        var request = pending.Request with { Capabilities = grants, Surfaces = surfaces };
        // A copy for each try: saving gives a new tab its ID, also when it's rolled back afterwards.
        var outcome = await SaveAsync(services, admin, pending.Host, pending.Manifest, request, CopyOf(pending.Draft), manual: false, cancellationToken);
        if (!outcome.Succeeded)
        {
            return outcome with { CanRetry = !outcome.StartAgain };
        }

        var declined = pending.Request.Capabilities.Except(grants).ToList();
        var declinedSurfaces = grants.Contains("surfaces") ? pending.Request.Surfaces.Except(surfaces).ToList() : [];
        return outcome with
        {
            Message = $"{pending.Manifest.Name} is docked. It can: {Labels(grants) ?? "show its pages here"}." +
                      (declined.Count > 0 ? $" Its admin said no to: {Labels(declined)}." : null) +
                      (declinedSurfaces.Count > 0 ? $" Its admin said no to these cards: {SurfaceLabels(declinedSurfaces)}." : null) + " " + outcome.Message,
        };
    }

    private static string? Labels(List<string> tokens) =>
        tokens.Count == 0 ? null : string.Join(", ", DockGrants.Capabilities.Where(c => tokens.Contains(c.Token)).Select(c => c.Label));

    private static string SurfaceLabels(List<string> names) => string.Join(", ", DockGrants.Surfaces.Where(c => names.Contains(c.Token)).Select(c => c.Label));

    /// <summary>
    /// Manual pairing (protocol §10.8): the app's admin already added HomePort by hand, so only the framing check runs.
    /// </summary>
    public static async Task<DockOutcome> ConnectManuallyAsync(IServiceProvider services, CurrentUser caller, Uri host, DockManifest manifest, DockRequest request,
        Tab draft, Confirmation confirmation, CancellationToken cancellationToken) =>
        await AdminAsync(services, caller, cancellationToken) is not { } admin
            ? DockOutcome.Failed(AdminsOnly.Message)
            : await ConfirmAsync(services, admin, confirmation, cancellationToken) is { } unconfirmed
            ? DockOutcome.Failed(unconfirmed.Message)
            : await SaveAsync(services, admin, host, manifest, request, draft, manual: true, cancellationToken);

    /// <summary>
    /// Every new connection asks the Admin to confirm it's them, before the app's own page opens: a docked app can get
    /// HomePort's sign-in cookie (on a shared cookie domain), what people type in the search, and cards inside HomePort's
    /// pages, a password card among them. What it gets afterwards only shrinks without pairing again.
    /// </summary>
    public static Task<AdminError?> ConfirmAsync(IServiceProvider services, CurrentUser caller, Confirmation confirmation, CancellationToken cancellationToken) =>
        (AdminCall.ForPage(services, caller) with { Confirmation = confirmation }).ConfirmAsync(ConfirmGroup.Apps, cancellationToken);

    /// <summary>"Check again": the framing check for a docked tab; a refusal is remembered on the tab's pane.</summary>
    public static async Task<DockOutcome> CheckAgainAsync(IServiceProvider services, CurrentUser caller, int tabId, Uri host, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return DockOutcome.Failed(AdminsOnly.Message);
        }

        if (await DockApps.FindAsync(settings, tabId, cancellationToken) is not { } dock ||
            await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tabId, cancellationToken) is not { } tab ||
            DockManifest.FromSnapshot(dock.Manifest, dock.Origin) is not { } manifest)
        {
            return DockOutcome.Failed("This tab isn't docked any more.");
        }

        if (await DockSites.RefusalAsync(services, new Uri(manifest.Origin), host, cancellationToken) is { } refusal)
        {
            return DockOutcome.Failed(refusal);
        }

        var gate = await DockGate.ReadAsync(services, new Uri(dock.Origin), host, cancellationToken);
        if (dock.Gated != gate.Gated || dock.GatedChanged)
        {
            await PauseAsync(services, tabId, changed: true, cancellationToken);
            return DockOutcome.Failed(DockGate.Changed);
        }

        if (dock.Gated)
        {
            if (gate.Problem is { } problem)
            {
                await PauseAsync(services, tabId, changed: false, cancellationToken);
                return DockOutcome.Failed(problem);
            }

            if (!services.GetRequiredService<FrameCheckGate>().TryStart(admin.Id!.Value))
            {
                return DockOutcome.Failed(FrameCheckGate.LimitMessage);
            }
            if (await ProofAsync(services, new Uri(dock.Origin), cancellationToken) is { } proof)
            {
                await PauseAsync(services, tabId, changed: proof == DockGate.Changed, cancellationToken);
                return DockOutcome.Failed(proof);
            }
        }

        var check = await FramingAsync(services, admin, host, manifest, cancellationToken, quota: dock.Gated);
        if (check.Error == FrameCheckGate.LimitMessage)
        {
            return DockOutcome.Failed(check.Error);
        }
        if (check.Value is null && !check.Refused)
        {
            // No usable answer (a timeout, an address HomePort can't reach): that says nothing about what browsers see.
            if (dock.Gated)
            {
                await PauseAsync(services, tabId, changed: false, cancellationToken);
            }
            return DockOutcome.Failed(check.Error!);
        }

        var forgot = await services.GetRequiredService<DockFetch>().ForgotAsync(check, dock, manifest, host, cancellationToken);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await DockApps.UpdateAsync(db, settings, apps =>
        {
            if (apps.Apps.GetValueOrDefault(tabId) is { } current)
            {
                current.LastCheck = now;
                current.LastCheckAllowed = check.Value is not null;
                current.LastCheckLeftOut = forgot;
                if (current.Gated && check.Value is not null)
                {
                    current.GatedPaused = false;
                }
            }

            return Task.FromResult(true);
        }, cancellationToken);
        // Against the page that was checked: if the tab's address changed meanwhile, the hint doesn't apply to it.
        await TabFrameHints.RecordAsync(db, settings, tabId, manifest.EmbedUrl, host, check.Value is null ? FrameVerdict.Blocked : FrameVerdict.Allowed, cancellationToken);
        return check.Value is null ? DockOutcome.Failed(check.Error!) : DockOutcome.Done(tabId, Allowed(manifest.Name, check.Value));
    }

    /// <summary>Undocks a tab: it stays, as an ordinary tab showing the same address.</summary>
    public static async Task<AdminError?> UndockAsync(IServiceProvider services, CurrentUser caller, int tabId, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return AdminsOnly;
        }

        await DockApps.UpdateAsync(db, services.GetRequiredService<SettingsStore>(), apps =>
        {
            if (!apps.Apps.Remove(tabId, out var dock))
            {
                return Task.FromResult(false);
            }

            Audit(services, admin, "tab.dock.remove", $"Undocked tab {DockRules.Number(tabId)} from {dock.Origin}");
            return Task.FromResult(true);
        }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>A withdrawn gated permission ends docking immediately and leaves a new-window fallback.</summary>
    public static async Task<bool> WithdrawIfNeededAsync(IServiceProvider services, CurrentUser caller, int tabId, DockManifest fresh, CancellationToken cancellationToken)
    {
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return false;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        var dock = await DockApps.FindAsync(settings, tabId, cancellationToken);
        if (dock is not { Gated: true } || fresh.Origin != dock.Origin ||
            DockManifest.FromSnapshot(dock.Manifest, dock.Origin) is not { } old || !new DockUpdate(old, fresh).GatedWithdrawn)
        {
            return false;
        }

        await AdminWrite.RunAsync(db, async () =>
        {
            if (await db.Tabs.FindAsync([tabId], cancellationToken) is { } tab)
            {
                tab.Type = TabType.NewWindow;
                tab.SameWindow = false;
                await db.SaveChangesAsync(cancellationToken);
            }
            await DockApps.UpdateAsync(db, settings, apps => Task.FromResult(apps.Apps.Remove(tabId)), cancellationToken);
            Audit(services, admin, "tab.dock.remove", $"Gated docking withdrawn for tab {DockRules.Number(tabId)} from {dock.Origin}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return true;
    }

    /// <summary>
    /// Takes a newer manifest for a docked tab that needs no new approval (see <see cref="DockUpdate"/>): its grants
    /// narrow to what the app still offers, and the tab follows a new embed path once that page passes the framing check.
    /// A new embed path asks the Admin to confirm it's them, as a new connection does.
    /// </summary>
    public static async Task<AdminError?> UseManifestAsync(IServiceProvider services, CurrentUser caller, int tabId, DockManifest fresh, Uri host,
        Confirmation confirmation, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin)
        {
            return AdminsOnly;
        }

        // The pairing's proof covered the page the tab opened; a new one needs its own.
        var current = await DockApps.FindAsync(settings, tabId, cancellationToken);
        if (await WithdrawIfNeededAsync(services, caller, tabId, fresh, cancellationToken))
        {
            return null;
        }
        var moved = current is not null && DockManifest.FromSnapshot(current.Manifest, current.Origin)?.EmbedPath != fresh.EmbedPath;
        if (moved && await ConfirmAsync(services, admin, confirmation, cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        if (moved && (await FramingAsync(services, admin, host, fresh, cancellationToken)) is { Value: null } refused)
        {
            return new AdminError(StatusCodes.Status409Conflict, refused.Error!);
        }

        var icons = current is not null && HasSections(current) ? await DockIcons.CopyAsync(services, fresh, current, host, cancellationToken) : [];
        AdminError? error = null;
        await AdminWrite.RunAsync(db, async () =>
        {
            await DockApps.UpdateAsync(db, settings, async apps =>
            {
                if (apps.Apps.GetValueOrDefault(tabId) is not { } dock || await db.Tabs.FindAsync([tabId], cancellationToken) is not { } tab ||
                    DockManifest.FromSnapshot(dock.Manifest, dock.Origin) is not { } old || fresh.Origin != dock.Origin)
                {
                    error = new AdminError(StatusCodes.Status404NotFound, "This tab isn't docked any more.");
                    return false;
                }

                if (new DockUpdate(old, fresh).DifferentApp)
                {
                    error = new AdminError(StatusCodes.Status409Conflict, "This address now serves another app (its id changed). Undock the tab first, then dock it again.");
                    return false;
                }

                if (new DockUpdate(old, fresh).NeedsApproval)
                {
                    error = new AdminError(StatusCodes.Status409Conflict, "The new manifest asks for more, so it needs pairing again.");
                    return false;
                }

                var before = new DockApp { Origin = dock.Origin, Manifest = dock.Manifest, HeldLinks = dock.HeldLinks, ShownLinks = dock.ShownLinks };
                dock.Manifest = fresh.Json;
                dock.SectionIcons = icons;
                dock.ManifestBase = fresh.Base ?? dock.ManifestBase;
                dock.ManifestFetched = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
                dock.Grants = DockRules.Join(DockRules.Tokens(dock.Grants).Where(fresh.Capabilities.Contains));
                dock.Permissions = DockRules.Join(DockGrants.Known(DockRules.Tokens(dock.Permissions), DockGrants.Permissions).Where(fresh.Permissions.Contains));
                dock.Sandbox = DockRules.Join(DockRules.Tokens(dock.Sandbox).Where(fresh.Sandbox.Contains));
                dock.Surfaces = DockRules.Join(DockRules.Tokens(dock.Surfaces).Where(fresh.Surfaces.Select(s => s.Name).Contains));
                DockHeldLinks.Note(before, dock, fresh);
                tab.Url = fresh.EmbedUrl;
                if (moved)
                {
                    dock.LastCheck = dock.ManifestFetched;
                    dock.LastCheckAllowed = true;
                    dock.LastCheckLeftOut = false;
                }

                Audit(services, admin, "tab.dock.update", $"Updated the Dock manifest of tab {DockRules.Number(tabId)} from {dock.Origin}");
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }, cancellationToken);
            if (error is null && moved)
            {
                await TabFrameHints.RecordAsync(db, settings, tabId, fresh.EmbedUrl, host, FrameVerdict.Allowed, cancellationToken);
            }

            return error;
        }, cancellationToken);
        return error;
    }

    /// <summary>
    /// "Check for updates" with the same manifest: copies the section icons again, since their files may have changed (or
    /// the app was docked before HomePort showed them). Whether anything changed.
    /// </summary>
    public static async Task<bool> RefreshIconsAsync(IServiceProvider services, CurrentUser caller, int tabId, DockManifest fresh, Uri host, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        if (await AdminAsync(services, caller, cancellationToken) is not { } admin ||
            await DockApps.FindAsync(settings, tabId, cancellationToken) is not { } current ||
            current.Origin != fresh.Origin || current.Manifest != fresh.Json || !HasSections(current))
        {
            return false;
        }

        var icons = await DockIcons.CopyAsync(services, fresh, current, host, cancellationToken);
        var changed = false;
        await AdminWrite.RunAsync(db, async () =>
        {
            await DockApps.UpdateAsync(db, settings, apps =>
            {
                changed = apps.Apps.GetValueOrDefault(tabId) is { } dock && dock.Origin == fresh.Origin && dock.Manifest == fresh.Json &&
                    (dock.SectionIcons.Count != icons.Count || icons.Any(icon => dock.SectionIcons.GetValueOrDefault(icon.Key) != icon.Value));
                if (changed)
                {
                    apps.Apps[tabId].SectionIcons = icons;
                }

                return Task.FromResult(changed);
            }, cancellationToken);
            if (changed)
            {
                Audit(services, admin, "tab.dock.update", $"Updated the section icons of tab {DockRules.Number(tabId)} from {fresh.Origin}");
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }, cancellationToken);
        return changed;
    }

    private static bool HasSections(DockApp dock) => DockRules.Tokens(dock.Grants).Contains("sections");

    /// <summary>The checks of <see cref="FinishAsync"/> and manual pairing: framing first, then the tab and its Dock entry in one transaction.</summary>
    private static async Task<DockOutcome> SaveAsync(IServiceProvider services, CurrentUser admin, Uri host, DockManifest manifest, DockRequest request, Tab draft,
        bool manual, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        if (await DockSites.RefusalAsync(services, new Uri(manifest.Origin), host, cancellationToken) is { } refusal)
        {
            return DockOutcome.Failed(refusal);
        }

        var gate = await DockGate.ReadAsync(services, new Uri(manifest.Origin), host, cancellationToken);
        // First: an app that got behind the gate meanwhile would otherwise be asked for a tick this pairing can't give any more.
        if (gate.Gated != request.Gated && !manual)
        {
            return DockOutcome.Failed("Whether HomePort's gate serves this app changed during pairing, so it has to be paired again.") with { StartAgain = true };
        }
        if (DockGate.Refusal(gate, manifest, request.GatedAcknowledged) is { } gatedRefusal)
        {
            return DockOutcome.Failed(gatedRefusal);
        }
        request = request with { Gated = gate.Gated };
        if (manual && gate.Gated && !services.GetRequiredService<FrameCheckGate>().TryStart(admin.Id!.Value))
        {
            return DockOutcome.Failed(FrameCheckGate.LimitMessage);
        }
        if (gate.Gated && await ProofAsync(services, new Uri(manifest.Origin), cancellationToken) is { } proof)
        {
            if (draft.Id != 0)
            {
                await PauseAsync(services, draft.Id, proof == DockGate.Changed, cancellationToken);
            }
            return DockOutcome.Failed(proof) with { StartAgain = proof == DockGate.Changed };
        }
        var cookies = await DockSites.ReachingCookiesAsync(services, new Uri(manifest.Origin).HostName(), cancellationToken);
        if (!request.Gated && cookies.Any(c => c.SignIn) && !request.WeakerIsolationAccepted)
        {
            return DockOutcome.Failed($"HomePort's sign-in reaches {manifest.Name}'s address. Accept that on the tab first, or narrow the cookie domain on Admin > Address and network.");
        }

        var check = await FramingAsync(services, admin, host, manifest, cancellationToken, quota: !manual || gate.Gated);
        if (check.Value is not { } framing)
        {
            return DockOutcome.Failed(check.Error!);
        }

        // Each surface's own page needs the same proof; one that fails isn't granted, and the docking goes ahead (§10.4).
        var surfaces = new List<string>();
        var refusedSurfaces = new List<string>();
        if (request.Capabilities.Contains("surfaces"))
        {
            foreach (var surface in manifest.Surfaces.Where(s => DockGrants.Known(request.Surfaces, DockGrants.Surfaces).Contains(s.Name)))
            {
                var allowed = await services.GetRequiredService<DockFetch>().FramingAsync(new Uri(manifest.Origin + surface.Path), host,
                    DockSites.SameSite(new Uri(manifest.Origin), host), cancellationToken);
                (allowed.Value is null ? refusedSurfaces : surfaces).Add(surface.Name);
            }

            Audit(services, admin, "tab.dock.check", $"Dock surface framing checks on {Target(new Uri(manifest.Origin))}: " +
                $"{DockRules.Number(surfaces.Count)} allowed, {DockRules.Number(refusedSurfaces.Count)} refused");
        }

        var icons = request.Capabilities.Contains("sections") && manifest.Capabilities.Contains("sections")
            ? await DockIcons.CopyAsync(services, manifest, draft.Id == 0 ? null : await DockApps.FindAsync(settings, draft.Id, cancellationToken), host, cancellationToken)
            : [];
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var tabId = 0;
        var isNew = draft.Id == 0;
        string? added = null;
        var gateChanged = false;
        var heldLinks = string.Empty;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (await AdminPage.ResolveCallerAsync(db, admin, now, cancellationToken) is not { GroupId: GroupLevels.Admin } current)
            {
                return AdminsOnly;
            }

            admin = current;
            // Checked again inside the write, so two pairings finishing together can't both dock one origin.
            if (await DockApps.ConflictAsync(db, settings, manifest, draft.Id, cancellationToken) is { } conflict)
            {
                return new AdminError(StatusCodes.Status409Conflict, conflict);
            }

            draft.Name = draft.Name.Trim();
            draft.Type = TabType.Iframe;
            draft.SameWindow = false;
            draft.Url = manifest.EmbedUrl;
            draft.LocalUrl = null;
            if (await TabRules.ValidateAsync(db, draft, cancellationToken) is { } invalid)
            {
                return invalid;
            }

            Tab tab;
            if (draft.Id == 0)
            {
                TabRules.NormalizeFrameSecurity(draft);
                await TabRules.ClearOtherDefaultsAsync(db, draft, cancellationToken);
                db.Tabs.Add(draft);
                tab = draft;
            }
            else
            {
                if (await db.Tabs.FindAsync([draft.Id], cancellationToken) is not { } existing)
                {
                    return new AdminError(StatusCodes.Status404NotFound, "That tab doesn't exist any more.");
                }

                await TabRules.ClearOtherDefaultsAsync(db, draft, cancellationToken);
                TabRules.ApplyEdit(db, existing, draft);
                tab = existing;
            }

            await db.SaveChangesAsync(cancellationToken);
            if (request.Gated)
            {
                var (address, addressError) = await AppAddresses.SyncGatedAsync(db, admin, services.GetRequiredService<TimeProvider>(), tab);
                if (addressError is not null)
                {
                    return addressError;
                }

                gateChanged = address is not null;
            }
            else
            {
                var (address, addressError) = await AppAddresses.SyncAsync(db, services, admin, services.GetRequiredService<TimeProvider>(), tab, new AppAddressRequest(),
                    // Asked before pairing started (ConfirmAsync).
                    (_, _) => Task.FromResult<AdminError?>(null));
                if (addressError is not null)
                {
                    return addressError;
                }

                gateChanged = address is not null;
            }
            var dock = new DockApp
            {
                Origin = manifest.Origin,
                ManifestBase = manifest.Base,
                Manifest = manifest.Json,
                ManifestFetched = now,
                SectionIcons = icons,
                Grants = DockRules.Join(DockGrants.Known(request.Capabilities, DockGrants.Capabilities).Where(manifest.Capabilities.Contains)
                    .Where(token => token != "surfaces" || surfaces.Count > 0).Where(token => token != "status" || DockStatus.Possible(manifest, host))),
                Surfaces = DockRules.Join(surfaces),
                Permissions = DockRules.Join(DockGrants.Known(request.Permissions, DockGrants.Permissions).Where(manifest.Permissions.Contains)),
                Sandbox = DockRules.Join(DockGrants.Known(request.Sandbox, DockGrants.Sandbox).Where(manifest.Sandbox.Contains)),
                Paired = now,
                PairedBy = admin.Username,
                Manual = manual,
                Gated = request.Gated,
                GatedPaused = false,
                GatedChanged = false,
                WeakerIsolationAccepted = !request.Gated && request.WeakerIsolationAccepted && cookies.Any(c => c.SignIn),
                LastCheck = now,
                LastCheckAllowed = true,
            };
            await DockApps.UpdateAsync(db, settings, apps =>
            {
                // Another tab's dormant entry for this origin (its tab opens elsewhere now) goes, so turning that tab
                // back into an iframe on the app can't bring a second docking back.
                foreach (var other in apps.Apps.Where(entry => entry.Key != tab.Id && entry.Value.Origin == manifest.Origin).Select(entry => entry.Key).ToList())
                {
                    apps.Apps.Remove(other);
                }

                DockHeldLinks.Note(apps.Apps.GetValueOrDefault(tab.Id) is { } before && before.Origin == dock.Origin ? before : null, dock, manifest);
                heldLinks = dock.HeldLinks;
                apps.Apps[tab.Id] = dock;
                return Task.FromResult(true);
            }, cancellationToken);
            Audit(services, admin, "tab.dock.pair", $"Docked tab {DockRules.Number(tab.Id)} ({tab.Name}) with {manifest.Origin}{(manual ? " by hand" : null)}: " +
                $"{(dock.Grants.Length == 0 ? "no capabilities" : dock.Grants)}{(dock.WeakerIsolationAccepted ? "; weaker isolation accepted" : null)}");
            await db.SaveChangesAsync(cancellationToken);
            await TabFrameHints.RecordAsync(db, settings, tab.Id, tab.Url, host, FrameVerdict.Allowed, cancellationToken);
            tabId = tab.Id;
            added = isNew ? await VersionAsync(db, settings, tabId, cancellationToken) : null;
            return null;
        }, cancellationToken);

        if (error is null && gateChanged)
        {
            await services.GetRequiredService<GateConfig>().ReloadAsync(cancellationToken);
        }

        return error is null
            ? DockOutcome.Done(tabId, Allowed(manifest.Name, framing) + (refusedSurfaces.Count > 0
                ? $" It doesn't allow HomePort to show these cards yet, so they're left out: {SurfaceLabels(refusedSurfaces)}.{DockHeldLinks.WaitingToo(heldLinks, refusedSurfaces)}"
                : null)) with { Added = added }
            : DockOutcome.Failed(error.Message);
    }

    /// <summary>
    /// What an Admin can set on a docked tab, as one value to compare: the tab without its place in the menu, its app address and
    /// what the app may do. Null when there's no such tab or it isn't docked any more.
    /// </summary>
    internal static async Task<string?> VersionAsync(HomePortDb db, SettingsStore settings, int tabId, CancellationToken cancellationToken)
    {
        if (await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tabId, cancellationToken) is not { } tab ||
            (await DockApps.LoadAsync(settings, cancellationToken)).Apps.GetValueOrDefault(tabId) is not { } dock || !DockApps.Applies(tab, dock))
        {
            return null;
        }

        var address = await db.GatedApps.AsNoTracking().Where(a => a.TabId == tabId).MinAsync(a => (int?)a.Id, cancellationToken);
        return ETags.For(new
        {
            Tab = TabView.From(tab, address, docked: true).ETag,
            dock.Origin,
            Paired = dock.Paired.Ticks,
            dock.Grants,
            dock.Surfaces,
            dock.Permissions,
            dock.Sandbox,
            dock.Gated,
            dock.WeakerIsolationAccepted,
        });
    }

    private static async Task<string?> ProofAsync(IServiceProvider services, Uri app, CancellationToken cancellationToken) =>
        await services.GetRequiredService<DockGateProof>().CheckAsync(app, services.GetRequiredService<DockFetchSettings>(), cancellationToken) switch
        {
            DockProof.Passed => null,
            DockProof.Different => DockGate.Changed,
            _ => DockGate.Paused,
        };

    private static Task PauseAsync(IServiceProvider services, int tabId, bool changed, CancellationToken cancellationToken) =>
        DockApps.UpdateAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>(), apps =>
        {
            if (apps.Apps.GetValueOrDefault(tabId) is not { } entry)
            {
                return Task.FromResult(false);
            }

            entry.GatedPaused = true;
            entry.GatedChanged |= changed;
            return Task.FromResult(true);
        }, cancellationToken);

    private static async Task<DockFetchResult<DockFraming>> FramingAsync(IServiceProvider services, CurrentUser admin, Uri host, DockManifest manifest, CancellationToken cancellationToken, bool quota = false)
    {
        if (!quota && !services.GetRequiredService<FrameCheckGate>().TryStart(admin.Id!.Value))
        {
            return new(null, FrameCheckGate.LimitMessage);
        }

        var embed = new Uri(manifest.EmbedUrl);
        var check = await services.GetRequiredService<DockFetch>().FramingAsync(embed, host, DockSites.SameSite(embed, host), cancellationToken);
        Audit(services, admin, "tab.dock.check", $"Dock framing check of {Target(embed)}: {(check.Value is null ? "refused" : "allowed")}");
        await services.GetRequiredService<HomePortDb>().SaveChangesAsync(cancellationToken);
        return check;
    }

    private static string Allowed(string name, DockFraming framing) => framing.AnySite
        ? $"{name} allows HomePort to show it, but it lets any site do that too. Tighten its frame-ancestors if you can."
        : $"{name} allows HomePort to show it.";

    /// <summary>A detached copy of the tab being edited, kept with a pairing until it comes back.</summary>
    public static Tab CopyOf(Tab tab) => System.Text.Json.JsonSerializer.Deserialize<Tab>(System.Text.Json.JsonSerializer.Serialize(tab))!;

    /// <summary>The caller as they are now, if they're still an Admin on a live session.</summary>
    internal static async Task<CurrentUser?> AdminAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        return await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), caller, now, cancellationToken) is { GroupId: GroupLevels.Admin } admin
            ? admin
            : null;
    }

    private static void Audit(IServiceProvider services, CurrentUser admin, string action, string detail) =>
        AdminAudit.Add(services.GetRequiredService<HomePortDb>(), admin, services.GetRequiredService<TimeProvider>(), action, detail);

    // Host and port only: a path or query can carry a token.
    private static string Target(Uri url) => $"{url.HostName()}:{url.Port.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>How a pairing step ended: the tab it docked and a sentence, or what went wrong.</summary>
internal sealed record DockOutcome(int? TabId, string Message)
{
    public bool Succeeded => TabId is not null;

    /// <summary>What was paired isn't what's there now: trying the same again can't work.</summary>
    public bool StartAgain { get; init; }

    /// <summary>The <see cref="DockConnect.VersionAsync"/> of a tab this added, as it was saved; null when the tab was there before.</summary>
    public string? Added { get; init; }

    /// <summary>Finishing a pairing failed, and the same pairing can be tried again.</summary>
    public bool CanRetry { get; init; }

    public static DockOutcome Done(int tabId, string message) => new(tabId, message);

    public static DockOutcome Failed(string message) => new(null, message);
}
