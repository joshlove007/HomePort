using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Https;

/// <summary>What the HTTPS page asks for; empty addresses mean none.</summary>
/// <param name="Seen">The <see cref="HttpsSettings.Version"/> the page showed.</param>
/// <param name="HasTunnel">Whether a tunnel or another proxy at home sends visitors here; null when nobody answered yet.</param>
/// <param name="Tunnels">Its addresses.</param>
/// <param name="OverIt">The page was opened at the public address, over HomePort's own https.</param>
/// <param name="You">The Admin's own address, when HomePort knows it.</param>
/// <param name="RouterAccepted">What <see cref="HttpsAdmin.RoutersIn"/> gave for <paramref name="Tunnels"/>, when the Admin ticked that it's meant.</param>
internal sealed record HttpsEdit(
    HttpsState State, int Port, int RedirectPort, string? Address, string? LocalAddress, string Seen, bool? HasTunnel = null, string? Tunnels = null, bool OverIt = false,
    string? You = null, string? RouterAccepted = null);

/// <summary>
/// Every change to HomePort's own https, by an Admin on its page who confirmed it's them. Run it inside
/// <see cref="AdminWrite"/>, then <see cref="AddressChanges.RefreshAsync"/>.
/// </summary>
internal static class HttpsAdmin
{
    public const string UpdateAction = "https.update";
    public const string ResetAction = "https.reset";
    public const int MaxTunnels = 20;

    public static async Task<AdminError?> SaveAsync(AdminCall call, HttpsEdit edit, string? requestHost, string? code, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Caller.IsScopedToken || call.Via.Kind != AdminVia.Ui || call.Caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin on the HTTPS page can change this.", Code: "https.admin-only");
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        await call.Services.GetRequiredService<AddressChanges>().SettleAsync(call.Services, call.Now, cancellationToken);
        var before = HttpsSettings.Parse((await call.Db.Settings.FindAsync([HttpsSettings.Section], cancellationToken))?.Json) ?? new HttpsSettings();
        if ((await call.Services.GetRequiredService<AddressChanges>().ReadAsync(call.Db, cancellationToken)).Settings.Pending?.Sections.Exists(section => section.Section == HttpsSettings.Section) == true)
        {
            return new AdminError(StatusCodes.Status409Conflict, "The last change is still waiting. Confirm or undo it on Address and network first.", Code: "address.pending");
        }

        if (edit.Seen != before.Version())
        {
            return new AdminError(StatusCodes.Status409Conflict, "These settings were changed after you opened the page. Reload it to see them, then make your change.", Code: "https.changed");
        }

        var (address, addressProblem) = Parse(edit.Address);
        var (local, localProblem) = Parse(edit.LocalAddress);
        var (tunnels, tunnelProblem) = TunnelsOf(edit);
        var problem = Ports(call.Services, edit) ?? addressProblem ?? localProblem ?? tunnelProblem ??
            (address is null || address.ToString() == before.Address ? null : AddressProblem(call.Services, address)) ??
            (local is not null && (IPAddress.IsLoopback(local) || !AdminApi.SetupOptions.IsLocal(local))
                ? "The server's address at home is a private one, like 192.168.1.10." : null);
        if (problem is not null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem, Code: "validation");
        }

        var next = new HttpsSettings
        {
            State = edit.State, Port = edit.Port, RedirectPort = edit.RedirectPort, Address = address?.ToString(), LocalAddress = local?.ToString(), Tunnels = tunnels, Other = before.Other,
        };
        if (await TunnelRefusedAsync(call.Services, before, next, edit, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (next.State == HttpsState.On && await NotReadyAsync(call.Services, before, next, edit.OverIt, cancellationToken) is { } notReady)
        {
            return notReady;
        }

        var detail = next.State.ToString().ToLowerInvariant();
        detail += string.Create(CultureInfo.InvariantCulture, $", ports {next.Port} and {next.RedirectPort}");
        detail += next.Address is null ? string.Empty : $", only on {next.Address}, where the http port is closed";
        detail += next.Tunnels is { Count: > 0 } hidden ? $", visitors from {string.Join(", ", hidden)} are unknown" : string.Empty;

        // Whatever closes a way in can lock out the very person who does it, or everybody, so that's tried like an address change:
        // the http port on a chosen address, and https where it answers now. So is making https the way in, or not any more.
        var moves = next.Address != before.Address && address is not null;
        var turns = next.State != before.State && (next.State == HttpsState.On || before.State == HttpsState.On);
        if (turns || (moves && !IPAddress.IsLoopback(address!)) || (before.State != HttpsState.Off && (next.State == HttpsState.Off || next.Port != before.Port || moves)))
        {
            return await call.Services.GetRequiredService<AddressChanges>()
                .TryAsync(call, HttpsSettings.Section, next, UpdateAction, detail, requestHost, code, checksConnection: turns, cancellationToken);
        }

        if (await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken, code, ConfirmNeed.SecondStep) is { } notThem)
        {
            return notThem;
        }

        AdminAudit.Add(call, UpdateAction, detail);
        await store.SaveAsync(HttpsSettings.Section, next, cancellationToken);
        return null;
    }

