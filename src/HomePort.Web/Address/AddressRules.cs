using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Certificates;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Address;

/// <summary>What a change to the address settings runs into.</summary>
/// <param name="Errors">By field (the API's names): the change is refused.</param>
/// <param name="Warnings">The Admin has to accept these.</param>
/// <param name="Notes">What else depends on the values, to look at.</param>
internal sealed record AddressCheck(Dictionary<string, string> Errors, List<string> Warnings, List<string> Notes)
{
    /// <summary>A new cookie domain, and nothing says which name is HomePort's own, so nobody knows whether it covers that.</summary>
    public bool CookieDomainUnchecked { get; init; }
}

/// <summary>What the address settings may be.</summary>
internal static class AddressRules
{
    public const string PublicUrlField = "publicUrl";
    public const string NetworksField = "trustedProxyNetworks";
    public const string FrameSitesField = "frameAncestors";
    public const string CookieDomainField = "cookieDomain";
    public const string HostsField = "additionalHosts";

    public static readonly IReadOnlyList<string> Fields = [PublicUrlField, NetworksField, FrameSitesField, CookieDomainField, HostsField];

    public const int MaxEntries = 50;

    public static (string Value, string? Error) PublicUrl(string value)
    {
        value = value.Trim();
        return value.Length == 0
            ? (value, null)
            : value.Length <= 500 && Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" &&
              url.HasValidHost() && url.UserInfo.Length == 0 && url.AbsolutePath == "/" && url.Query.Length == 0 && url.Fragment.Length == 0 && !value.Any(char.IsWhiteSpace)
                ? (value.TrimEnd('/'), null)
                : (value, "Enter an address like https://homepage.example.com, with nothing after it.");
    }

