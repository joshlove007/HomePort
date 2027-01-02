namespace HomePort.Web.Dock;

/// <summary>A grantable thing an app can ask for, with what it means in plain words for the pairing screen.</summary>
internal sealed record DockChoice(string Token, string Label, string Words);

/// <summary>What HomePort, as a Dock host, implements and is willing to grant (protocol §5, §13.4, §17).</summary>
internal static class DockGrants
{
    /// <summary>The wire versions HomePort speaks.</summary>
    public static readonly int[] Versions = [1];

    /// <summary>Every capability HomePort implements, with what granting it shares. {0} is the app's name.</summary>
    public static readonly DockChoice[] Capabilities =
    [
        new("theme", "Light and dark mode", "Share HomePort's light or dark mode with {0}."),
        new("navigate", "Address and history", "Keep {0}'s page in HomePort's address bar, so refresh, Back and bookmarks work."),
        new("sections", "Sections in the menu", "Show {0}'s sections (such as My profile) in HomePort's menu."),
        new("badge", "Tab badge", "Show {0}'s alerts on its tab, such as \"Recovery not set up\", also while the tab isn't open when the app offers badge reads."),
        new("search", "Search", "Add {0}'s results to HomePort's search. {0} sees what people type when they search, and searches with their rights there."),
        new("shortcuts", "Ctrl+K", "Let Ctrl+K inside {0} open HomePort's search."),
        new("surfaces", "Cards in HomePort's pages", "Show {0}'s own cards inside HomePort's account and admin pages."),
        new("status", "Account status", "Show {0}'s account status (locked, password expiry, recovery and second factor) in Admin › Users and on each person's Security page. Read from their browser with their {0} sign-in, for their own account and the ones they manage there."),
        new("changes", "News of changes", "Let {0} say when a person or group changed there, so HomePort asks {0} for its people sooner. It never says who did what."),
    ];

    /// <summary>
    /// The surfaces HomePort has a place for (protocol §8.3), with where each appears. Granted one by one; the
    /// <c>surfaces</c> capability goes with them. {0} is the app's name.
    /// </summary>
    public static readonly DockChoice[] Surfaces =
    [
        new("account.profile", "Profile card", "{0}'s card for each person's directory details, on Account › Profile."),
        new("account.security", "Password card", "{0}'s password and sign-in security card, on Account › Security."),
        new("admin.user", "User editor card", "{0}'s directory actions for the person being edited, in Admin › Users. It tells {0} which person that is."),
        new("admin.group", "Group editor card", "{0}'s directory actions for a group, in Admin › Groups. It tells {0} which group that is."),
        new("rigging.wire", "Wiring card", "{0}'s form for wiring an app up, when adding a tab in Admin › Tabs. It tells {0} the host name of the address being added."),
    ];

    /// <summary>The cards an app offers that HomePort has a place for, which are the ones an Admin can allow. None without the <c>surfaces</c> capability.</summary>
    public static IEnumerable<DockChoice> OfferedSurfaces(DockManifest? manifest) =>
        manifest?.Capabilities.Contains("surfaces") == true ? Surfaces.Where(c => manifest.Surfaces.Any(s => s.Name == c.Token)) : [];

    /// <summary>The cards an update newly offers, also when the app listed them before without the capability.</summary>
    public static IReadOnlyList<string> NewSurfaces(DockManifest? before, DockManifest manifest) =>
        [.. OfferedSurfaces(manifest).Except(OfferedSurfaces(before)).Select(c => c.Token)];

    /// <summary>The capabilities that apply in a surface frame (protocol §8.3); the rest don't.</summary>
    public static readonly string[] SurfaceCapabilities = ["theme", "surfaces", "changes"];

    /// <summary>
    /// Browser features a docked app may be given in the iframe's <c>allow</c> (protocol §17). Passkeys
    /// (<c>publickey-credentials-get</c> and <c>-create</c>, optional again since 1.3) aren't offered yet: asking for them
    /// changes nothing, and everything that reads grants keeps only these.
    /// </summary>
    public static readonly DockChoice[] Permissions =
    [
        new("clipboard-write", "Clipboard", "Copy things to your clipboard."),
        new("fullscreen", "Full screen", "Go full screen."),
    ];

    /// <summary>The only extra sandbox tokens a docked app may be given (protocol §13.4).</summary>
    public static readonly DockChoice[] Sandbox =
    [
        new("allow-downloads", "Downloads", "Download files, such as exports and recovery codes."),
        new("allow-modals", "Print and alert boxes", "Show print, alert and confirm boxes."),
    ];

    /// <summary>The sandbox every docked app gets (protocol §13.4); never any top navigation.</summary>
    public const string BaseSandbox = "allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox";

    public static IEnumerable<string> Known(IEnumerable<string> tokens, DockChoice[] choices) =>
        choices.Select(choice => choice.Token).Where(tokens.Contains);

    public static string Words(DockChoice choice, string appName) => string.Format(System.Globalization.CultureInfo.InvariantCulture, choice.Words, appName);
}
