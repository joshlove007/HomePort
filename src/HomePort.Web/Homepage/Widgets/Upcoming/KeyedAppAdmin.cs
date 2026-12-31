using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Arr;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>
/// What a CouchPotato or SickRage settings page submits. <see cref="Url"/> and <see cref="Token"/> may list several
/// servers, comma separated, in the same order; <see cref="Token"/> is <c>***Secure***</c> when left as it was.
/// </summary>
internal sealed record KeyedAppForm(string? Url, string? Token, bool DisableCertCheck, bool UseCustomCertificate);

/// <summary>
/// The CouchPotato and SickRage settings pages' rules, testable without a browser, as for Sonarr: the page holds only
/// where HomePort sends the API key and the key itself, so saving and testing are for admins, each re-reading the caller
/// first. A stored key list only goes to the servers it was saved for with at least as strict a certificate check;
/// changing either needs the keys typed again.
/// </summary>
internal static class KeyedAppAdmin
{
    public const string OnlyAdmins = "Only admins can change the connection or test it.";

    public const string ReenterToken = ArrAdmin.ReenterToken;

    public static KeyedAppForm FormOf(ServerListSettings settings, bool hasToken) =>
        new(settings.Url, hasToken ? SecretStore.Masked : string.Empty, settings.DisableCertCheck, settings.UseCustomCertificate);

    /// <summary>
    /// Saves the form with an audit entry; other properties of the section stay. Runs inside the admin page's change
    /// (<c>AdminPage.ChangeInScopeAsync</c>): one transaction, with <paramref name="caller"/> as they are now.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, KeyedCalendarApp app, KeyedAppForm form, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, OnlyAdmins);
        }

        form = Normalized(form);
        var settings = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var saved = await settings.GetAsync<ServerListSettings>(app.Section, cancellationToken);
        if (ServerKeys.Problem(form.Url, form.Token) is { } unpaired)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, unpaired);
        }

        if (ServerKeys.KeepsSome(form.Token))
        {
            var stored = await secrets.GetAsync(app.TokenSecret, cancellationToken);
            var (keys, problem) = Filled(saved, form, stored, await secrets.VersionAsync(app.TokenSecret, cancellationToken));
            if (keys is null)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
            }

            form = form with { Token = keys };
        }

        if (Validate(app, form) is { } invalid)
        {
            return invalid;
        }

        if (KeepsToken(form.Token) && !string.IsNullOrWhiteSpace(form.Url) && !MayKeepToken(saved, form) &&
            await secrets.ExistsAsync(app.TokenSecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
        }

        var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(app.Section, cancellationToken);
        section["url"] = string.Join(',', ArrSettings.Positions(form.Url));
        section["disableCertCheck"] = form.DisableCertCheck;
        section["useCustomCertificate"] = form.UseCustomCertificate;
        await settings.SaveAsync(app.Section, section, cancellationToken);

        var keyChanged = !KeepsToken(form.Token);
        if (keyChanged)
        {
            await secrets.ApplyAsync(app.TokenSecret, form.Token, cancellationToken);
        }

        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update", keyChanged ? $"{app.Name} settings and API key" : $"{app.Name} settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Admin only, since it calls whatever URL is typed: tries the form (saved or not) against every server it lists, with
    /// the keys typed or, while the connection is still the saved one, the stored ones. A message for people, never an
    /// exception's text.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser opener, KeyedCalendarApp app, KeyedAppForm form, CancellationToken cancellationToken)
    {
        form = Normalized(form);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var caller = await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), opener, now, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : OnlyAdmins);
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

        if (Validate(app, form) is { } invalid)
        {
            return (false, invalid.Message);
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

        if (!ArrSettings.HasAny(form.Url))
        {
            return (false, $"Enter the {app.Name} URL first.");
        }

        if (!ArrSettings.HasAny(token))
        {
            return (false, "Enter the API key.");
        }

        var settings = new ServerListSettings { Url = form.Url!, DisableCertCheck = form.DisableCertCheck, UseCustomCertificate = form.UseCustomCertificate };
        var result = await KeyedCalendarSource.TestAsync(services, app, settings, token, cancellationToken);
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

    private static Task<(ServerListSettings Saved, string? Stored)> ReadSavedAsync(IServiceProvider services, KeyedCalendarApp app, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<ServerListSettings>(app.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.TokenSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The form's keys with the kept ones filled in (<see cref="ServerKeys"/>), or null and why not.</summary>
    private static (string? Keys, string Problem) Filled(ServerListSettings saved, KeyedAppForm form, string? stored, string? version) =>
        ServerKeys.Fill(form.Token!, ArrSettings.Positions(form.Url), saved.Url, ArrSettings.Positions(stored), version,
            CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (form.DisableCertCheck, form.UseCustomCertificate)), ReenterToken);

    internal static AdminError? Validate(KeyedCalendarApp app, KeyedAppForm form)
    {
        var urls = ArrSettings.Positions(form.Url);
        if ((form.Url?.Length ?? 0) > ArrAdmin.MaxUrlLength || urls.Any(url => url.Length > 0 && !IntegrationServer.TryNormalize(url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Each {app.Name} URL must be an http or https address.");
        }

        if (urls.Count > ArrSource.MaxServers)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"List at most {ArrSource.MaxServers} {app.Name} servers.");
        }

        if (!KeepsToken(form.Token))
        {
            var tokens = ArrSettings.Positions(form.Token);
            if ((form.Token?.Length ?? 0) > ArrAdmin.MaxTokenLength || tokens.Any(token => token.Length > 0 && !app.IsUsableKey(token)))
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

    internal static bool KeepsToken(string? token) => SecretStore.KeepsStored(token);

    /// <summary>The key field trimmed place by place, once, so the mask check and what's stored see the same value.</summary>
    internal static KeyedAppForm Normalized(KeyedAppForm form) =>
        form.Token is null ? form : form with { Token = string.Join(',', ArrSettings.Positions(form.Token)) };

    /// <summary>The same servers place by place (empty places included) and a certificate check at least as strict.</summary>
    internal static bool MayKeepToken(ServerListSettings saved, KeyedAppForm next) =>
        Addresses(saved.Url).SequenceEqual(Addresses(next.Url), StringComparer.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static IEnumerable<string> Addresses(string? urls) =>
        ArrSettings.Positions(urls).Select(url => url.Length > 0 && IntegrationServer.TryNormalize(url, out var uri) ? uri.AbsoluteUri : url);
}
