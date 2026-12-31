using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.SelfService;

/// <summary>
/// An optional outside password portal (SHIP, PWM or any other) where directory accounts change or reset their password
/// (<c>signin.selfservice</c> → <c>passwordPortal</c>, edited on <c>/admin/recovery</c>). Empty <see cref="Url"/> means
/// none, and everything behaves as without it. The paths are added to the URL, so a portal under a sub-path works too.
/// Links are checked again whenever they're read, so a value that got in some other way (a restore, say) never shows.
/// </summary>
internal sealed class PasswordPortalSettings
{
    public const string DefaultName = "your password portal";
    public const int NameLimit = 60;
    public const int UrlLimit = 500;
    public const int PathLimit = 200;

    /// <summary>https, or http to a LAN address; no user name or password, query or fragment.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>What pages call it ("Change it in SHIP"); <see cref="DefaultName"/> when empty.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>"Forgot password?" page, for example <c>/forgot</c>. Empty: no fallback link for it.</summary>
    public string Forgot { get; set; } = string.Empty;

    /// <summary>"Change your password" page, for example <c>/password</c>. Empty: the portal's own address.</summary>
    public string Change { get; set; } = string.Empty;

    /// <summary>"Create account" page, for example <c>/register</c>. Empty: no fallback link for it.</summary>
    public string Register { get; set; } = string.Empty;

    /// <summary>Properties other code (or a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name.Trim();

    /// <summary>Where a directory account changes its password, or null without a usable portal.</summary>
    [JsonIgnore]
    public string? ChangeLink => Link(Change, emptyIsRoot: true);

    /// <summary>The portal's "Forgot password?" page, or null.</summary>
    [JsonIgnore]
    public string? ForgotLink => Link(Forgot, emptyIsRoot: false);

    /// <summary>The portal's "Create account" page, or null.</summary>
    [JsonIgnore]
    public string? RegisterLink => Link(Register, emptyIsRoot: false);

    /// <summary>The SHIP preset: its <c>/forgot</c>, <c>/password</c> and <c>/register</c> pages.</summary>
    public void UseShipPaths()
    {
        Forgot = "/forgot";
        Change = "/password";
        Register = "/register";
    }

    /// <summary>Trims every field, as saving stores them.</summary>
    public void Normalize()
    {
        Url = Url?.Trim() ?? string.Empty;
        Name = Name?.Trim() ?? string.Empty;
        Forgot = Forgot?.Trim() ?? string.Empty;
        Change = Change?.Trim() ?? string.Empty;
        Register = Register?.Trim() ?? string.Empty;
    }

    /// <summary>Why these settings can't be saved, or null when they can (all empty is fine).</summary>
    public string? Problem()
    {
        if (Url.Length == 0)
        {
            return null;
        }

        if (ParseBase(Url) is null)
        {
            return "The password portal must be an https:// address (http:// only on your local network), without a user name, password, query or fragment.";
        }

        if (Name.Length > NameLimit)
        {
            return $"The password portal's name can be at most {NameLimit} characters.";
        }

        foreach (var (label, path) in new[] { ("forgot password", Forgot), ("change password", Change), ("create account", Register) })
        {
            if (path.Length > 0 && Combine(ParseBase(Url)!, path) is null)
            {
                return $"The {label} path must start with / and stay on the portal, for example /forgot.";
            }
        }

        return null;
    }

    private string? Link(string path, bool emptyIsRoot)
    {
        if (ParseBase(Url?.Trim()) is not { } root)
        {
            return null;
        }

        path = path?.Trim() ?? string.Empty;
        return path.Length == 0 ? (emptyIsRoot ? root.AbsoluteUri : null) : Combine(root, path)?.AbsoluteUri;
    }

    /// <summary>The portal's address when it's one HomePort links to: see <see cref="Url"/>.</summary>
    internal static Uri? ParseBase(string? text) =>
        !string.IsNullOrEmpty(text) && text.Length <= UrlLimit && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.HasValidHost() &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLanHost(uri))) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri
            : null;

    // The path goes after the portal's own path; the result must still be on the same site, without credentials.
    private static Uri? Combine(Uri root, string path)
    {
        if (path.Length > PathLimit || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Any(c => c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return null;
        }

        return Uri.TryCreate(root.GetLeftPart(UriPartial.Path).TrimEnd('/') + path, UriKind.Absolute, out var link) &&
               link.Scheme == root.Scheme && link.Authority == root.Authority && link.UserInfo.Length == 0
            ? link
            : null;
    }

    /// <summary>
    /// A host on the local network: a private, loopback or link-local address, a name without dots (<c>ship</c>), or a
    /// name under <c>.lan</c>, <c>.local</c>, <c>.home.arpa</c>, <c>.internal</c> or <c>.localdomain</c>.
    /// </summary>
    internal static bool IsLanHost(Uri uri)
    {
        var host = uri.HostName().Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            return IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
                   LanNetworks.Any(network => network.Contains(address));
        }

        return !host.Contains('.', StringComparison.Ordinal) ||
               LanSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly IPNetwork[] LanNetworks =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("169.254.0.0/16")];

    private static readonly string[] LanSuffixes = [".lan", ".local", ".home.arpa", ".internal", ".localdomain"];
}
