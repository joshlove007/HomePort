using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// What an *arr settings page submits. <see cref="Url"/> and <see cref="Token"/> may list several servers, comma
/// separated, in the same order; <see cref="Token"/> is <c>***Secure***</c> when left as it was. The window is shared by
/// every app's calendar.
/// </summary>
internal sealed record ArrForm(
    string? Url, string? Token, bool DisableCertCheck, bool UseCustomCertificate, bool Unmonitored,
    bool CinemaRelease, bool DigitalRelease, bool PhysicalRelease, int PastDays, int FutureDays);

/// <summary>
/// The *arr settings pages' rules, testable without a browser. Each action re-reads the caller first. Where HomePort
/// sends the API key (URLs, certificate checks), the key itself and the connection test are admin-only. A stored key is
/// only ever sent to the servers it was saved for, with at least as strict a certificate check: changing the URLs or
/// weakening the check needs the key typed again, so nobody can point HomePort somewhere else and collect it.
/// </summary>
internal static class ArrAdmin
{
    public const int MaxUrlLength = 2000;
    public const int MaxTokenLength = 2000;

    public const string OnlyAdminsTest = "Only admins can test the connection.";

    public const string ReenterToken = "Enter the API key again when you change the URL or weaken the certificate check.";

    public static ArrForm FormOf(ArrSettings settings, CalendarWindowSettings window, bool hasToken) => new(
        settings.Url, hasToken ? SecretStore.Masked : string.Empty, settings.DisableCertCheck, settings.UseCustomCertificate, settings.Unmonitored,
        settings.CinemaRelease, settings.DigitalRelease, settings.PhysicalRelease, window.PastDays, window.FutureDays);