    /// <summary>
    /// Networks and single addresses in their usual form. One that covers too much (<see cref="GateRules.TooWide"/>) is
    /// refused unless it's in <paramref name="kept"/>: what already works keeps working.
    /// </summary>
    public static (List<string> Values, string? Error) Networks(IEnumerable<string?> entries, IEnumerable<string>? kept = null)
    {
        var keep = (kept ?? []).Select(entry => entry?.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        foreach (var entry in entries.Select(entry => entry?.Trim() ?? string.Empty).Where(entry => entry.Length > 0))
        {
            var (networks, invalid) = GateRules.ParseNetworks([entry]);
            if (invalid is not null || networks.Count != 1)
            {
                return (values, IPNetwork.TryParse(entry, out var all) && all.PrefixLength == 0
                    ? $"{entry} is everyone: any device could then fake its address."
                    : $"\"{entry}\" isn't an address or network. Use your proxy's, such as 172.17.0.1 or 172.17.0.0/16.");
            }

            var network = networks[0].ToString();
            if (GateRules.TooWide(entry) is not null && !keep.Contains(entry) && !keep.Contains(network))
            {
                return (values, $"{entry} covers far more than your proxy. Everyone in it could fake their address. Use the proxy's own address, such as 172.17.0.1.");
            }

            if (!values.Contains(network))
            {
                values.Add(network);
            }
        }

        return values.Count > MaxEntries ? (values, $"At most {MaxEntries} entries.") : (values, null);
    }

    public static (List<string> Values, string? Error) FrameSites(IEnumerable<string?> entries)
    {
        var values = new List<string>();
        foreach (var entry in entries.Select(entry => entry?.Trim() ?? string.Empty).Where(entry => entry.Length > 0))
        {
            if (!SecurityHeaders.TryNormalizeOrigin(entry, out var origin))
            {
                return (values, $"\"{entry}\" isn't a site address. Use one like https://dash.example.com, with nothing after it.");
            }

            if (!values.Contains(origin))
            {
                values.Add(origin);
            }
        }

        return values.Count > MaxEntries ? (values, $"At most {MaxEntries} entries.") : (values, null);
    }

    public static (List<string> Values, string? Error) Hosts(IEnumerable<string?> entries)
    {
        var values = new List<string>();
        foreach (var entry in entries.Where(entry => !string.IsNullOrWhiteSpace(entry)))
        {
            if (UnknownHosts.OwnName(entry) is not { } host)
            {
                return (values, $"\"{entry!.Trim()}\" isn't a host name. Use one like homeport-test.example.com, without https://, a port or a *.");
            }

            if (!values.Contains(host))
            {
                values.Add(host);
            }
        }

        return values.Count > MaxEntries ? (values, $"At most {MaxEntries} entries.") : (values, null);
    }

    /// <summary>
    /// A parent domain of at least two labels that people can't share with strangers, with its leading dot. One that's
    /// <paramref name="inUse"/> already isn't held against the public suffix list, which HomePort didn't always have:
    /// browsers refuse cookies for a shared domain themselves.
    /// </summary>
    public static (string Value, string? Error) CookieDomain(string value, bool inUse = false)
    {
        var domain = GateSettings.NormalizeHostName(value).TrimStart('.');
        if (domain.Length == 0)
        {
            return (string.Empty, null);
        }

        if (IPAddress.TryParse(domain, out _) || !domain.Contains('.', StringComparison.Ordinal) || !GateSettings.IsValid("." + domain))
        {
            return (value, "Enter a domain like .example.com.");
        }

        // co.uk, ddns.net: other people have names there too, and would get these cookies.
        return CompatCookies.IsSharedSuffix(domain) || !DockSites.LookedLikeOneSite("a." + domain, "b." + domain) || (!inUse && PublicSuffixList.Default.IsSuffix(domain))
            ? (value, $"{domain} is shared with other people, who would get the sign-in cookies. Use your own name under it.")
            : ("." + domain, null);
    }

    /// <summary>
    /// What an Admin should know about a cookie domain that's in use, from the page or from Compose, when many people share
    /// it; otherwise null. HomePort goes on with it as before.
    /// </summary>
    public static string? SharedCookieDomain(string? domain) => domain?.Trim().Trim('.') is { Length: > 0 } name && PublicSuffixList.Default.IsSuffix(name)
        ? $"The cookie domain .{name} is shared with other people, so browsers refuse its cookies. Use your own name under it, or leave it empty."
        : null;

    /// <summary>
    /// Checks <paramref name="next"/> (what would be saved) against what is in use and what else HomePort has set up.
    /// </summary>
    /// <param name="requestHost">The host the Admin is on now; null for the API.</param>
    /// <param name="clientAddress">The Admin's own address, when it's known.</param>
    /// <param name="now">What to compare with, from the same transaction as the change: what HomePort runs on can be a few seconds behind.</param>
    public static async Task<AddressCheck> CheckAsync(
        IServiceProvider services, HomePortOptions options, AddressValues next, string? requestHost, string? clientAddress, AddressSnapshot now,
        CancellationToken cancellationToken, bool byToken = false)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        List<string> warnings = [], notes = [];

        // The Compose values were accepted at startup, so only values from the page are checked for their form.
        if (next.PublicUrl is { } typedUrl)
        {
            (next.PublicUrl, var error) = PublicUrl(typedUrl);
            Note(errors, PublicUrlField, error);
        }

        if (next.TrustedProxyNetworks is { } typedNetworks)
        {
            (next.TrustedProxyNetworks, var error) = Networks(typedNetworks, [.. now.TrustedProxyNetworks, .. options.Compose.TrustedProxyNetworks ?? []]);
            Note(errors, NetworksField, error);
        }

        if (next.FrameAncestors is { } typedSites)
        {
            (next.FrameAncestors, var error) = FrameSites(typedSites);
            Note(errors, FrameSitesField, error);
        }

        if (next.CookieDomain is { } typedDomain)
        {
            (next.CookieDomain, var error) = CookieDomain(typedDomain, inUse: AddressSnapshot.SameDomain(typedDomain, now.CookieDomain));
            Note(errors, CookieDomainField, error);
        }
        else if (options.Compose.CookieDomain is { } composeDomain && !AddressSnapshot.SameDomain(composeDomain, now.CookieDomain))
        {
            // Going back to Compose's is a new choice like any other. Only one that's in use already stays as it is.
            Note(errors, CookieDomainField, CookieDomain(composeDomain).Error);
        }

        if (next.AdditionalHosts is { } typedHosts)
        {
            (next.AdditionalHosts, var error) = Hosts(typedHosts);
            Note(errors, HostsField, error);
        }

        if (errors.Count > 0)
        {
            return new AddressCheck(errors, warnings, notes);
        }

        var values = next.Over(options.Compose);
        var url = Uri.TryCreate(values.PublicUrl, UriKind.Absolute, out var parsed) ? parsed : null;
        var host = url is null ? null : GateSettings.NormalizeHostName(url.HostName());
        var origin = url is null ? null : GateFramingRewrite.Origin(url);
        var domain = string.IsNullOrWhiteSpace(values.CookieDomain) ? null : values.CookieDomain;
        if (SharedCookieDomain(domain) is { } shared)
        {
            // In use already, so a note: nobody has to accept it to change something else.
            notes.Add(shared);
        }

        var gated = await db.GatedApps.AsNoTracking().Where(app => app.PathPrefix == null).Select(app => new { Name = "a gated app", app.Host }).ToListAsync(cancellationToken);
        var docks = await DockApps.LoadAsync(store, cancellationToken);
        var docked = (await db.Tabs.AsNoTracking().ToListAsync(cancellationToken))
            .Where(tab => docks.Apps.TryGetValue(tab.Id, out var dock) && DockApps.Applies(tab, dock))
            .Select(tab => (tab.Name, Host: GateSettings.NormalizeHostName(new Uri(docks.Apps[tab.Id].Origin).HostName())))
            .ToList();
        var taken = gated.Select(app => (app.Name, Host: GateSettings.NormalizeHostName(app.Host).Split(':')[0])).Concat(docked).ToList();

        if (host is null)
        {
            if ((await store.GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).ProxyEnabled)
            {
                errors[PublicUrlField] = "The gate needs a public address: it sends people to HomePort's sign-in page there. Turn the gate off first.";
            }
            else if (now.PublicUrl is { Length: > 0 })
            {
                warnings.Add("Without a public address HomePort answers on any name, and links in emails need an address of their own.");
            }
        }
        else if (taken.Find(app => app.Host == host) is { Name: { } hostApp })
        {
            errors[PublicUrlField] = $"{host} is the address of {hostApp}. HomePort needs one of its own.";
        }

        foreach (var name in values.AdditionalHosts ?? [])
        {
            if (taken.Find(app => app.Host == UnknownHosts.OwnName(name)) is { Name: { } nameApp })
            {
                errors[HostsField] = $"{name} is the address of {nameApp}, not HomePort's.";
            }
        }

        // The domain must cover HomePort's own host, or browsers drop the cookies.
        var ownHost = host ?? requestHost;
        var checksDomain = domain is not null && (values.PublicUrl != now.PublicUrl || domain != now.CookieDomain);
        if (checksDomain && ownHost is not null)
        {
            if (!AppAddresses.CookieReaches(domain, GateSettings.NormalizeHostName(ownHost)))
            {
                errors[CookieDomainField] = $"{ownHost} isn't under {domain}, so browsers would drop the cookies. Use HomePort's own parent domain, or leave it empty.";
            }
            else if (docked.Where(app => AppAddresses.CookieReaches(domain, app.Host) && !AppAddresses.CookieReaches(now.CookieDomain, app.Host)).Select(app => app.Name).ToList() is { Count: > 0 } reached)
            {
                errors[CookieDomainField] = $"HomePort's sign-in cookies would reach {string.Join(", ", reached)}, which is docked. Undock it first, or use a narrower domain.";
            }
        }

        if (domain != now.CookieDomain && !AddressSnapshot.SameDomain(domain, now.CookieDomain))
        {
            notes.Add("People stay signed in to HomePort. Apps that share its sign-in (Jellyfin, Plex, Seerr, an nginx gate) may ask them to sign in once more.");
        }

        if (origin != now.PortalOrigin && await HttpsSettings.IsOnAsync(db, services.GetRequiredService<AddressChanges>(), cancellationToken))
        {
            if (url?.Scheme != Uri.UriSchemeHttps)
            {
                // Its port for plain http sends people to the public address, so that would have nowhere to go.
                errors.TryAdd(PublicUrlField, "HomePort's own HTTPS is on, and it's the way in to this address, so it has to start with https://. Turn HTTPS off first, on Gate > HTTPS.");
            }
            else if (!UsableCertificates.Of(services).HasValid(await store.GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken), host!))
            {
                warnings.Add($"HomePort's own HTTPS is on, and there's no valid certificate for {host}: every browser would warn, or refuse to open it. Add one on Certificates first.");
            }
        }

