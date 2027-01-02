using HomePort.Data;

namespace HomePort.Web.Tabs;

/// <summary>A sandbox token or <c>allow</c> feature the tab editor offers for Custom, with what it lets the app do.</summary>
internal sealed record FrameChoice(string Value, string Hint);

/// <summary>
/// The <c>sandbox</c>, <c>allow</c> and <c>referrerpolicy</c> attributes of one iframe tab, from its
/// <see cref="IframeSecurity"/> preset. Null means the attribute is left out; an empty <see cref="Sandbox"/> is a
/// sandbox that allows nothing. The presets come from testing real apps (docs/development.md "Iframe security").
/// </summary>
internal sealed record FramePolicy(string? Sandbox, string? Allow, string? ReferrerPolicy, bool Exact = false)
{
    /// <summary>Never handed to a Compatible tab, whatever <c>portal.iframeAllow</c> says; a tab that needs them uses Custom.</summary>
    internal static readonly string[] MediaFeatures = ["camera", "microphone", "display-capture"];

    public static FramePolicy Recommended { get; } = new(
        "allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals allow-top-navigation-by-user-activation",
        "fullscreen; autoplay; encrypted-media; picture-in-picture; clipboard-write",
        "no-referrer");

    public static FramePolicy Strict { get; } = new("allow-scripts allow-same-origin allow-forms", "fullscreen", "no-referrer", true);

    internal static readonly FrameChoice[] SandboxChoices =
    [
        new("allow-scripts", "Run its JavaScript. Almost every app needs this."),
        new("allow-same-origin", "Keep its own sign-in and settings. Apps behind the gate need this."),
        new("allow-forms", "Send forms, such as its sign-in page."),
        new("allow-popups", "Open new windows, such as sign-in popups and links that open elsewhere."),
        new("allow-popups-to-escape-sandbox", "Windows it opens work like normal pages, without these limits."),
        new("allow-downloads", "Download files."),
        new("allow-modals", "Show alert and confirm boxes."),
        new("allow-top-navigation-by-user-activation", "Replace HomePort with another page when you click a link in it."),
        new("allow-top-navigation", "Replace HomePort with any page, even without a click."),
        new("allow-pointer-lock", "Capture the mouse pointer, for remote desktops and consoles (noVNC, Guacamole)."),
        new("allow-presentation", "Cast to a TV or another screen."),
        new("allow-orientation-lock", "Lock the screen orientation on phones and tablets."),
    ];

    internal static readonly FrameChoice[] FeatureChoices =
    [
        new("fullscreen", "Go full screen, for video players and dashboards."),
        new("autoplay", "Play video and sound without a click first."),
        new("encrypted-media", "Play protected (DRM) video."),
        new("picture-in-picture", "Pop a video out into a small floating window."),
        new("clipboard-write", "Copy things to your clipboard."),
        new("clipboard-read", "Read your clipboard, for paste buttons."),
        new("web-share", "Use your device's share menu."),
        new("speaker-selection", "Choose which speaker plays its sound."),
        new("camera", "Use your camera, for video calls or scanners. The browser still asks."),
        new("microphone", "Use your microphone, for video calls or voice control. The browser still asks."),
        new("display-capture", "Share your screen. The browser still asks."),
        new("geolocation", "Know where you are. The browser still asks."),
    ];

    /// <summary>The <c>referrerpolicy</c> values Custom accepts, and what the app then learns about where it's shown.</summary>
    internal static readonly FrameChoice[] ReferrerChoices =
    [
        new("no-referrer", "Nothing: the app isn't told HomePort's address."),
        new("origin", "HomePort's address without the page."),
        new("strict-origin", "HomePort's address without the page, and nothing over http."),
        new("strict-origin-when-cross-origin", "HomePort's address without the page (the browser's usual)."),
        new("same-origin", "Nothing, unless the app is on HomePort's own address."),
    ];

    /// <summary>The <c>allow</c> features the tab is granted, one per entry (for the Permissions-Policy header).</summary>
    public IReadOnlyList<string> Features => PortalSettings.Tokens(Allow);

    /// <summary>The editor features explicitly denied for this preset, rather than left to the browser's defaults.</summary>
    public IReadOnlyList<string> DeniedFeatures
    {
        get
        {
            var restricted = Exact
                ? Hosting.SecurityHeaders.RestrictedFeatures.Concat(FeatureChoices.Select(choice => choice.Value)).Distinct()
                : Hosting.SecurityHeaders.RestrictedFeatures;
            return [.. restricted.Except(Features)];
        }
    }

