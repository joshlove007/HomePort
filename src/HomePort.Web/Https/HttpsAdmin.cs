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
internal sealed record HttpsEdit(HttpsState State, int Port, int RedirectPort, string? Address, string? LocalAddress, string Seen);

/// <summary>
/// Every change to HomePort's own https, by an Admin on its page who confirmed it's them. Run it inside
/// <see cref="AdminWrite"/>, then <see cref="AddressChanges.RefreshAsync"/>.
/// </summary>
internal static class HttpsAdmin
{
    public const string UpdateAction = "https.update";
    public const string ResetAction = "https.reset";
    public const string CodePurpose = "https-code";

    public static async Task<AdminError?> SaveAsync(AdminCall call, HttpsEdit edit, string? requestHost, string? code, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Caller.IsScopedToken || call.Via.Kind != AdminVia.Ui || call.Caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin on the HTTPS page can change this.", Code: "https.admin-only");
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var before = HttpsSettings.Parse((await call.Db.Settings.FindAsync([HttpsSettings.Section], cancellationToken))?.Json) ?? new HttpsSettings();
        if ((await AddressSettings.ReadAsync(call.Db, cancellationToken)).Settings.Pending?.Sections.Exists(section => section.Section == HttpsSettings.Section) == true)
        {
            return new AdminError(StatusCodes.Status409Conflict, "The last change is still waiting. Confirm or undo it on Address and network first.", Code: "address.pending");
        }

        if (edit.Seen != before.Version())
        {
            return new AdminError(StatusCodes.Status409Conflict, "These settings were changed after you opened the page. Reload it to see them, then make your change.", Code: "https.changed");
        }

        var (address, addressProblem) = Parse(edit.Address);
        var (local, localProblem) = Parse(edit.LocalAddress);
        var problem = Ports(call.Services, edit) ?? addressProblem ?? localProblem ??
            (address is null || address.ToString() == before.Address ? null : AddressProblem(call.Services, address)) ??
            (local is not null && (IPAddress.IsLoopback(local) || !AdminApi.SetupOptions.IsLocal(local))
                ? "The server's address at home is a private one, like 192.168.1.10." : null);
        if (problem is not null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem, Code: "validation");
        }

        var next = new HttpsSettings
        {
            State = edit.State, Port = edit.Port, RedirectPort = edit.RedirectPort, Address = address?.ToString(), LocalAddress = local?.ToString(), Other = before.Other,
        };
        var detail = next.State == HttpsState.Off ? "off" : "testing";
        detail += string.Create(CultureInfo.InvariantCulture, $", ports {next.Port} and {next.RedirectPort}");
        detail += next.Address is null ? string.Empty : $", only on {next.Address}, where the http port is closed";

        // Whatever closes a way in can lock out the very person who does it, or everybody, so that's tried like an address change:
        // the http port on a chosen address, and https where it answers now.
        var moves = next.Address != before.Address && address is not null;
        if ((moves && !IPAddress.IsLoopback(address!)) || (before.State != HttpsState.Off && (next.State == HttpsState.Off || next.Port != before.Port || moves)))
        {
            return await call.Services.GetRequiredService<AddressChanges>()
                .TryAsync(call, HttpsSettings.Section, next, UpdateAction, detail, requestHost, code, checksConnection: false, cancellationToken);
        }

        if (await FreshCode.RequireAsync(call, code, CodePurpose, cancellationToken) is { } notThem)
        {
            return notThem;
        }

        AdminAudit.Add(call, UpdateAction, detail);
        await store.SaveAsync(HttpsSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary>
    /// For the <c>admin</c> command, when the settings lock everybody out: https off and on no address in particular, so the
    /// http port answers everywhere again, whatever is waiting. The ports stay written down. False when it was so already.
    /// </summary>
    public static async Task<bool> ResetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var store = call.Services.GetRequiredService<SettingsStore>();
        var (addresses, _, _) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        var waiting = addresses.Pending?.Sections.Exists(section => section.Section == HttpsSettings.Section) == true;
        if (waiting)
        {
            // Or the undo would bring back what was there before it.
            await addresses.UndoAsync(call.Db, call.Now, cancellationToken);
            await store.SaveAsync(AddressSettings.Section, addresses, cancellationToken);
        }

        var saved = HttpsSettings.Parse((await call.Db.Settings.FindAsync([HttpsSettings.Section], cancellationToken))?.Json);
        if (saved is { State: HttpsState.Off, Address: null } && !waiting)
        {
            return false;
        }

        saved ??= new HttpsSettings();
        (saved.State, saved.Address) = (HttpsState.Off, null);
        await store.SaveAsync(HttpsSettings.Section, saved, cancellationToken);
        AdminAudit.Add(call, ResetAction, "HomePort's own HTTPS off, and its http port open on every address again");
        await call.Db.SaveChangesAsync(cancellationToken);
        return true;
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
