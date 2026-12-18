using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Bookmarks;

/// <summary>
/// The Bookmarks plugin and its homepage widget, stored as the <c>bookmarks</c> section (docs/import.md). The widget's
/// refresh interval (<c>refreshMs</c>) lives in the same section and is read by the homepage framework.
/// </summary>
internal sealed class BookmarksSettings
{
    public const string Section = "bookmarks";

    /// <summary>The widget's title when no header is set.</summary>
    public const string DefaultHeader = "Bookmarks";

    /// <summary>Organizr's <c>BOOKMARK-enabled</c>: without it the routes do nothing, the tab and the widget stay empty.</summary>
    public bool PluginEnabled { get; set; }

    /// <summary>The widget's title; null shows <see cref="DefaultHeader"/>.</summary>
    public string? Header { get; set; }

    /// <summary>Whether the widget shows its title; null (never set) shows it.</summary>
    public bool? HeaderToggle { get; set; }

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(Header) ? DefaultHeader : Header.Trim();

    [JsonIgnore]
    public bool ShowTitle => HeaderToggle ?? true;

    /// <summary>The saved settings. A section that can't be read counts as never saved, so the plugin stays off.</summary>
    public static async Task<BookmarksSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<BookmarksSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new BookmarksSettings();
        }
    }
}
