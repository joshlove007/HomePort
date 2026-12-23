using System.Net;
using HomePort.Integrations.Vaultwarden;
using HomePort.Web.Homepage.Widgets.AppCards;

namespace HomePort.Web.Homepage.Widgets.Vaultwarden;

/// <summary>
/// The Vaultwarden card: a link to the vault and its health (its <c>alive</c> check). No key, and nothing from the vault:
/// HomePort never sees a password.
/// </summary>
public partial class VaultwardenWidget
{
    public const string TypeId = "vaultwarden";

    internal static readonly AppCardApp App = new(TypeId, "Vaultwarden", "https://vault.example.lan", FetchAsync);

    internal override AppCardApp AppCard => App;

    private static async Task<AppCardReading> FetchAsync(AppCardFetch fetch)
    {
        var status = await fetch.Client<VaultwardenClient>(TypeId).GetAliveAsync(fetch.Cancel);
        return status == HttpStatusCode.OK ? new AppCardReading(UpstreamOutcome.Ok, []) : AppCardReading.Failed(status);
    }
}
