using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>How the built-in gate decides who may open a <see cref="GatedApp"/>.</summary>
public enum GateMode
{
    /// <summary>Everything needs a signed-in user at or below the app's group (or on its allow lists).</summary>
    Gate,

    /// <summary>Clients on a LAN network pass without signing in; everyone else as in <see cref="Gate"/>.</summary>
    Lan,

    /// <summary>Only the listed path prefixes need sign-in; the rest of the app is open.</summary>
    Paths,

    /// <summary>Only clients on a LAN network reach the app (without signing in); everyone else gets a 403, never a sign-in page.</summary>
    LanOnly,

    /// <summary>
    /// No sign-in: everyone reaches the app and HomePort only routes (for apps with their own sign-in, such as Jellyfin).
    /// No identity headers are sent; path rules can still ask for sign-in on some paths.
    /// </summary>
    Open,
}

/// <summary>What a <see cref="GatePathRule"/> asks of requests under its prefix (stored as the name).</summary>
public enum GatePathAccess
{
    /// <summary>The app's own mode decides, as if there were no rule (to carve a path out of a shorter rule).</summary>
    App,

    /// <summary>Anyone, signed in or not.</summary>
    Public,

    /// <summary>A signed-in, allowed user, even on the LAN.</summary>
    SignIn,

    /// <summary>Only clients on a LAN network (without signing in); everyone else gets a 403.</summary>
    LanOnly,
}

/// <summary>A path prefix of a <see cref="GatedApp"/> with its own access rule (docs/gate.md "Path rules"). Stored as JSON on the app.</summary>
public sealed class GatePathRule
{
    /// <summary>A decoded path such as <c>/admin</c>, matched by whole segments and case-sensitively.</summary>
    [MaxLength(200)]
    public string Prefix { get; set; } = string.Empty;

    public GatePathAccess Access { get; set; }

    /// <summary>For <see cref="GatePathAccess.SignIn"/>: the highest group allowed instead of the app's (the app's allow lists then don't apply). Null uses the app's.</summary>
    public int? MinGroupId { get; set; }
}

/// <summary>Which way a <see cref="GateHeaderRule"/> works (stored as the name).</summary>
public enum GateHeaderDirection
{
    /// <summary>On requests the gate sends to the app.</summary>
    Request,

    /// <summary>On the app's answers to the browser.</summary>
    Response,
}

/// <summary>What a <see cref="GateHeaderRule"/> does (stored as the name).</summary>
public enum GateHeaderAction
{
    /// <summary>Replaces the header, or adds it when it isn't there.</summary>
    Set,

    /// <summary>Adds a value next to any already there.</summary>
    Add,

    Remove,
}

/// <summary>A header a <see cref="GatedApp"/> gets or sends that the gate changes (docs/gate.md "Header rules"). Stored as JSON on the app.</summary>
public sealed class GateHeaderRule
{
    public GateHeaderDirection Direction { get; set; }

    public GateHeaderAction Action { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>The value; null for <see cref="GateHeaderAction.Remove"/> and, in the database, always null for a <see cref="Secret"/> one.</summary>
    [MaxLength(4000)]
    public string? Value { get; set; }

    /// <summary>The value is a credential: it lives in <see cref="SecretStore"/> under <see cref="SecretKey"/>, never here.</summary>
    public bool Secret { get; set; }

    /// <summary>Random, new for every value typed; null while a secret has no value yet (a rule from an import file).</summary>
    [MaxLength(32)]
    public string? SecretKey { get; set; }
}

/// <summary>Whether the gate changes an app's answers so HomePort can show it in an iframe tab (stored as the number).</summary>
public enum GateFraming
{
    /// <summary>The app's own <c>X-Frame-Options</c> and <c>frame-ancestors</c> apply unchanged.</summary>
    AppDecides = 0,

    /// <summary>An app that limits framing may also be framed by HomePort's origin.</summary>
    AllowHomePort = 1,

    /// <summary>Only HomePort's origin (and the app itself, when it allowed that) may frame the app, even if it said nothing.</summary>
    OnlyHomePort = 2,

    /// <summary>
    /// The app's own framing headers apply unchanged; an answer without any gets HomePort's origin as the only one that may
    /// frame it. Once the app is docked through the gate, the gate adds nothing, as with <see cref="AppDecides"/>.
    /// </summary>
    AppOrHomePort = 3,
}

/// <summary>How the HomePort bar looks on a <see cref="GatedApp"/> with <see cref="GatedApp.InjectBar"/> on (stored as the number).</summary>
public enum GateBarStyle
{
    /// <summary>A small pill in a bottom corner (the default, and what the button always was).</summary>
    Pill = 0,

