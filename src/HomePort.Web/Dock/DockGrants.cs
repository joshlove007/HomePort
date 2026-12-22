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
        new("theme", "Light and dark mode", "Show {0} in HomePort's light or dark mode."),
        new("navigate", "Address and history", "Keep HomePort's address in step with the page open in {0}, so refresh, Back and bookmarks work."),
        new("sections", "Sections in the top bar", "Show {0}'s sections (such as My profile) in HomePort's top bar."),
        new("badge", "Tab badge", "Let {0} put a marker on its tab, such as \"Recovery not set up\"."),
        new("search", "Search", "Send what people type in HomePort's search to {0}, and show what it finds. {0} searches as the person signed in to it, with their rights."),
        new("shortcuts", "Ctrl+K", "Let Ctrl+K inside {0} open HomePort's search."),
    ];

    /// <summary>Browser features a docked app may be given in the iframe's <c>allow</c> (protocol §17).</summary>
    public static readonly DockChoice[] Permissions =
    [
        new("clipboard-write", "Clipboard", "Copy things to your clipboard."),
        new("publickey-credentials-get", "Passkeys", "Use passkeys."),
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
