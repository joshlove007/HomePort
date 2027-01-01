using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's remaining admin and housekeeping routes (docs/spec/api/index.md): images and icons, backups, the journal
/// mode and logs, host ping, the custom CA upload, PHP Mailer, the homepage item debug dump, and empty lists for
/// Organizr features HomePort doesn't have (news, themes). Routes for things HomePort deliberately doesn't do (self-update,
/// the setup wizard, marketplaces, upstream sponsor and help content, Organizr's own HTML pages and settings forms)
/// answer 501 "not supported", after the spec's level check. None of them fetches or runs anything.
/// </summary>
internal static class OpsCompatEndpoints
{
    public static void MapOpsCompat(this RouteGroupBuilder api)
    {
        api.MapImagesCompat();
        api.MapMaintenanceCompat();
        api.MapPingCompat();
        api.MapMailCompat();

        api.MapPost("/certificate/custom", UploadCertificateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapGet("/settings/homepage/{item}/debug", HomepageItemDebugAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/news", () => OrganizrResponse.Success(Array.Empty<object>())).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/themes", () => OrganizrResponse.Success(Array.Empty<object>())).RequireCompatGroup(GroupLevels.CoAdmin);

        const string Marketplace = "Plugin and theme marketplaces are not supported in HomePort: it never installs third-party code";
        const string Update = "Self-update is not supported in HomePort: update the container image instead";
        const string Forms = "Organizr's settings forms are not supported in HomePort: use its admin pages, or GET and PUT /api/v2/config";
        NotSupported(api, "GET", "/themes/marketplace", GroupLevels.CoAdmin, Marketplace);
        NotSupported(api, "POST", "/themes/manage/{theme}", GroupLevels.CoAdmin, Marketplace);
        NotSupported(api, "DELETE", "/themes/manage/{theme}", GroupLevels.CoAdmin, Marketplace);
        NotSupported(api, "GET", "/plugins/marketplace", GroupLevels.CoAdmin, Marketplace);
        NotSupported(api, "POST", "/plugins/manage/{plugin}", GroupLevels.CoAdmin, Marketplace);
        NotSupported(api, "DELETE", "/plugins/manage/{plugin}", GroupLevels.CoAdmin, Marketplace);
        foreach (var path in new[] { "/update", "/update/docker", "/update/windows", "/update/linux", "/update/download/{branch}",
                     "/update/unzip/{branch}", "/update/move/{branch}", "/update/cleanup/{branch}", "/update/migrate/{version}", "/update/reset/{feature}" })
        {
            NotSupported(api, "GET", path, GroupLevels.CoAdmin, Update);
        }

        foreach (var form in new[] { "appearance", "plugin", "theme", "main", "sso" })
        {
            NotSupported(api, "GET", "/settings/" + form, GroupLevels.CoAdmin, Forms);
        }

        NotSupported(api, "POST", "/news/{id}", GroupLevels.CoAdmin, "News is not supported in HomePort");
        NotSupported(api, "GET", "/help/smtp", GroupLevels.CoAdmin, "SMTP presets are not supported in HomePort: enter the server on the Email admin page");
        NotSupported(api, "POST", "/plugins/php-mailer/email/send", GroupLevels.CoAdmin, "Sending email to users is not supported in HomePort");
        NotSupported(api, "POST", "/wizard", GroupLevels.Guest,
            "The setup wizard is not supported in HomePort: create the first Admin with the admin create-admin command, or import from Organizr");
        NotSupported(api, "GET", "/organizr/{page}/{var1?}/{var2?}", GroupLevels.Guest, "Organizr's own pages are not supported in HomePort");
        foreach (var path in new[] { "/sponsors/opencollective", "/sponsors/github", "/sponsors/all", "/rox" })
        {
            NotSupported(api, "GET", path, GroupLevels.Guest, "Upstream Organizr content is not supported in HomePort");
        }
    }

    private static void NotSupported(RouteGroupBuilder api, string method, string pattern, int level, string message) =>
        api.MapMethods(pattern, [method], () => OrganizrResponse.Error(message, StatusCodes.Status501NotImplemented)).RequireCompatGroup(level);

    /// <summary>The CA file as multipart (<c>file</c>, or the first file); the same check and audit as the Homepage admin page.</summary>
    private static async Task<IResult> UploadCertificateAsync(HttpContext http, HomePortOptions options, HomePortDb db, TimeProvider time)
    {
        if (!http.Request.HasFormContentType)
        {
            return AdminError.NotSupplied("file").ToCompatResult();
        }

        if (http.Request.ContentLength > CustomCertificateAuthority.MaxFileBytes + (64 * 1024))
        {
            return OrganizrResponse.Error("Upload a CA certificate of at most 64 KB", StatusCodes.Status413PayloadTooLarge);
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if ((form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null)) is not { Length: > 0 } file)
        {
            return AdminError.NotSupplied("file").ToCompatResult();
        }

        if (file.Length > CustomCertificateAuthority.MaxFileBytes)
        {
            return OrganizrResponse.Error("Upload a CA certificate of at most 64 KB", StatusCodes.Status413PayloadTooLarge);
        }

        using var buffer = new MemoryStream();
        await using (var stream = file.OpenReadStream())
        {
            await stream.CopyToAsync(buffer, http.RequestAborted);
        }

        var caller = CompatCaller.From(http);
        if (CompatCaller.IsPerson(http, caller))
        {
            var (stamp, unconfirmed) = await Auth.Oidc.SignInProof.ForApiAsync(
                http, caller, ConfirmGroup.Apps, form["code"], form["current_password"], "changing the CA HomePort trusts", passwordField: "current_password");
            db.ChangeTracker.Clear();
            if ((unconfirmed ?? await Auth.Oidc.SignInProof.StillAsync(db, caller, stamp, http.RequestAborted)) is { } refused)
            {
                return refused.ToCompatResult();
            }
        }

        if (await SaveCheck.RefusalAsync(db, http.RequestAborted) is { } gone)
        {
            return gone.ToCompatResult();
        }

        if (await HomepageRules.SaveCustomCaAsync(options, buffer.ToArray(), http.RequestAborted) is { } error)
        {
            return error.ToCompatResult();
        }

        AdminAudit.Add(db, caller, time, "homepage.customca", "Custom CA certificate uploaded");
        await db.SaveChangesAsync(http.RequestAborted);
        return OrganizrResponse.Success(null, "Custom certificate uploaded");
    }

    /// <summary>
    /// The config keys of one homepage item (a registered widget, <see cref="HomepageWidgets"/>; anything else is 404), as
    /// <c>GET /api/v2/config</c> shows them (secrets read <c>***Secure***</c>): every key the settings map puts in the
    /// widget's settings section (<see cref="HomepageWidgetInfo.SettingsSection"/>, shared by the queue widgets and their
    /// app) or its secrets, its enabled, group and order keys, and keys starting with the item's name,
    /// <c>homepage&lt;item&gt;</c> or <c>homepageOrder&lt;item&gt;</c>.
    /// </summary>
    private static async Task<IResult> HomepageItemDebugAsync(string item, HttpContext http, HomePortDb db, HomepageWidgets widgets, CancellationToken cancellationToken)
    {
        var name = item.Trim();
        if (name.Length is 0 or > 50 || !name.All(char.IsAsciiLetterOrDigit) || widgets.Find(name) is not { } widget)
        {
            return OrganizrResponse.Error("Homepage item not found", StatusCodes.Status404NotFound);
        }

        var section = widget.SettingsSection;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { widget.EnabledKey };
        if (SettingsMap.Widgets.FirstOrDefault(rule => string.Equals(rule.Type, widget.Type, StringComparison.OrdinalIgnoreCase)) is { } rule)
        {
            keys.UnionWith([rule.EnabledKey, rule.GroupKey, .. rule.OrderKeys.Select(order => order.Key)]);
        }

        keys.UnionWith(SettingsMap.Settings.Where(setting => setting.Section == section).Select(setting => setting.Key));
        keys.UnionWith(SettingsMap.Secrets.Where(secret => secret.Name.StartsWith(section + ".", StringComparison.Ordinal)).Select(secret => secret.Key));
        string[] prefixes = [name, "homepage" + name, "homepageOrder" + name];
        var config = await ConfigCompatEndpoints.ReadAsync(http, db, cancellationToken);
        var settings = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (key, value) in config)
        {
            if (keys.Contains(key) || prefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                settings[key] = value;
            }
        }

        return OrganizrResponse.Success(settings, $"Settings of {name}");
    }
}
