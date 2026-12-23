using System.Globalization;
using HomePort.Integrations.Nextcloud;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Homepage.Widgets.AppCards;

namespace HomePort.Web.Homepage.Widgets.Nextcloud;

/// <summary>The Nextcloud card: users active today, users, files and free space, and the version, from the Server info app.</summary>
public partial class NextcloudWidget
{
    public const string TypeId = "nextcloud";

    internal static readonly AppCardApp App = new(
        TypeId, "Nextcloud", "https://cloud.example.lan", FetchAsync,
        SecretName: "homepage.nextcloud.token",
        SecretLabel: "Server info token",
        SecretHelp: "Set one under Administration settings, System (the Server info app), at the bottom. It can only read this summary.");

    internal override AppCardApp AppCard => App;

    private static async Task<AppCardReading> FetchAsync(AppCardFetch fetch)
    {
        var answer = await fetch.Client<NextcloudClient>(TypeId).GetInfoAsync(fetch.Secret, fetch.Cancel);
        if (answer.Info is not { } info)
        {
            return AppCardReading.Failed(answer.Status);
        }

        var lines = new List<AppCardLine>();
        if (info.ActiveToday is { } active)
        {
            lines.Add(new("Active today", Number(active)));
        }

        if (info.Users is { } users)
        {
            lines.Add(new("Users", Number(users)));
        }

        if (info.Files is { } files)
        {
            lines.Add(new("Files", Number(files)));
        }

        if (info.FreeBytes is { } free)
        {
            lines.Add(new("Free space", HumanText.Size(free)));
        }

        return new AppCardReading(UpstreamOutcome.Ok, lines, info.Version is { } version ? "Nextcloud " + version : null);
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
