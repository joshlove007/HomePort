using System.Net;
using HomePort.Data;
using HomePort.Web.Address;

namespace HomePort.Web.Hosting;

/// <summary>
/// Bootstrap settings, read from the <c>HomePort</c> configuration section (environment variables <c>HomePort__...</c>).
/// Everything else is edited in the UI and stored in the database. The address settings (<see cref="PublicUrl"/>,
/// <see cref="TrustedProxyNetworks"/>, <see cref="FrameAncestors"/>, <see cref="CookieDomain"/>, <see cref="AdditionalHosts"/>)
/// can be changed there too (<see cref="AddressSettings"/>): they read as the values in use now, so ask each time instead
/// of keeping a copy.
/// </summary>
internal sealed class HomePortOptions
{
    public const string SectionName = "HomePort";

    private readonly List<string> _networks = [];
    private readonly List<string> _frameAncestors = [];
    private readonly List<string> _additionalHosts = [];
    private string? _publicUrl;
    private string? _cookieDomain;
    private AddressSnapshot? _address;
    private KnownTrial? _knownTrial;

    /// <summary>
    /// Where the database, keys and backups live. The container image sets <c>/config</c>; when empty it's
    /// <c>App_Data</c> under the content root (handy in development). Resolved to a full path at startup.
    /// </summary>
    public string? DataPath { get; set; }

    /// <summary>
    /// The only folder a setting may read a secret from with <c>file:</c> (docs/deploy.md "Secrets"). Not in the UI on
    /// purpose: it's for whoever runs the server to decide which files HomePort's settings can reach.
    /// </summary>
    public string SecretFileFolder { get; set; } = SecretFileRule.DefaultFolder;

    /// <summary>
    /// Networks whose X-Forwarded-For / -Proto / -Host headers are trusted (the reverse proxy). Defaults to loopback
    /// only, so nobody else on the network can fake their address, scheme or host. Behind a proxy in another container
    /// or on another machine, add its network, for example <c>HomePort__TrustedProxyNetworks__0=172.16.0.0/12</c>.
    /// </summary>
    public IList<string> TrustedProxyNetworks => Volatile.Read(ref _address)?.TrustedProxyNetworks ?? _networks;

    /// <summary>The address people use to reach HomePort, for example <c>https://homepage.example.com</c>. Used for links HomePort builds for others (sign-in redirects).</summary>
    public string? PublicUrl
    {
        get => Volatile.Read(ref _address) is { } address ? address.PublicUrl : _publicUrl;
        set => (_publicUrl, _address) = (value, null);
    }

    /// <summary>
    /// Domain for the session cookie, for example <c>.example.com</c> to share it with apps on sibling subdomains.
    /// Empty means host-only, the safest choice.
    /// </summary>
    public string? CookieDomain
    {
        get => Volatile.Read(ref _address) is { } address ? address.CookieDomain : _cookieDomain;
        set => (_cookieDomain, _address) = (value, null);
    }

    /// <summary>Origins allowed to show HomePort in a frame. Empty means only HomePort itself.</summary>
    public IList<string> FrameAncestors => Volatile.Read(ref _address)?.FrameAncestors ?? _frameAncestors;

    /// <summary>
    /// Other host names HomePort itself answers to, besides <see cref="PublicUrl"/>'s (a test name such as
    /// <c>homeport-test.example.com</c>). Loopback names and addresses always work; see <see cref="UnknownHosts"/>.
    /// </summary>
    public IList<string> AdditionalHosts => Volatile.Read(ref _address)?.AdditionalHosts ?? _additionalHosts;

    /// <summary>
    /// What a request gets whose host is neither <see cref="PublicUrl"/>'s, nor in <see cref="AdditionalHosts"/>, nor
    /// loopback, nor a gated app's (only while <see cref="PublicUrl"/> is set): a plain 404 by default.
    /// </summary>
    public UnknownHostAnswer UnknownHosts { get; set; } = UnknownHostAnswer.NotFound;

    /// <summary>One JSON line per request through the built-in gate on standard output (docs/gate.md "Access log"). Off by default.</summary>
    public bool GateAccessLog { get; set; }

    /// <summary>
    /// Once a day, ask Docker Hub whether a newer HomePort image is published (docs/deploy.md "Upgrades"). Nothing but
    /// the image's tag names is sent. <c>HomePort__UpdateCheck=false</c> turns it off.
    /// </summary>
    public bool UpdateCheck { get; set; } = true;

    internal static readonly string[] DefaultTrustedProxyNetworks =
    [
        "127.0.0.0/8",
        "::1/128",
    ];

    /// <summary>The networks trusted now. For a decision about one request use <see cref="TrustedProxy.Networks"/>.</summary>
    internal IReadOnlyList<IPNetwork> GetTrustedProxyNetworks() => Address.Networks;

    /// <summary>The address settings from the environment (Compose), whatever is saved in the database.</summary>
    internal AddressValues Compose => new()
    {
        PublicUrl = _publicUrl,
        TrustedProxyNetworks = [.. _networks],
        FrameAncestors = [.. _frameAncestors],
        CookieDomain = _cookieDomain,
        AdditionalHosts = [.. _additionalHosts],
    };

    /// <summary>The address settings in use now, as one set.</summary>
    internal AddressSnapshot Address => Volatile.Read(ref _address) ?? AddressSnapshot.FromCompose(Compose);

    internal void Apply(AddressSnapshot address) => Volatile.Write(ref _address, address);

    /// <summary>The address change that's waiting, kept by <see cref="AddressChanges"/>; null when none is.</summary>
    internal KnownTrial? KnownTrial
    {
        get => Volatile.Read(ref _knownTrial);
        set => Volatile.Write(ref _knownTrial, value);
    }

    /// <summary>The trusted proxy the last forwarded request came through, for the admin page to show.</summary>
    internal IPAddress? LastProxy { get; set; }

    /// <summary>The untrusted address whose forwarding headers were ignored last. Anyone can send those, so it's only shown.</summary>
    internal IPAddress? LastIgnoredProxy { get; set; }

    /// <summary>The data folder as a full path; set once at startup.</summary>
    internal string ResolvedDataPath { get; private set; } = string.Empty;

    internal static HomePortOptions Load(IConfiguration configuration, string contentRoot)
    {
        var options = new HomePortOptions();
        configuration.GetSection(SectionName).Bind(options);
        options.ResolvedDataPath = Path.GetFullPath(string.IsNullOrWhiteSpace(options.DataPath) ? Path.Combine(contentRoot, "App_Data") : options.DataPath);

        if (!string.IsNullOrWhiteSpace(options.PublicUrl) &&
            (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) || !url.HasValidHost()))
        {
            throw new InvalidOperationException($"{SectionName}:PublicUrl must be an absolute http(s) URL like https://homepage.example.com");
        }

        if (options._networks.Find(entry => !IPNetwork.TryParse(entry, out _)) is { } network)
        {
            throw new InvalidOperationException($"{SectionName}:TrustedProxyNetworks must list networks like 172.17.0.1/32, not \"{network}\".");
        }

        options.Apply(AddressSnapshot.FromCompose(options.Compose));

        return options;
    }
}

/// <summary>The answer for a host HomePort doesn't know (<see cref="HomePortOptions.UnknownHosts"/>).</summary>
internal enum UnknownHostAnswer
{
    /// <summary>A plain 404, nothing of HomePort's.</summary>
    NotFound,

    /// <summary>A redirect to <see cref="HomePortOptions.PublicUrl"/>'s start page.</summary>
    Redirect,

    /// <summary>HomePort answers on any name (how it worked before the check existed).</summary>
    Allow,
}
