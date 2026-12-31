using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Https;

/// <summary>What the HTTPS page asks for; empty addresses mean none.</summary>
internal sealed record HttpsEdit(HttpsState State, int Port, int RedirectPort, string? Address, string? LocalAddress);

/// <summary>
/// Every change to HomePort's own https, by an Admin on its page who confirmed it's them. Run it inside
/// <see cref="AdminWrite"/>, then <see cref="AddressChanges.RefreshAsync"/>.
/// </summary>
internal static class HttpsAdmin
{
    public const string UpdateAction = "https.update";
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

        // Closing the http port on an address can lock out the very person who does it, so that's tried like an address change.
        if (next.Address != before.Address && address is not null && !IPAddress.IsLoopback(address))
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
        var own = (networks.Facts?.Own ?? []).Where(own => own.Address.Equals(address)).ToList();
        if (own.Count == 0)
        {
            return $"{address} isn't one of this server's own addresses. In a container, it has to be the container's.";
        }

        // The proxy reaches HomePort's http port there, so closing that would take HomePort off the air.
        return services.GetRequiredService<HomePortOptions>().Address.Networks.Any(proxy => own.Any(o => o.Network.Contains(proxy.BaseAddress) || proxy.Contains(address)))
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
