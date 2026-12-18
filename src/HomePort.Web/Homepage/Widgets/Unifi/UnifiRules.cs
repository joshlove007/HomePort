using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UniFi;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.Unifi;

/// <summary>What the UniFi settings page submits. <see cref="Password"/> is <c>***Secure***</c> when left as it was.</summary>
internal sealed record UnifiForm(string? Url, string? Username, string? Password, string? SiteName, bool DisableCertCheck, bool UseCustomCertificate);

/// <summary>A site a classic controller has: its short name (what the settings store) and description.</summary>
public sealed record UnifiSite(string Name, string Description);

/// <summary>The UniFi settings page's rules, kept here so they're testable without a browser.</summary>
internal static class UnifiRules
{
    public const int MaxUrlLength = 500;
    public const int MaxUsernameLength = 200;
    public const int MaxPasswordLength = 1024;
    private const int MaxSites = 200;

    public const string PasswordAgainMessage =
        "Enter the password again: with these changes it would be sent to another address or with a weaker certificate check.";

    public const string OnlyAdminsTest = "Only admins can test the connection.";

    /// <summary>
    /// Saves the form in one transaction as the caller is now (<see cref="AdminPage.ResolveCallerAsync"/>), with an audit
    /// entry: the settings in <c>homepage.unifi</c> (other keys in the section, such as the refresh interval, stay as
    /// they are) and the password as a secret. Admins save everything; co-admins only the site, so where the password
    /// goes and the password itself stay as stored. A stored password is only kept for the same controller URL and at
    /// least the same certificate check; otherwise whoever changes them must type it, so changing settings can never
    /// send the stored password somewhere new.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, UnifiForm form, CancellationToken cancellationToken)
    {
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
            if (Validate(form, connection: isAdmin) is { } invalid)
            {
                return invalid;
            }

            var stored = await settings.GetAsync<UnifiSettings>(UnifiSettings.Section, cancellationToken);
            var passwordChanged = isAdmin && !KeepsStoredPassword(form);
            if (isAdmin && !passwordChanged && NeedsPasswordAgain(stored, form) &&
                await secrets.ExistsAsync(UnifiSettings.PasswordSecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, PasswordAgainMessage);
            }

            var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(UnifiSettings.Section, cancellationToken);
            if (isAdmin)
            {
                section["url"] = (form.Url ?? string.Empty).Trim();
                section["username"] = (form.Username ?? string.Empty).Trim();
                section["disableCertCheck"] = form.DisableCertCheck;
                section["useCustomCertificate"] = form.UseCustomCertificate;
            }

            section["siteName"] = (form.SiteName ?? string.Empty).Trim();
            await settings.SaveAsync(UnifiSettings.Section, section, cancellationToken);
            if (passwordChanged)
            {
                await secrets.ApplyAsync(UnifiSettings.PasswordSecret, form.Password, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.unifi", passwordChanged ? "UniFi settings and password saved" : "UniFi settings saved");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// The settings and password a call to the controller from the settings page runs with, for the caller as they are
    /// now. Testing the connection is admin only, with the form as typed (<see cref="ForTestAsync"/>). Finding sites is
    /// also open to co-admins, but only with the saved settings and password (read as one snapshot), like Plex's library list.
    /// </summary>
    public static async Task<(UnifiSettings? Settings, string? Password, AdminError? Error)> ForPageAsync(
        IServiceProvider services, CurrentUser opener, UnifiForm form, bool findSites, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var caller = await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is null)
        {
            return (null, null, AdminError.NotAuthorized);
        }

        if (caller.GroupId == GroupLevels.Admin)
        {
            return await ForTestAsync(db, services.GetRequiredService<SettingsStore>(), services.GetRequiredService<SecretStore>(), form, cancellationToken);
        }

        if (!findSites)
        {
            return (null, null, new AdminError(StatusCodes.Status403Forbidden, OnlyAdminsTest));
        }

        var (saved, password) = await UnifiConnect.LoadSavedAsync(services, cancellationToken);
        return UnifiConnect.MissingSetting(saved, password) is null
            ? (saved, password, null)
            : (null, null, new AdminError(StatusCodes.Status422UnprocessableEntity, "An admin has to set up the controller first."));
    }

    /// <summary>
    /// The settings and password a connection test or site lookup from the form runs with, under the same rule as
    /// saving: the stored password only goes where it went before. The stored settings and password are read as one
    /// snapshot (<see cref="SettingsSnapshot"/>, on <paramref name="db"/>, the stores' database), so the check and the
    /// password belong together; it has ended before the caller talks to the controller.
    /// </summary>
    public static async Task<(UnifiSettings? Settings, string? Password, AdminError? Error)> ForTestAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, UnifiForm form, CancellationToken cancellationToken)
    {
        if (Validate(form) is { } invalid)
        {
            return (null, null, invalid);
        }

        if (string.IsNullOrWhiteSpace(form.Url) || string.IsNullOrWhiteSpace(form.Username))
        {
            return (null, null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter the controller URL and user name."));
        }

        var (stored, storedPassword) = await SettingsSnapshot.ReadAsync(db, async () =>
        (
            await settings.GetAsync<UnifiSettings>(UnifiSettings.Section, cancellationToken),
            await secrets.GetAsync(UnifiSettings.PasswordSecret, cancellationToken)
        ), cancellationToken);
        var password = form.Password;
        if (KeepsStoredPassword(form))
        {
            if (NeedsPasswordAgain(stored, form))
            {
                return (null, null, new AdminError(StatusCodes.Status422UnprocessableEntity, PasswordAgainMessage));
            }

            password = storedPassword;
        }

        if (string.IsNullOrEmpty(password))
        {
            return (null, null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter the password."));
        }

        var test = new UnifiSettings
        {
            Url = form.Url.Trim(),
            Username = form.Username.Trim(),
            SiteName = (form.SiteName ?? string.Empty).Trim(),
            DisableCertCheck = form.DisableCertCheck,
            UseCustomCertificate = form.UseCustomCertificate,
            RefreshMs = stored.RefreshMs,
        };
        return (test, password, null);
    }

    /// <summary>Null and <c>***Secure***</c> both leave the stored password as it is (<see cref="SecretStore.ApplyAsync"/>).</summary>
    public static bool KeepsStoredPassword(UnifiForm form) => SecretStore.KeepsStored(form.Password);

    /// <summary>True when the stored password would go to a different URL or with a weaker certificate check.</summary>
    public static bool NeedsPasswordAgain(UnifiSettings stored, UnifiForm form) =>
        !string.IsNullOrWhiteSpace(form.Url) && (
            !SameUrl(stored.Url, form.Url) ||
            CertificateCheck.Weakens((stored.DisableCertCheck, stored.UseCustomCertificate), (form.DisableCertCheck, form.UseCustomCertificate)));

    /// <summary>The sites in a classic controller's <c>/api/self/sites</c> answer.</summary>
    public static IReadOnlyList<UnifiSite> Sites(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. data.EnumerateArray()
            .Where(site => site.ValueKind == JsonValueKind.Object)
            .Select(site => new UnifiSite(Text(site, "name"), Text(site, "desc")))
            .Where(site => UnifiSettings.IsValidSite(site.Name))
            .Take(MaxSites)];
    }

    /// <summary>The form's values; the connection (URL, user name, password) only when <paramref name="connection"/>, as only admins change it.</summary>
    private static AdminError? Validate(UnifiForm form, bool connection = true)
    {
        if (connection && ((form.Url?.Length ?? 0) > MaxUrlLength || (form.Username?.Length ?? 0) > MaxUsernameLength || (form.Password?.Length ?? 0) > MaxPasswordLength))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The URL, user name or password is too long.");
        }

        if (connection && !string.IsNullOrWhiteSpace(form.Url) && !IntegrationServer.TryNormalize(form.Url, out _))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter the controller's http(s) URL, for example https://192.168.1.1.");
        }

        return !string.IsNullOrWhiteSpace(form.SiteName) && !UnifiSettings.IsValidSite(form.SiteName.Trim())
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, "The site is its short name (letters, digits, - and _), for example default.")
            : null;
    }

    private static bool SameUrl(string? stored, string? submitted) =>
        IntegrationServer.TryNormalize(stored, out var before) && IntegrationServer.TryNormalize(submitted, out var after) &&
        string.Equals(before.AbsoluteUri, after.AbsoluteUri, StringComparison.Ordinal);

    private static string Text(JsonElement item, string name)
    {
        var text = item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
        return text.Length > 100 ? text[..100] : text;
    }
}
