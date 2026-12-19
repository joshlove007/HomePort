using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.CustomHtml;

/// <summary>
/// What the custom HTML settings page does, testable without a browser. A block's HTML and whether its scripts may run
/// are an admin's alone (as <c>customHTML01</c>... are in the config API); co-admins may change its title and height.
/// Every save is audited with the names of what changed, never the HTML.
/// </summary>
internal static class CustomHtmlAdmin
{
    /// <summary>Saves block <paramref name="block"/>. A co-admin's HTML and script choice are ignored: the stored ones stay.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, TimeProvider time, CurrentUser caller, int block, CustomHtmlSettings submitted, CancellationToken cancellationToken)
    {
        if (block is < 1 or > CustomHtmlSettings.Blocks)
        {
            return AdminError.Invalid("Block");
        }

        var section = CustomHtmlSettings.SectionFor(block);
        var stored = await settings.GetAsync<CustomHtmlSettings>(section, cancellationToken);
        var next = Effective(submitted, stored, caller);
        if (Validate(next) is { } invalid)
        {
            return invalid;
        }

        var changed = Changes(stored, next);
        if (changed.Count == 0)
        {
            return null;
        }

        await settings.SaveAsync(section, next, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", $"Custom HTML {block}: {string.Join(", ", changed)}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    internal static CustomHtmlSettings Effective(CustomHtmlSettings submitted, CustomHtmlSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return new CustomHtmlSettings
        {
            Html = admin ? submitted.Html ?? string.Empty : stored.Html,
            AllowScripts = admin ? submitted.AllowScripts : stored.AllowScripts,
            Title = submitted.Title?.Trim() ?? string.Empty,
            Height = submitted.Height,
        };
    }

    internal static AdminError? Validate(CustomHtmlSettings settings)
    {
        if (settings.Html.Length > CustomHtmlSettings.MaxHtmlLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the HTML to {CustomHtmlSettings.MaxHtmlLength:N0} characters.");
        }

        if (settings.Title.Length > CustomHtmlSettings.MaxTitleLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {CustomHtmlSettings.MaxTitleLength} characters.");
        }

        return settings.Height is < CustomHtmlSettings.MinHeight or > CustomHtmlSettings.MaxHeight
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"Make the height {CustomHtmlSettings.MinHeight} to {CustomHtmlSettings.MaxHeight} pixels.")
            : null;
    }

    private static List<string> Changes(CustomHtmlSettings before, CustomHtmlSettings after)
    {
        var changed = new List<string>();
        if (before.Html != after.Html)
        {
            changed.Add("html");
        }

        if (before.AllowScripts != after.AllowScripts)
        {
            changed.Add(after.AllowScripts ? "scripts allowed" : "scripts blocked");
        }

        if (before.Title != after.Title)
        {
            changed.Add("title");
        }

        if (before.Height != after.Height)
        {
            changed.Add("height");
        }

        return changed;
    }
}