    /// <summary>
    /// Saves the form in one transaction as the caller is now (<see cref="AdminPage.ResolveCallerAsync"/>), with an audit
    /// entry. Admins save everything: the URLs, certificate options and API key (as <see cref="SecretStore.ApplyAsync"/>
    /// takes it), and the card options. Co-admins only change the card options (unmonitored, release types, the calendar
    /// window); where the key goes and the key itself stay as stored, so a co-admin can't send it to a server of their own.
    /// Other properties in the section, such as the refresh intervals, stay as they are.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, ArrApp app, ArrForm form, CancellationToken cancellationToken)
    {
        form = Normalized(form);
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var settings = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        return await AdminWrite.RunAsync(db, async () =>
        {
            if (await AdminPage.ResolveCallerAsync(db, opener, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
            {
                return AdminError.NotAuthorized;
            }

            var isAdmin = caller.GroupId == GroupLevels.Admin;
            var saved = await settings.GetAsync<ArrSettings>(app.Section, cancellationToken);
            if (isAdmin && ServerKeys.Problem(form.Url, form.Token) is { } unpaired)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, unpaired);
            }

            if (isAdmin && ServerKeys.KeepsSome(form.Token))
            {
                var stored = await secrets.GetAsync(app.TokenSecret, cancellationToken);
                var (keys, problem) = Filled(saved, form, stored, await secrets.VersionAsync(app.TokenSecret, cancellationToken));
                if (keys is null)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
                }

                form = form with { Token = keys };
            }

            if (((isAdmin ? ValidateConnection(app, form) : null) ?? ValidateWindow(form)) is { } invalid)
            {
                return invalid;
            }

            if (isAdmin && KeepsToken(form.Token) && !string.IsNullOrWhiteSpace(form.Url) && !MayKeepToken(saved, form) &&
                await secrets.ExistsAsync(app.TokenSecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
            }

            var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(app.Section, cancellationToken);
            if (isAdmin)
            {
                section["url"] = string.Join(',', ArrSettings.Positions(form.Url));
                section["disableCertCheck"] = form.DisableCertCheck;
                section["useCustomCertificate"] = form.UseCustomCertificate;
            }

            if (app.HasUnmonitored)
            {
                section["unmonitored"] = form.Unmonitored;
            }

            if (app.HasReleaseTypes)
            {
                section["cinemaRelease"] = form.CinemaRelease;
                section["digitalRelease"] = form.DigitalRelease;
                section["physicalRelease"] = form.PhysicalRelease;
            }

            await settings.SaveAsync(app.Section, section, cancellationToken);

            var window = await settings.GetAsync<Dictionary<string, JsonNode?>>(CalendarWindowSettings.Section, cancellationToken);
            window["pastDays"] = form.PastDays;
            window["futureDays"] = form.FutureDays;
            await settings.SaveAsync(CalendarWindowSettings.Section, window, cancellationToken);

            var keyChanged = isAdmin && !KeepsToken(form.Token);
            if (keyChanged)
            {
                await secrets.ApplyAsync(app.TokenSecret, form.Token, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", keyChanged ? $"{app.Name} settings and API key" : $"{app.Name} settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Admin only, since it calls whatever URL is typed: tries <paramref name="form"/> (saved or not) against every
    /// server it lists. The API key is the one typed, or the stored one while the connection is still the saved one.
    /// Returns a message for people, never an exception's text.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser opener, ArrApp app, ArrForm form, CancellationToken cancellationToken)
    {
        form = Normalized(form);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var caller = await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), opener, now, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : OnlyAdminsTest);
        }

        if (ServerKeys.Problem(form.Url, form.Token) is { } unpaired)
        {
            return (false, unpaired);
        }

        if (ServerKeys.KeepsSome(form.Token))
        {
            var (saved, stored) = await ReadSavedAsync(services, app, cancellationToken);
            var (keys, problem) = Filled(saved, form, stored, await services.GetRequiredService<SecretStore>().VersionAsync(app.TokenSecret, cancellationToken));
            if (keys is null)
            {
                return (false, problem);
            }

            form = form with { Token = keys };
        }

        if ((ValidateConnection(app, form) ?? ValidateWindow(form)) is { } invalid)
        {
            return (false, invalid.Message);
        }

        if (!ArrSettings.HasAny(form.Url))
        {
            return (false, $"Enter the {app.Name} URL first.");
        }

        var token = form.Token;
        if (KeepsToken(token))
        {
            var (saved, stored) = await ReadSavedAsync(services, app, cancellationToken);
            if (stored is not null && !MayKeepToken(saved, form))
            {
                return (false, ReenterToken);
            }

            token = stored;
        }

        if (!ArrSettings.HasAny(token))
        {
            return (false, "Enter the API key.");
        }

        var settings = new ArrSettings { Url = form.Url!, DisableCertCheck = form.DisableCertCheck, UseCustomCertificate = form.UseCustomCertificate };
        var result = await ArrSource.TestAsync(services, app, settings, token, cancellationToken);
        if (result.Servers.Count == 0)
        {
            return (false, $"Enter the {app.Name} URL first.");
        }

        var failed = result.Servers.Select((outcome, index) => (Outcome: outcome, Number: result.NumberOf(index))).FirstOrDefault(s => s.Outcome != ArrOutcome.Ok);
        if (failed.Number == 0)
        {
            return (true, result.Servers.Count == 1 ? $"Connected to {app.Name}." : $"Connected to all {result.Servers.Count} {app.Name} servers.");
        }

        var which = result.Servers.Count == 1 ? app.Name : $"{app.Name} server {failed.Number}";
        return (false, failed.Outcome switch
        {
            ArrOutcome.Rejected => $"{which} didn't accept the API key.",
            ArrOutcome.NotConfigured => $"{which} has no API key. Give one key per URL, in the same order.",
            ArrOutcome.BadAnswer => $"{which} answered, but not as {app.Name}'s API does. Check the URL (include any URL base).",
            _ => $"{which} couldn't be reached. Check the URL and the certificate options.",
        });
    }

    /// <summary>
    /// The connection the key was saved for and the key itself from one snapshot, so a save in between can't make a test send a
    /// new key to the old address.
    /// </summary>
    private static Task<(ArrSettings Saved, string? Stored)> ReadSavedAsync(IServiceProvider services, ArrApp app, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<ArrSettings>(app.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.TokenSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The form's keys with the kept ones filled in (<see cref="ServerKeys"/>), or null and why not.</summary>
    private static (string? Keys, string Problem) Filled(ArrSettings saved, ArrForm form, string? stored, string? version) =>
        ServerKeys.Fill(form.Token!, ArrSettings.Positions(form.Url), saved.Url, ArrSettings.Positions(stored), version,
            CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (form.DisableCertCheck, form.UseCustomCertificate)), ReenterToken);

    /// <summary>The URLs and API keys: what only admins change.</summary>
    internal static AdminError? ValidateConnection(ArrApp app, ArrForm form)
    {
        var urls = ArrSettings.Positions(form.Url);
        if ((form.Url?.Length ?? 0) > MaxUrlLength || urls.Any(url => url.Length > 0 && !IntegrationServer.TryNormalize(url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Each {app.Name} URL must be an http or https address.");
        }

        if (urls.Count > ArrSource.MaxServers)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"List at most {ArrSource.MaxServers} {app.Name} servers.");
        }

        if (!KeepsToken(form.Token))
        {
            // The keys pair with the URLs by position, so an empty place (",secondKey") is kept, not closed up.
            var tokens = ArrSettings.Positions(form.Token);
            if ((form.Token?.Length ?? 0) > MaxTokenLength || tokens.Any(token => token.Length > 0 && !ArrClient.IsUsableKey(token)))
            {
                return AdminError.Invalid("API key");
            }

            if (ArrSettings.HasAny(form.Token) && tokens.Count != urls.Count)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, "Give one API key per URL, in the same order, separated by commas.");
            }
        }

        return null;
    }

    internal static AdminError? ValidateWindow(ArrForm form) =>
        form.PastDays is < 0 or > CalendarWindowSettings.MaxDays || form.FutureDays is < 0 or > CalendarWindowSettings.MaxDays
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"The calendar covers 0 to {CalendarWindowSettings.MaxDays} days either way.")
            : null;

    /// <summary>Whether the (normalized, see <see cref="Normalized"/>) key field leaves the stored key as it is.</summary>
    internal static bool KeepsToken(string? token) => SecretStore.KeepsStored(token);

    /// <summary>
    /// The form with its key field trimmed place by place, once, so the mask check, the re-entry guard and what's stored
    /// all see the same value: a padded <c>" ***Secure*** "</c> is the mask everywhere, never a new key in one place and
    /// the stored key in another.
    /// </summary>
    internal static ArrForm Normalized(ArrForm form) =>
        form.Token is null ? form : form with { Token = string.Join(',', ArrSettings.Positions(form.Token)) };

    /// <summary>
    /// The same servers (normalized URLs, place by place, empty places included, as keys pair with them) and a
    /// certificate check at least as strict: where the stored key may go.
    /// </summary>
    internal static bool MayKeepToken(ArrSettings saved, ArrForm next) =>
        Addresses(saved.Url).SequenceEqual(Addresses(next.Url), StringComparer.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static IEnumerable<string> Addresses(string? urls) =>
        ArrSettings.Positions(urls).Select(url => url.Length > 0 && IntegrationServer.TryNormalize(url, out var uri) ? uri.AbsoluteUri : url);
}
