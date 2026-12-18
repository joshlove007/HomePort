using System.Text.Json.Serialization;

namespace HomePort.Web.Tabs;

/// <summary>
/// How the portal shows tabs, stored as the <c>portal</c> settings section. Names and defaults follow the Organizr keys
/// in docs/spec/settings.md "Appearance &amp; navigation".
/// </summary>
internal sealed class PortalSettings
{
    public const string Section = "portal";

    /// <summary><c>top</c> or <c>bottom</c>: where tabs without a category go in the menu.</summary>
    public string UnsortedTabs { get; set; } = "top";

    /// <summary>Comma-separated <c>sandbox</c> tokens for iframe tabs. Empty means no sandbox attribute.</summary>
    public string Sandbox { get; set; } =
        "allow-presentation,allow-forms,allow-same-origin,allow-pointer-lock,allow-scripts,allow-popups,allow-modals," +
        "allow-top-navigation,allow-downloads,allow-orientation-lock,allow-popups-to-escape-sandbox," +
        "allow-top-navigation-by-user-activation";

    /// <summary>Comma-separated permissions for the iframe <c>allow</c> attribute.</summary>
    public string IframeAllow { get; set; } =
        "fullscreen,autoplay,clipboard-read,clipboard-write,camera,microphone,speaker-selection,display-capture," +
        "web-share,encrypted-media,picture-in-picture";

    /// <summary>Open every menu category when the portal loads.</summary>
    public bool ExpandCategoriesByDefault { get; set; }

    /// <summary>Opening a menu category closes the others.</summary>
    public bool AutoCollapseCategories { get; set; }

    [JsonIgnore]
    public bool UnsortedAtBottom => string.Equals(UnsortedTabs?.Trim(), "bottom", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>sandbox</c> attribute value, or null for none.</summary>
    public string? SandboxAttribute() => JoinTokens(Sandbox, " ");

    /// <summary>The <c>allow</c> attribute value (a feature policy list), or null for none.</summary>
    public string? AllowAttribute() => JoinTokens(IframeAllow, "; ");

    // Only lowercase words with dashes get through, so a setting can't smuggle anything else into the attribute.
    private static string? JoinTokens(string? list, string separator)
    {
        var tokens = (list ?? string.Empty)
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.ToLowerInvariant())
            .Where(token => token.All(c => char.IsAsciiLetterLower(c) || c == '-'))
            .Distinct()
            .ToList();
        return tokens.Count == 0 ? null : string.Join(separator, tokens);
    }
}
