using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ship;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Ship;

/// <summary>
/// What the SHIP settings page does, testable without a browser. The URL, the token and the token file are an admin's;
/// co-admins change the card (the link and the refresh). The stored token only goes to the address it was saved for:
/// changing the URL needs it typed again, and a token file cleared, saved and set again. Another URL or another source for
/// the token is confirmed first (<see cref="AdminCall.ConfirmAsync"/>), also to test it.
/// </summary>
internal static class ShipAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxTokenFileLength = 500;

    public const string ReenterToken = "Enter the metrics token again when you change SHIP's URL.";

    public const string InvalidToken = "A SHIP metrics token is 16 to 4096 letters, digits and - . _ ~ + / =, as in SHIP's token file.";

    /// <summary>Audit action: a homepage app's connection was tested with settings that aren't saved and a credential that is.</summary>
    public const string TestAction = "homepage.test";

    /// <summary>SHIP's id in its Dock manifest.</summary>
    public const string DockId = "io.github.joshlove007.ship";

    /// <summary>Where the docked SHIP tab says SHIP is, to fill in an empty SHIP URL; null when none is docked.</summary>
    public static async Task<string?> DockedUrlAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var docked = (await DockApps.LoadAsync(settings, cancellationToken)).Apps;
        var ids = docked.Keys.ToList();
        var tabs = await db.Tabs.AsNoTracking().Where(t => ids.Contains(t.Id)).OrderBy(t => t.Id).ToListAsync(cancellationToken);
        return tabs.Where(tab => DockApps.Applies(tab, docked[tab.Id]))
            .Select(tab => docked[tab.Id])
            .Where(app => DockManifest.FromSnapshot(app.Manifest, app.Origin)?.Id == DockId)
            // The address SHIP was found under, which keeps a base path such as /ship.
            .Select(app => app.ManifestBase?.TrimEnd('/') ?? app.Origin)
            .FirstOrDefault(url => ShipSettings.UrlProblem(url) is null);
    }

    /// <summary>Saves the settings and the token (<c>***Secure***</c> or null keeps it, empty removes it), and audits it; run in a transaction.</summary>
    public static async Task<AdminError?> SaveAsync(AdminCall call, ShipSettings submitted, string? token, CancellationToken cancellationToken)
    {
        var settings = call.Services.GetRequiredService<SettingsStore>();
        var secrets = call.Services.GetRequiredService<SecretStore>();
        var stored = await settings.GetAsync<ShipSettings>(ShipSettings.Section, cancellationToken);
        var (next, typed) = Effective(submitted, token, stored, call.Caller);
        if (Validate(next, typed) is { } invalid)
        {
            return invalid;
        }

        if (secrets.Files.ProblemWithChange(stored.TokenFile, next.TokenFile) is { } fileProblem)
        {
            return Unprocessable(fileProblem);
        }

        var hasToken = await secrets.ExistsAsync(ShipSettings.TokenSecret, cancellationToken);
        if (SecretStore.KeepsStored(typed) && !MayKeepToken(stored, next) && hasToken)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
        }

        if (CredentialBindings.FileProblem(ShipSettings.Section, stored, next) is { } movedFile)
        {
            return Unprocessable(movedFile);
        }

        // The page's empty field while no token is stored: nothing to remove.
        if (typed?.Length == 0 && !hasToken)
        {
            typed = null;
        }

        if ((ChangesConnection(stored, next) || !SecretStore.KeepsStored(typed)) && await call.ConfirmAsync(ConfirmGroup.Apps, cancellationToken) is { } refused)
        {
            return refused;
        }

        await settings.SaveAsync(ShipSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(ShipSettings.TokenSecret, typed, cancellationToken);
        AdminAudit.Add(call, "homepage.update", (SecretStore.KeepsStored(typed) ? "SHIP settings" : "SHIP settings and metrics token") +
            CredentialBindings.AuditWords(ShipSettings.Section, stored, next));
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call. The token is the form's token file, the one typed, or the
    /// stored one while the URL is still the saved one. Another URL or token source than the saved ones is confirmed first, and
    /// audited when a file or the stored token goes along. Never throws; the message names the kind of failure only.
    /// <c>Refused</c> is set when the person has to confirm it's them, and then nothing was sent.
    /// </summary>
    public static async Task<(bool Ok, string Message, AdminError? Refused)> TestAsync(AdminCall call, ShipSettings form, string? token, CancellationToken cancellationToken)
    {
        var refused = default(AdminError);
        var (ok, message) = await TryAsync(call, form, token, refusal => refused = refusal, cancellationToken);
        return (ok, message, refused);
    }

    private static async Task<(bool Ok, string Message)> TryAsync(
        AdminCall call, ShipSettings form, string? token, Action<AdminError> refuse, CancellationToken cancellationToken)
    {
        var services = call.Services;
        try
        {
            var secrets = services.GetRequiredService<SecretStore>();
            var (stored, storedToken) = await ReadStoredAsync(services, cancellationToken);
            var (next, typed) = Effective(form, token, stored, call.Caller);
            if (Validate(next, typed) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (secrets.Files.Problem(next.TokenFile) is { } fileProblem)
            {
                return (false, fileProblem);
            }

            if (next.Server() is not { } server)
            {
                return (false, "Enter SHIP's URL first.");
            }

            if (CredentialBindings.FileProblem(ShipSettings.Section, stored, next) is { } movedFile)
            {
                return (false, movedFile);
            }

            var fromFile = next.TokenFile.Length > 0;
            var sendsStored = !fromFile && SecretStore.KeepsStored(typed) && storedToken is not null;
            if (sendsStored && !MayKeepToken(stored, next))
            {
                return (false, ReenterToken);
            }

            // Before the file is read or anything is sent, and committed first: SHIP's answer can take a while.
            if (ChangesConnection(stored, next) && await AdminWrite.RunAsync(call.Db, async () =>
                {
                    if (await call.ConfirmAsync(ConfirmGroup.Apps, cancellationToken) is { } unconfirmed)
                    {
                        return unconfirmed;
                    }

                    if (fromFile || sendsStored)
                    {
                        AdminAudit.Add(call, TestAction, $"SHIP at {CredentialBindings.AddressForAudit(next.Url)}, not saved, with " +
                            (fromFile ? $"the metrics token from {next.TokenFile}" : "the stored metrics token"));
                        await call.Db.SaveChangesAsync(cancellationToken);
                    }

                    return null;
                }, cancellationToken) is { } refusal)
            {
                refuse(refusal);
                return (false, refusal.Message);
            }

            ShipToken send;
            if (fromFile)
            {
                send = await ShipFeed.TokenAsync(secrets, next.TokenFile, cancellationToken);
            }
            else if (SecretStore.KeepsStored(typed))
            {
                send = new ShipToken(storedToken, FromFile: false);
            }
            else
            {
                send = new ShipToken(typed.Length == 0 ? null : typed, FromFile: false);
            }

            if (send.Unusable)
            {
                return (false, send.FromFile ? "HomePort can't read a usable metrics token from that file." : InvalidToken);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await ShipFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, send.Value, timeout.Token, caller: cancellationToken);
            return reading.Outcome switch
            {
                ShipOutcome.Ok => (true, reading.Metrics?.BrokerConnected == false
                    ? "Connected. SHIP answered, and says its broker is disconnected."
                    : "Connected. SHIP's metrics can be read."),
                ShipOutcome.Refused => (false, "SHIP refused the metrics token. Check it's the one in SHIP's ship_metrics_token secret."),
                ShipOutcome.TokenMissing => (false, "SHIP wants a metrics token. Enter the one in SHIP's ship_metrics_token secret (or Ship__Metrics__TokenFile)."),
                ShipOutcome.MetricsOff => (false, "SHIP's metrics are off. Set Ship__Metrics__Enabled=true and give SHIP a token, then restart SHIP."),
                ShipOutcome.Unreachable => (false, "Can't reach SHIP. Check the URL."),
                _ => (false, "Something answered, but not with SHIP's metrics. Check the URL."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "Can't reach SHIP. Check the URL.");
        }
    }

    /// <summary>
    /// The saved settings and the stored token (not a token file's), read in one snapshot: a save landing in between can't
    /// pair a new token with the old URL.
    /// </summary>
    private static Task<(ShipSettings Settings, string? Token)> ReadStoredAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<ShipSettings>(ShipSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(ShipSettings.TokenSecret, cancellationToken)
        ), cancellationToken);

    /// <summary><paramref name="submitted"/>, with the stored URL, token file and token unless the caller is an admin.</summary>
    internal static (ShipSettings Settings, string? Token) Effective(ShipSettings submitted, string? token, ShipSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return (new ShipSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            TokenFile = (admin ? submitted.TokenFile : stored.TokenFile)?.Trim() ?? string.Empty,
            ShowLink = submitted.ShowLink,
            LinkUrl = submitted.LinkUrl?.Trim() ?? string.Empty,
            RefreshMs = submitted.RefreshMs,
        }, admin ? token?.Trim() : null);
    }

    internal static AdminError? Validate(ShipSettings settings, string? token)
    {
        if (settings.Url.Length > MaxUrlLength)
        {
            return Unprocessable("SHIP's URL is too long.");
        }

        if (ShipSettings.UrlProblem(settings.Url) is { } problem)
        {
            return Unprocessable(problem);
        }

        // Which file it may be is SecretFileRule's to say.
        if (settings.TokenFile.Length > MaxTokenFileLength)
        {
            return Unprocessable("The token file's path is too long.");
        }

        if (!SecretStore.KeepsStored(token) && token.Length > 0 && !ShipClient.IsUsableToken(token))
        {
            return Unprocessable(InvalidToken);
        }

        if (settings.LinkUrl.Length > 0 && !IsLinkUrl(settings.LinkUrl))
        {
            return Unprocessable("The link must be an http or https address without a user name or password.");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>An absolute http(s) address without a user name or password, for the card's link.</summary>
    internal static bool IsLinkUrl(string url) =>
        url.Length <= MaxUrlLength && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0 && uri.Host.Length > 0;

    /// <summary>The same normalized URL: where the stored token may go.</summary>
    internal static bool MayKeepToken(ShipSettings saved, ShipSettings next) => Upstream.SameAddress(saved.Url, next.Url);

    /// <summary>Another SHIP than the saved one, or its token from another file (or no longer from one).</summary>
    private static bool ChangesConnection(ShipSettings saved, ShipSettings next) =>
        !MayKeepToken(saved, next) || !string.Equals((saved.TokenFile ?? string.Empty).Trim(), next.TokenFile, StringComparison.Ordinal);

    private static AdminError Unprocessable(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
