using System.Net;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Certificates;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Https;

/// <summary>One thing that has to be right before https can be turned on.</summary>
/// <param name="Help">What to do about it, or what was found.</param>
/// <param name="Required">False for advice.</param>
internal sealed record HttpsStep(bool Done, string Title, string Help, bool Required = true);

/// <summary>An Admin who signed in at the server's own address, and from where.</summary>
internal sealed record HomeSignIn(string Username, IPAddress From, DateTime Time);

/// <param name="Lost">Why nobody is known to get in without the name any more; null when somebody is.</param>
/// <param name="Proven">When somebody last did.</param>
internal sealed record HomeWayIn(string? Lost, DateTime? Proven);

/// <summary>
/// What has to work before HomePort's own https becomes the way in (docs/https.md, "Turning it on"). Everything here is checked by
/// HomePort itself, also inside the write that turns it on. There's no way round the sign-in at home: it's what's left when the
/// name, its DNS or its certificate breaks.
/// </summary>
internal static class HttpsReadiness
{
    /// <summary>How long a sign-in at the server's own address shows that this way in works.</summary>
    public static readonly TimeSpan SignInCounts = TimeSpan.FromDays(7);

    /// <param name="overIt">The page that asks was opened at the public address, over HomePort's own https.</param>
    public static async Task<IReadOnlyList<HttpsStep>> ReadAsync(IServiceProvider services, HttpsSettings settings, bool overIt, CancellationToken cancellationToken)
    {
        var address = (await AddressInForce.ReadAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<HomePortOptions>(), cancellationToken)).Settled;
        var (store, status) = (services.GetRequiredService<SettingsStore>(), services.GetRequiredService<EdgeListeners>().Status);
        var isHttps = address.PublicUrl?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) == true && address.PortalHost is not null;
        var hasCertificate = address.PortalHost is { } host &&
            UsableCertificates.Of(services).HasValid(await store.GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken), host);
        return
        [
            new(status is { Https: true, Redirect: true }, "Both ports are open",
                status.Problem ?? (status is { Https: true, Redirect: true } ? "HomePort answers on both." : "Test HTTPS first. Opening them takes a moment.")),
            new(isHttps, "HomePort's public address is an https one",
                isHttps ? address.PublicUrl! : "Set it on Address and network, like https://homepage.example.com."),
            new(hasCertificate, "There's a valid certificate for it",
                hasCertificate ? "HomePort uses the best one it has." : $"Add one for {address.PortalHost ?? "HomePort's name"} on Certificates."),
            new(overIt, "You're here over HomePort's own HTTPS",
                overIt ? "This page came straight from HomePort."
                : $"Let the name lead to HomePort itself, at home first, then open this page at {address.PublicUrl ?? "the public address"} again."),
            await HomeSignInAsync(services, settings, SignInCounts, cancellationToken),
            new((await SecurityAlertSettings.LoadAsync(store, cancellationToken)).AnyChannel, "Alerts can reach you",
                "HomePort sends one before a certificate expires, and when one can't be used. Set up a channel on Security alerts.", Required: false),
        ];
    }

    /// <summary>
    /// The sign-ins that show that an Admin gets in at home without the name, with <paramref name="settings"/>: with what only
    /// HomePort needs, at the server's address, and from an address that still counts as at home. Newest first, from
    /// <see cref="HomeSignInProofs"/> and what the audit log still has.
    /// </summary>
    /// <param name="within">Null for however long ago.</param>
    public static async Task<IReadOnlyList<HomeSignIn>> HomeSignInsAsync(IServiceProvider services, HttpsSettings settings, TimeSpan? within, CancellationToken cancellationToken)
    {
        if (settings.Local is not { } local)
        {
            return [];
        }

        var db = services.GetRequiredService<HomePortDb>();
        var since = within is { } time ? services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime - time : DateTime.MinValue;
        var note = EdgeRequests.LocalNote(local);
        var password = $"method={PasswordSignIn.LocalMethod} ";
        var entries = await db.AuditLog.AsNoTracking()
            .Where(entry => entry.Time >= since && entry.UserId != null && entry.Detail != null && entry.Detail.EndsWith(note) &&
                ((entry.Action == "signin.ok" && entry.Detail.StartsWith(password)) || entry.Action == LocalAccount.UsedAction))
            .GroupBy(entry => new { UserId = entry.UserId!.Value, Detail = entry.Detail! })
            .Select(same => new { same.Key.UserId, same.Key.Detail, Time = same.Max(entry => entry.Time) }).ToListAsync(cancellationToken);
        var kept = (await services.GetRequiredService<SettingsStore>().GetAsync<HomeSignInProofs>(HomeSignInProofs.Section, cancellationToken)).Latest
            .Where(proof => proof.Time >= since && proof.At == HostNetworks.Plain(local).ToString())
            .Select(proof => (proof.UserId, From: IPAddress.TryParse(proof.From, out var address) ? address : null, proof.Time));
        var (networks, proxies) = (services.GetRequiredService<HostNetworks>(), (await AddressInForce.ReadAsync(db, services.GetRequiredService<HomePortOptions>(), cancellationToken)).Settled.Networks);
        var found = entries.Select(entry => (entry.UserId, From: From(entry.Detail), entry.Time)).Concat(kept)
            .Where(entry => entry.From is { } from && SetupOptions.IsLocal(from) && networks.Client(from, settings, proxies).Client is not null)
            .ToLookup(entry => entry.UserId, entry => (From: entry.From!, entry.Time));
        var ids = found.Select(user => user.Key).ToList();
        var counted = new List<HomeSignIn>();
        foreach (var admin in await db.Users.AsNoTracking().Where(user => ids.Contains(user.Id) && user.GroupId == GroupLevels.Admin).ToListAsync(cancellationToken))
        {
            if (await SignInMethods.NeedsOnlyHomePortAsync(services, admin, cancellationToken))
            {
                counted.AddRange(found[admin.Id].GroupBy(one => one.From).Select(same => new HomeSignIn(admin.Username, same.Key, same.Max(one => one.Time))));
            }
        }

        return [.. counted.OrderByDescending(signIn => signIn.Time)];
    }

    // "method=local ip=192.168.1.50 at=192.168.1.10"
    private static IPAddress? From(string detail) =>
        detail.Split(' ').FirstOrDefault(part => part.StartsWith("ip=", StringComparison.Ordinal)) is { } part && IPAddress.TryParse(part[3..], out var address)
            ? HostNetworks.Plain(address) : null;

    /// <summary>
    /// While https is on: whether somebody is known to get in without the name. However long ago they signed in, but the address,
    /// their account and what counts as at home can have changed since.
    /// </summary>
    public static async Task<HomeWayIn> WayInAsync(IServiceProvider services, HttpsSettings settings, CancellationToken cancellationToken) =>
        await HomeSignInsAsync(services, settings, null, cancellationToken) is [var last, ..] ? new(null, last.Time)
        : new((await HomeSignInAsync(services, settings, null, cancellationToken)).Help, null);

    private static async Task<HttpsStep> HomeSignInAsync(IServiceProvider services, HttpsSettings settings, TimeSpan? within, CancellationToken cancellationToken)
    {
        const string Title = "An Admin can sign in at home without the name";
        if (settings.Local is null)
        {
            return new(false, Title, "Fill in this server's address at home below and save it.");
        }

        if (await HomeSignInsAsync(services, settings, within, cancellationToken) is [var signIn, ..])
        {
            return new(true, Title, $"{signIn.Username} did at {settings.LocalUrl}{(within is null ? null : ", within the last week")}.");
        }

        var seen = services.GetRequiredService<SeenVisitors>().Latest().Select(one => one.Visitor).Where(one => one.Door == VisitorDoor.Https).ToList();
        return new(false, Title, seen.Count > 0 && !seen.Exists(one => one.AtHome) && seen.Exists(one => one.Why is UnknownPeer.Gateway or UnknownPeer.ContainerNetwork or UnknownPeer.CannotTell)
            ? "HomePort can't see who is at home here, because Docker or a router hides everybody's address. So nobody gets in at the server's address, and HTTPS can only be tested. " +
              "An address of its own for the container solves that; the guide says how."
            : $"From a device at home, open {settings.LocalUrl} (Docker may publish the port under another number) and sign in there with a HomePort password and a two-factor code. " +
              "The browser warns about the certificate there; that's expected. The Local account works too.");
    }
}
