using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Admin;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>The changes the homepage admin page makes, kept here so they're testable without a browser.</summary>
internal static class HomepageRules
{
    /// <summary>Longest refresh interval an admin can set: a day.</summary>
    public const int MaxRefreshSeconds = 86_400;


    /// <summary>
    /// The widget's item, created (switched off, at the widget's default position, for its default group, User unless
    /// it says otherwise) when it has none yet. Added to <paramref name="db"/>, not saved.
    /// </summary>
    public static async Task<HomepageItem> EnsureItemAsync(HomePortDb db, HomepageWidgetInfo widget, CancellationToken cancellationToken)
    {
        var item = await db.HomepageItems
            .Where(i => i.Type == widget.Type)
            .OrderBy(i => i.Order).ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (item is null)
        {
            item = new HomepageItem { Type = widget.Type, Enabled = false, Order = widget.Attribute.Order, RequiredGroupId = widget.Attribute.DefaultGroupId };
            db.HomepageItems.Add(item);
        }

        return item;
    }

    /// <summary>Switches a widget on or off and sets who sees it (a group id, 998 for any signed-in user, 999 for everyone).</summary>
    public static async Task<AdminError?> SaveItemAsync(HomePortDb db, HomepageWidgetInfo widget, bool enabled, int requiredGroupId, CancellationToken cancellationToken)
    {
        if (requiredGroupId != GroupLevels.AnySignedIn && !await db.Groups.AnyAsync(g => g.Id == requiredGroupId, cancellationToken))
        {
            return AdminError.Invalid("Group");
        }

        var item = await EnsureItemAsync(db, widget, cancellationToken);
        item.Enabled = enabled;
        item.RequiredGroupId = requiredGroupId;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Puts the widgets in the order given (by type; unknown types are ignored), numbering them 1, 2, 3... and creating
    /// items for widgets that had none. Items not named keep their place after the named ones.
    /// </summary>
    public static async Task ReorderAsync(HomePortDb db, HomepageWidgets widgets, IReadOnlyList<string> types, CancellationToken cancellationToken)
    {
        var order = 0;
        var placed = new HashSet<int>();
        foreach (var type in types.Distinct(StringComparer.Ordinal))
        {
            var widget = widgets.Find(type);
            var item = widget is not null && widget.Type == type
                ? await EnsureItemAsync(db, widget, cancellationToken)
                : await db.HomepageItems.Where(i => i.Type == type).OrderBy(i => i.Order).ThenBy(i => i.Id).FirstOrDefaultAsync(cancellationToken);
            if (item is not null)
            {
                item.Order = ++order;
                placed.Add(item.Id);
            }
        }

        var rest = await db.HomepageItems.OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var item in rest.Where(i => i.Id != 0 && !placed.Contains(i.Id)))
        {
            item.Order = ++order;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Sets the widget's refresh interval in its settings section (null goes back to the widget's default, 0 loads
    /// once), keeping every other setting in the section as it is.
    /// </summary>
    public static async Task<AdminError?> SetRefreshAsync(SettingsStore settings, HomepageWidgetInfo widget, int? seconds, CancellationToken cancellationToken)
    {
        if (seconds is < 0 or > MaxRefreshSeconds || seconds is > 0 and < HomepageCards.MinRefreshMs / 1000)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {MaxRefreshSeconds} seconds, or 0 to load once.");
        }

        // Read as a plain dictionary so the widget's other settings (whatever its class has) are written back untouched.
        var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(widget.SettingsSection, cancellationToken);
        if (seconds is { } value)
        {
            section[widget.Attribute.RefreshSetting] = JsonValue.Create(value * 1000);
        }
        else
        {
            section.Remove(widget.Attribute.RefreshSetting);
        }

        await settings.SaveAsync(widget.SettingsSection, section, cancellationToken);
        return null;
    }

    /// <summary>
    /// Stores an uploaded CA certificate (PEM or DER, at most 64 KB, no private key) as PEM. It's written to a
    /// temporary file next to the CA and then moved over it, so the CA file is never read half-written and a failed
    /// write leaves the previous one in place. <paramref name="writeFile"/> replaces the write in tests.
    /// </summary>
    public static async Task<AdminError?> SaveCustomCaAsync(
        HomePortOptions options, byte[] upload, CancellationToken cancellationToken, Func<string, string, CancellationToken, Task>? writeFile = null)
    {
        if (CustomCertificateAuthority.Parse(upload) is not { } certificates)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Upload a CA certificate (PEM or DER, at most 64 KB) without a private key.");
        }

        var path = HomepageSetup.CustomCaPath(options);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await (writeFile ?? File.WriteAllTextAsync)(temporary, CustomCertificateAuthority.ToPem(certificates), cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return null;
    }

    public static void RemoveCustomCa(HomePortOptions options) => File.Delete(HomepageSetup.CustomCaPath(options));
}
