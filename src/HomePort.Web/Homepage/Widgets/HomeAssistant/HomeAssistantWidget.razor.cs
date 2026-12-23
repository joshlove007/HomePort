using HomePort.Integrations.HomeAssistant;
using HomePort.Web.Homepage.Widgets.AppCards;

namespace HomePort.Web.Homepage.Widgets.HomeAssistant;

/// <summary>The Home Assistant card: the home's name and version, and the states of the entities an admin picked.</summary>
public partial class HomeAssistantWidget
{
    public const string TypeId = "homeassistant";

    internal static readonly AppCardApp App = new(
        TypeId, "Home Assistant", "http://homeassistant.lan:8123", FetchAsync,
        SecretName: "homepage.homeassistant.token",
        SecretLabel: "Long-lived access token",
        SecretHelp: "Make one in Home Assistant: your profile, Security, Long-lived access tokens. It can read and control everything that user can, so a user just for HomePort is safest.",
        EntitiesHelp: "Entity ids separated by commas, up to 20, as shown under Settings, Devices & services, Entities. Leave it empty to only show that Home Assistant is running.");

    internal override AppCardApp AppCard => App;

    private static async Task<AppCardReading> FetchAsync(AppCardFetch fetch)
    {
        var answer = await fetch.Client<HomeAssistantClient>(TypeId).GetAsync(fetch.Secret, fetch.Settings.EntityIds(), fetch.Cancel);
        if (answer.Config is not { } config)
        {
            return AppCardReading.Failed(answer.Status);
        }

        var note = string.Join(" · ", new[] { config.LocationName, config.Version is { } version ? "Home Assistant " + version : null }.OfType<string>());
        var lines = answer.States.Select(state => new AppCardLine(state.Name, state.Unit is { } unit ? $"{state.State} {unit}" : state.State)).ToList();
        return new AppCardReading(UpstreamOutcome.Ok, lines, note.Length > 0 ? note : null);
    }
}