    /// <summary>A bar across the top of the page, like HomePort's own header.</summary>
    TopBar = 1,
}

/// <summary>Which of the browser's cookies the gate passes on to a <see cref="GatedApp"/> (stored as the number). HomePort's own sign-in cookies never pass.</summary>
public enum GateCookieForwarding
{
    /// <summary>Every cookie except HomePort's own, including other apps' cookies on a shared parent domain.</summary>
    All = 0,

    /// <summary>Only the cookies named in <see cref="GatedApp.CookieAllowList"/>.</summary>
    OnlyNamed = 1,
}

/// <summary>
/// A host the built-in gate proxies to a backend app (Gate/Proxy). Edited on Admin > Gate; only used while the
/// <c>gate.proxyEnabled</c> setting is on.
/// </summary>
public sealed class GatedApp
{
    public int Id { get; set; }

    /// <summary>
    /// The public host name, lower case without a trailing dot (<c>sonarr.example.com</c>). Unique among apps with a host of
    /// their own; HomePort's own host for path-mode apps (<see cref="PathPrefix"/>).
    /// </summary>
    [MaxLength(253)]
    public required string Host { get; set; }

    /// <summary>Where requests go, an http(s) URL such as <c>http://192.168.1.10:8989</c>.</summary>
    [MaxLength(2000)]
    public required string BackendUrl { get; set; }

    /// <summary>Allows a loopback or link-local backend (HomePort's own container, for example), which is refused otherwise.</summary>
    public bool AllowLocalBackend { get; set; }

    /// <summary>Accepts any TLS certificate from an https backend (a NAS with a self-signed certificate).</summary>
    public bool AcceptAnyCertificate { get; set; }

    public GateMode Mode { get; set; } = GateMode.Gate;

    /// <summary>The highest group allowed (0 Admin ... 998 anyone signed in). Admins only unless someone chooses otherwise.</summary>
    public int MinGroupId { get; set; } = GroupLevels.Admin;

    /// <summary>Users allowed even when their group is above <see cref="MinGroupId"/>.</summary>
    public List<int> AllowedUserIds { get; set; } = [];

    /// <summary>The settings section whose change tells a running HomePort to read its apps again.</summary>
    public const string ReloadSection = "gate.reload";

    /// <summary>Groups allowed even when they are above <see cref="MinGroupId"/>.</summary>
    public List<int> AllowedGroupIds { get; set; } = [];

    /// <summary>LAN networks for <see cref="GateMode.Lan"/>, <see cref="GateMode.LanOnly"/> and LAN-only path rules (CIDR). Empty means the gate's global LAN list.</summary>
    public List<string> LanCidrs { get; set; } = [];

    /// <summary>Path prefixes that need sign-in in <see cref="GateMode.Paths"/>, such as <c>/admin</c>.</summary>
    public List<string> PathPrefixes { get; set; } = [];

    /// <summary>Path prefixes with their own access rule, longest first, in any mode. Empty (the default) leaves the mode alone.</summary>
    public List<GatePathRule> PathRules { get; set; } = [];

    /// <summary>Headers the gate adds, sets or removes, in order. Empty (the default) changes nothing.</summary>
    public List<GateHeaderRule> HeaderRules { get; set; } = [];

    /// <summary>Sends the public host name to the backend instead of the backend's own.</summary>
    public bool PreserveHost { get; set; } = true;

    /// <summary>Passes the Organizr-compatible <c>organizr_token_*</c> cookie to the backend, for Organizr-era apps that read it. Off by default.</summary>
    public bool PassPortalCookies { get; set; }

    /// <summary>Which of the browser's cookies reach the app. <see cref="GateCookieForwarding.All"/> (the default) is how the gate always worked.</summary>
    public GateCookieForwarding ForwardCookies { get; set; }

    /// <summary>
    /// For <see cref="GateCookieForwarding.OnlyNamed"/>: the cookie names the app gets, such as <c>SonarrAuth</c> or
    /// <c>connect.sid</c>; a name ending in <c>*</c> covers every cookie starting with it. Compared exactly (cookie
    /// names are case-sensitive).
    /// </summary>
    public List<string> CookieAllowList { get; set; } = [];

    /// <summary>Uses a cookie of the app's own host, set through a redirect handshake, instead of the shared portal session.</summary>
    public bool HostOnlyCookie { get; set; }

    /// <summary>"Showing inside HomePort": rewrites the app's <c>frame-ancestors</c> for HomePort's origin (docs/gate.md).</summary>
    public GateFraming Framing { get; set; }

