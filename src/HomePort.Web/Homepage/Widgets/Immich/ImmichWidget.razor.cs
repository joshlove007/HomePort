using System.Globalization;
using HomePort.Integrations.Immich;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Homepage.Widgets.AppCards;

namespace HomePort.Web.Homepage.Widgets.Immich;

/// <summary>The Immich card: photos, videos and the space they take, from the server statistics.</summary>
public partial class ImmichWidget
{
    public const string TypeId = "immich";

    internal static readonly AppCardApp App = new(
        TypeId, "Immich", "http://immich.lan:2283", FetchAsync,
        SecretName: "homepage.immich.apiKey",
        SecretLabel: "API key",
        SecretHelp: "Make one in Immich as an admin: Account settings, API keys, with the server statistics permission (or all).");

    internal override AppCardApp AppCard => App;

    private static async Task<AppCardReading> FetchAsync(AppCardFetch fetch)
    {
        var answer = await fetch.Client<ImmichClient>(TypeId).GetStatisticsAsync(fetch.Secret, fetch.Cancel);
        if (answer.Statistics is not { } statistics)
        {
            return AppCardReading.Failed(answer.Status);
        }

        return new AppCardReading(UpstreamOutcome.Ok,
        [
            new("Photos", statistics.Photos.ToString("N0", CultureInfo.InvariantCulture)),
            new("Videos", statistics.Videos.ToString("N0", CultureInfo.InvariantCulture)),
            new("Space used", HumanText.Size(statistics.UsageBytes)),
        ]);
    }
}