    // Turning it on changes nothing else at the same time, so what was tested is what people get.
    private static async Task<AdminError?> NotReadyAsync(IServiceProvider services, HttpsSettings before, HttpsSettings next, bool overIt, CancellationToken cancellationToken)
    {
        if (next.Tunnels is null || next.Local is null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, next.Tunnels is null
                ? "Say first whether a tunnel or another proxy on your network sends visitors here."
                : "While HTTPS is on, HomePort needs this server's address at home: it's the way in when the name doesn't work.", Code: "validation");
        }

        if (before.State == HttpsState.On)
        {
            return null;
        }

        if (before.State == HttpsState.Off || (next.Port, next.RedirectPort, next.Address, next.LocalAddress) != (before.Port, before.RedirectPort, before.Address, before.LocalAddress))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Test HTTPS with these ports and addresses first, then turn it on.", Code: "https.not-tested");
        }

        // With the new tunnels: a sign-in from one of those is no way in any more.
        var missing = (await HttpsReadiness.ReadAsync(services, next, overIt, cancellationToken)).Where(step => step is { Required: true, Done: false }).ToList();
        return missing.Count == 0 ? null
            : new AdminError(StatusCodes.Status409Conflict, $"HTTPS can't be turned on yet. {string.Join(" ", missing.Select(step => $"{step.Title}: {step.Help}"))}", Code: "https.not-ready");
    }

    // Everybody from a tunnel is unknown, and the server's own address answers nobody unknown. So an address that an Admin gets
    // in from can't become one: that would close the way in that's left when the name or its certificate breaks.
    private static async Task<AdminError?> TunnelRefusedAsync(IServiceProvider services, HttpsSettings before, HttpsSettings next, HttpsEdit edit, CancellationToken cancellationToken)
    {
        var added = (next.Tunnels ?? []).Except(before.Tunnels ?? []).ToHashSet();
        if (added.Count == 0)
        {
            return null;
        }

        const string Instead = "Run it on another device, or let it use HomePort's http port and add it under Trusted proxies on Address and network.";
        if (IPAddress.TryParse(edit.You, out var you) && HostNetworks.Plain(you).ToString() is var here && added.Contains(here))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"You're using HomePort from {here} now. As a tunnel's address, nobody there could sign in at this server's own address any more, which is the way in when the name doesn't work. " +
                $"If you came in through the tunnel, open this page without it and add the address then. If the tunnel runs on this device: {char.ToLowerInvariant(Instead[0])}{Instead[1..]}", Code: "https.tunnel-is-you");
        }

        var recent = await HttpsReadiness.HomeSignInsAsync(services, before, HttpsReadiness.SignInCounts, cancellationToken);
        var ever = before.State == HttpsState.On ? await HttpsReadiness.HomeSignInsAsync(services, before, null, cancellationToken) : [];
        if ((recent.FirstOrDefault(signIn => added.Contains(signIn.From.ToString())) ??
             (ever is [var last, ..] && ever.All(signIn => added.Contains(signIn.From.ToString())) ? last : null)) is { } proof)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"{proof.Username} signed in at this server's own address from {proof.From}. That's the way in when the name doesn't work, and it stops for a tunnel's address. {Instead}", Code: "https.tunnel-is-home");
        }

        return RoutersIn(services, edit.Tunnels, next.LocalAddress ?? next.Address, before.Tunnels) is { } routers && routers != edit.RouterAccepted
            ? new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"{routers} looks like your router. Everybody who comes in through it then counts as unknown, also people at home. Tick that you want this, or take it out.", Code: "https.tunnel-is-router")
            : null;
    }

    /// <summary>
    /// The new addresses in <paramref name="tunnels"/>, as typed, that look like a router's, or null. The route table only shows a
    /// container's own, so the usual ones next to the server's address at home count too.
    /// </summary>
    /// <param name="home">The server's address at home.</param>
    /// <param name="saved">The tunnels that are saved already.</param>
    public static string? RoutersIn(IServiceProvider services, string? tunnels, string? home, IReadOnlyList<string>? saved)
    {
        var facts = services.GetRequiredService<HostNetworks>().Facts;
        var near = Parse(home).Address is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } at ? HostNetworks.NetworkOf(at, 24) : (IPNetwork?)null;
        var routers = Split(tunnels).Select(text => Parse(text).Address).OfType<IPAddress>().Distinct()
            .Where(address => saved?.Contains(address.ToString()) != true &&
                (facts?.Gateways.Contains(address) == true || facts?.Own.Any(own => address.Equals(HostNetworks.First(own.Network))) == true ||
                 (near?.Contains(address) == true && address.GetAddressBytes()[3] is 1 or 254)))
            .Select(address => address.ToString()).ToList();
        return routers.Count == 0 ? null : string.Join(", ", routers);
    }

    private static string[] Split(string? tunnels) => (tunnels ?? string.Empty).Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);

    private static (List<string>? Tunnels, string? Problem) TunnelsOf(HttpsEdit edit)
    {
        if (edit.HasTunnel != true)
        {
            return (edit.HasTunnel is null ? null : [], null);
        }

        var tunnels = new List<string>();
        foreach (var text in Split(edit.Tunnels))
        {
            var (address, problem) = Parse(text);
            if (problem is not null)
            {
                return (null, problem);
            }

            tunnels.Add(address!.ToString());
        }

        return tunnels.Count == 0 ? (null, "Fill in the address the tunnel or proxy comes from. Test HTTPS and open a page through it: it's in the list of latest visitors.")
            : tunnels.Count > MaxTunnels ? (null, $"That's more than {MaxTunnels} addresses.")
            : ([.. tunnels.Distinct()], null);
    }

    /// <summary>
    /// For the <c>admin</c> command, when the settings lock everybody out: https off and on no address in particular, so the
    /// http port answers everywhere again, whatever is waiting. The ports stay written down. False when it was so already.
    /// <see cref="HttpsSettings.ResetAt"/> is written even then: a running HomePort can know of a change that the address row
    /// doesn't show any more, and undoing that would bring https back.
    /// </summary>
    public static async Task<bool> ResetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var store = call.Services.GetRequiredService<SettingsStore>();
        var (addresses, json, state) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        var waiting = addresses.Pending?.Sections.Exists(section => section.Section == HttpsSettings.Section) == true;
        if (waiting)
        {
            // Or the undo would bring back what was there before it.
            await addresses.UndoAsync(call.Db, call.Now, cancellationToken);
            await store.SaveAsync(AddressSettings.Section, addresses, cancellationToken);
        }

        var saved = HttpsSettings.Parse((await call.Db.Settings.FindAsync([HttpsSettings.Section], cancellationToken))?.Json);
        // The address row stays as it is when nobody can tell here whether a change waits: HomePort goes back to the addresses it knows.
        var already = saved is { State: HttpsState.Off, Address: null } && !waiting && state == AddressRowState.Readable && (json is null || !AddressSettings.EndsNoWait(json));
        saved ??= new HttpsSettings();
        (saved.State, saved.Address, saved.ResetAt) = (HttpsState.Off, null, call.Now);
        await store.SaveAsync(HttpsSettings.Section, saved, cancellationToken);
        if (!already)
        {
            AdminAudit.Add(call, ResetAction, "HomePort's own HTTPS off, and its http port open on every address again");
            await call.Db.SaveChangesAsync(cancellationToken);
        }

        return !already;
    }

    /// <summary>This machine's own addresses that https could be limited to, for the page to offer.</summary>
    public static IReadOnlyList<string> Choices(IServiceProvider services) =>
        [.. (services.GetRequiredService<HostNetworks>().Facts?.Own ?? [])
            .Where(own => !IPAddress.IsLoopback(own.Address) && !own.Address.IsIPv6LinkLocal && AddressProblem(services, own.Address) is null)
            .Select(own => own.Address.ToString()).Distinct()];

    private static string? Ports(IServiceProvider services, HttpsEdit edit)
    {
        if (edit.Port is < 1 or > IPEndPoint.MaxPort || edit.RedirectPort is < 1 or > IPEndPoint.MaxPort)
        {
            return "A port is a number from 1 to 65535.";
        }

        if (edit.Port == edit.RedirectPort)
        {
            return "The two ports have to be different.";
        }

        var others = services.GetRequiredService<EdgeListeners>().OtherPorts;
        return new[] { edit.Port, edit.RedirectPort }.FirstOrDefault(others.Contains) is var taken and not 0
            ? $"HomePort already uses port {taken} for http. Choose another one."
            : null;
    }

    private static string? AddressProblem(IServiceProvider services, IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return null;
        }

        var networks = services.GetRequiredService<HostNetworks>();
        networks.Refresh();
        // With the card's other addresses: the http port closes on those too.
        var card = networks.Facts?.CardOf(address) ?? [];
        var own = (networks.Facts?.Own ?? []).Where(own => card.Contains(own.Address)).ToList();
        if (!own.Exists(own => own.Address.Equals(address)))
        {
            return $"{address} isn't one of this server's own addresses. In a container, it has to be the container's.";
        }

        // The proxy reaches HomePort's http port there, so closing that would take HomePort off the air.
        return services.GetRequiredService<HomePortOptions>().Address.Networks.Any(proxy => own.Exists(o => o.Network.Contains(proxy.BaseAddress) || proxy.Contains(o.Address)))
            ? $"Your reverse proxy reaches HomePort over the network of {address}, and that would stop. Choose an address on another network, or none."
            : null;
    }

    private static (IPAddress? Address, string? Problem) Parse(string? text) =>
        string.IsNullOrWhiteSpace(text) ? (null, null)
        : IPAddress.TryParse(text.Trim(), out var address) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) &&
          (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || text.Count(c => c == '.') == 3)
            ? (HostNetworks.Plain(address), null)
            : (null, $"\"{(text.Length > 60 ? text[..60] + "…" : text.Trim())}\" isn't an IP address like 192.168.1.10.");
}