    /// <summary>More origins allowed to frame the app when <see cref="Framing"/> isn't <see cref="GateFraming.AppDecides"/>, such as <c>https://dash.example.com</c>.</summary>
    public List<string> ExtraFrameAncestors { get; set; } = [];

    /// <summary>On https requests, turns the app's <c>Location: http://&lt;its host&gt;/...</c> redirects into https (mixed content inside an https frame).</summary>
    public bool FixHttpRedirects { get; set; }

    /// <summary>
    /// Shows the app to the signed-in people the gate lets in, without a tab: on the front door's start page, or in the full
    /// portal's menu. Only for an app without a <see cref="TabId"/>; off for a new app.
    /// </summary>
    public bool ShowOnStartPage { get; set; }

    /// <summary>
    /// The gate tells the app who's signed in (<c>Remote-User</c>, <c>Remote-Email</c>, <c>Remote-Groups</c>,
    /// <c>Remote-Name</c>). On by default (existing rows too: the migration's default is true); an open app without
    /// sign-in paths never gets them either way, and whatever a browser sends under those names is always dropped.
    /// </summary>
    public bool SendIdentityHeaders { get; set; } = true;
    /// <summary>
    /// Adds the HomePort bar to the app's pages when they're opened in a window of their own
    /// (docs/gate.md). Off by default; <see cref="BarStyle"/> says how it looks.
    /// </summary>
    public bool InjectBar { get; set; }

    /// <summary>How the HomePort bar looks while <see cref="InjectBar"/> is on (stored as the number; 0, the pill, for older rows).</summary>
    public GateBarStyle BarStyle { get; set; }

    /// <summary>
    /// The top bar lies over the top of the app's page instead of pushing the page down. Off by default (the page is
    /// pushed down), so rows from before the top bar existed need no value.
    /// </summary>
    public bool BarOverlapsPage { get; set; }

    /// <summary>
    /// The tab HomePort made this app for (a tab that opens "this window, with a HomePort bar"); null for apps an admin
    /// added. Only these are created, changed and removed by the tab editor (docs/gate.md "HomePort bar and app addresses").
    /// </summary>
    public int? TabId { get; set; }

    /// <summary>
    /// Path mode: the app lives under this prefix on HomePort's own host (<c>/jellyfin</c>, no trailing slash) instead of
    /// a host of its own; <see cref="Host"/> is then HomePort's host. Null (the usual) for an app with its own host.
    /// </summary>
    [MaxLength(100)]
    public string? PathPrefix { get; set; }

    /// <summary>Path mode: the app gets paths without <see cref="PathPrefix"/> (for apps that only use relative URLs).</summary>
    public bool StripPathPrefix { get; set; }

    /// <summary>
    /// Path mode: an Admin confirmed once that they trust this app with HomePort sessions (it shares HomePort's origin).
    /// A path-mode app isn't served without it.
    /// </summary>
    public bool SameOriginConfirmed { get; set; }

    /// <summary>
    /// How long the gate waits for the app to send or take anything (idle time, not the length of a request) before it
    /// gives up: long polling, quiet WebSockets and slow exports need more. 10 to 86,400 seconds; 100 by default.
    /// </summary>
    public int ActivityTimeoutSeconds { get; set; } = 100;

    /// <summary>How long the gate waits to connect to the app, 1 to 300 seconds; null uses the gate's 5 seconds.</summary>
    public int? ConnectTimeoutSeconds { get; set; }

    /// <summary>The largest request body (upload) the gate passes on, in MB (1,048,576 bytes); null for no limit (the default).</summary>
    public int? MaxRequestBodyMegabytes { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Shows a maintenance page (503) instead of proxying.</summary>
    public bool Maintenance { get; set; }

    [MaxLength(500)]
    public string? MaintenanceMessage { get; set; }

    /// <summary>Who manages the app: people in HomePort, or a service integration such as Rigging.</summary>
    public ItemOwner Owner { get; set; }

    /// <summary>The owner's own name for it, for example a Rigging app id. Null for HomePort's own apps.</summary>
    [MaxLength(100)]
    public string? OwnerRef { get; set; }
}

/// <summary>
/// A one-time code of the gate's host-only cookie handshake: issued by HomePort to a signed-in session, redeemed once on
/// the app's host within a minute. The code itself never carries the session id.
/// </summary>
public sealed class GateHandshakeCode
{
    /// <summary>Random, URL-safe.</summary>
    [Key]
    [MaxLength(64)]
    public required string Id { get; set; }

    public int AppId { get; set; }

    [MaxLength(64)]
    public required string SessionId { get; set; }

    public DateTime Expires { get; set; }

    public bool Used { get; set; }
}