    /// <summary>
    /// The <c>allow</c> attribute as rendered: <see cref="Allow"/>, then <c>&lt;feature&gt; 'none'</c> for every feature
    /// the portal's Permissions-Policy restricts that this tab isn't granted. Leaving a feature out isn't enough: camera,
    /// microphone and the rest default to <c>'self'</c> in a frame, so once another tab gets the camera (the page's
    /// policy then allows <c>self</c>), an app on HomePort's own origin could otherwise ask for it too.
    /// </summary>
    public string AllowAttribute
    {
        get
        {
            var granted = Features;
            var denied = DeniedFeatures.Select(feature => $"{feature} 'none'");
            return string.Join("; ", [.. granted, .. denied]);
        }
    }

    /// <summary>The attributes for <paramref name="tab"/>; <paramref name="portal"/> gives Compatible's, which is Strict while the portal's settings can't be read.</summary>
    public static FramePolicy For(Tab tab, PortalSettings portal) => tab.IframeSecurity switch
    {
        IframeSecurity.Compatible when portal.Damaged => Strict,
        IframeSecurity.Compatible => new(
            portal.SandboxAttribute(),
            Join(portal.AllowedFeatures().Except(MediaFeatures), "; "),
            null),
        IframeSecurity.Strict => Strict,
        IframeSecurity.Custom => new(
            tab.IframeSandbox is null ? null : string.Join(' ', PortalSettings.Tokens(tab.IframeSandbox)),
            Join(PortalSettings.Tokens(tab.IframeAllow), "; "),
            CleanReferrerPolicy(tab.IframeReferrerPolicy),
            true),
        // Recommended, and any number HomePort doesn't know.
        _ => Recommended,
    };

    /// <summary>
    /// Choosing Custom for the first time starts from what the tab had, so ticking one more box (the camera, say) doesn't
    /// mean rebuilding the rest by hand. A tab that wasn't sandboxed stays unsandboxed (null, not an empty sandbox).
    /// </summary>
    public static void StartCustom(Tab tab, PortalSettings portal)
    {
        if (tab.IframeSandbox is not null || tab.IframeAllow is not null || tab.IframeReferrerPolicy is not null)
        {
            return;
        }

        var current = For(tab, portal);
        tab.IframeSandbox = current.Sandbox;
        tab.IframeAllow = string.Join(' ', current.Features);
        tab.IframeReferrerPolicy = current.ReferrerPolicy;
    }

    /// <summary>One of <see cref="ReferrerChoices"/>, or null (the page's default) for anything else.</summary>
    internal static string? CleanReferrerPolicy(string? value)
    {
        var trimmed = value?.Trim().ToLowerInvariant();
        return ReferrerChoices.Any(choice => choice.Value == trimmed) ? trimmed : null;
    }

    /// <summary>One line on what a preset is for, for the tab editor.</summary>
    internal static string Describe(IframeSecurity security) => security switch
    {
        IframeSecurity.Compatible => "What Organizr allowed (the portal-wide settings), so the app can replace HomePort with any page without a click. Camera, microphone and screen sharing need Custom.",
        IframeSecurity.Strict => "Scripts, forms and its own sign-in only: no new windows, downloads or alert boxes. Some apps lose features.",
        IframeSecurity.Custom => "Choose exactly what the app may do below.",
        _ => "Works with most apps: sign-in, new windows and downloads, but the app can only replace HomePort when you click a link in it.",
    };

    internal static string Label(IframeSecurity security) => security switch
    {
        IframeSecurity.Compatible => "Compatible",
        IframeSecurity.Strict => "Strict",
        IframeSecurity.Custom => "Custom",
        _ => "Recommended",
    };

    /// <summary>Whether a space-separated list (a Custom tab's sandbox or allow) has <paramref name="token"/>.</summary>
    internal static bool HasToken(string? list, string token) => PortalSettings.Tokens(list).Contains(token);

    /// <summary>
    /// The list with <paramref name="token"/> added or removed, cleaned up by the same filter as the portal settings and
    /// in the editor's order (<paramref name="order"/>); tokens the editor doesn't offer stay, after those.
    /// </summary>
    internal static string WithToken(string? list, string token, bool on, IReadOnlyList<FrameChoice> order)
    {
        var tokens = PortalSettings.Tokens(list);
        tokens.Remove(token);
        if (on)
        {
            tokens.AddRange(PortalSettings.Tokens(token));
        }

        var known = order.Select(choice => choice.Value).ToList();
        return string.Join(' ', tokens.OrderBy(t => known.IndexOf(t) is var i and >= 0 ? i : int.MaxValue));
    }

    private static string? Join(IEnumerable<string> tokens, string separator)
    {
        var list = tokens.ToList();
        return list.Count == 0 ? null : string.Join(separator, list);
    }
}