        foreach (var network in (values.TrustedProxyNetworks ?? []).Select(entry => (Text: entry, Network: IPNetwork.Parse(entry))))
        {
            if (now.TrustedProxyNetworks.Contains(network.Text))
            {
                continue;
            }

            var single = network.Network.PrefixLength == (network.Network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
            var ownDevice = IPAddress.TryParse(clientAddress, out var client) && UntrustedProxyWarning.IsTrusted(client, [network.Network]) &&
                            !UntrustedProxyWarning.IsTrusted(client, now.Networks);
            if (ownDevice)
            {
                warnings.Add($"{network.Text} includes the device you're using now ({clientAddress}), so it isn't only your proxy.");
            }

            if (!single && !IPAddress.IsLoopback(network.Network.BaseAddress))
            {
                warnings.Add($"Every device in {network.Text} could fake its address, which gets it past \"only on my network\" rules. One address, your proxy's, is safer.");
            }
        }

        if (url is { Scheme: "http" } && now.PublicUrl?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) == true)
        {
            warnings.Add("The address changes from https to http: sign-ins would travel unprotected, and browsers that remember https may refuse to open it.");
        }

        // The person on the page moves it themselves; a token never decides where such links lead.
        if (byToken && url is not null && (!Uri.TryCreate(now.PublicUrl, UriKind.Absolute, out var before) || host != now.PortalHost || url.Scheme != before.Scheme || url.Port != before.Port))
        {
            warnings.Add($"HomePort moves to another address. Links in emails, password resets too, lead to {origin} from the moment it's tried.");
        }

        if (byToken && domain is not null && !AddressSnapshot.SameDomain(domain, now.CookieDomain) && !AppAddresses.CookieReaches(now.CookieDomain, domain.Trim().Trim('.').ToLowerInvariant()))
        {
            warnings.Add($"The sign-in cookies that HomePort shares would also reach every other name under {domain}, from the moment it's tried.");
        }

        if (origin != now.PortalOrigin && url is not null)
        {
            var oidc = await OidcConfig.LoadAsync(store, cancellationToken);
            foreach (var provider in OidcPresets.All.Where(provider => oidc.IsUsable(provider.Id)))
            {
                notes.Add($"{provider.NameFor(oidc.GetProvider(provider.Id))}: add the redirect address {OidcFlow.RedirectUri(values.PublicUrl!, provider.Id)} there first, or signing in with it stops working.");
            }

            if (docked.Count > 0)
            {
                notes.Add($"Docked apps know HomePort by its address. Dock again: {string.Join(", ", docked.Select(app => app.Name))}.");
            }

            if (now.PortalHost is { } old && gated.Where(app => AppAddresses.CookieReaches(old, GateSettings.NormalizeHostName(app.Host).Split(':')[0])).Select(app => app.Host).ToList() is { Count: > 0 } under)
            {
                notes.Add($"These apps keep their addresses under {old}: {string.Join(", ", under)}.");
            }

            notes.Add("People who installed HomePort as an app install it again from the new address.");
        }

        return new AddressCheck(errors, warnings, notes) { CookieDomainUnchecked = checksDomain && ownHost is null };
    }

    private static void Note(Dictionary<string, string> errors, string field, string? error)
    {
        if (error is not null)
        {
            errors[field] = error;
        }
    }
}
