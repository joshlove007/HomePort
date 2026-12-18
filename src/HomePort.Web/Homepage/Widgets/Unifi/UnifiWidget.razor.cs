using HomePort.Integrations;
using HomePort.Integrations.UniFi;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Unifi;

/// <summary>The UniFi card's data and hooks (docs/spec/homepage.md, "UniFi").</summary>
public sealed partial class UnifiWidget
{
    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        // Every load can mean a call to the controller, so another site can't make visitors' browsers trigger one.
        if (!CompatFormKey.IsSameOrigin(context.Http.Request))
        {
            return View(problem: "Open the homepage to see the network health.");
        }

        var (settings, password) = await UnifiConnect.LoadSavedAsync(context);
        if (UnifiConnect.MissingSetting(settings, password) is not null)
        {
            return View(problem: "UniFi isn't set up.", failure: HomepageCardFailure.Settings);
        }

        var result = await UnifiConnect.HealthAsync(context.Services, settings, password!, fresh: false, context.Aborted);
        if (result.Outcome == UnifiOutcome.Unreachable)
        {
            throw new HttpRequestException("The UniFi controller couldn't be reached.");
        }

        if (result.Outcome != UnifiOutcome.Ok)
        {
            return View(problem: UnifiConnect.Describe(result.Outcome), failure: result.Outcome switch
            {
                UnifiOutcome.CredentialsRejected => HomepageCardFailure.Credentials,
                UnifiOutcome.BadUrl => HomepageCardFailure.Settings,
                _ => HomepageCardFailure.Unavailable,
            });
        }

        var subsystems = UnifiCard.Subsystems(result.Body);
        return View(result.UnifiOs == true ? UnifiSettings.DefaultSite : settings.Site, subsystems);
    }

    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, password) = await UnifiConnect.LoadSavedAsync(context);
        return UnifiConnect.MissingSetting(settings, password);
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(UnifiConnect.ClientName);
        builder.Services.AddSingleton<UnifiConnections>();
    }

    public override void MapCompat(RouteGroupBuilder api) => api.MapUnifiCompat();

    private static object View(string? site = null, IReadOnlyList<UnifiSubsystem>? subsystems = null, string? problem = null, string? failure = null) => new
    {
        failure,
        site,
        subsystems = subsystems ?? [],
        empty = problem is null && subsystems is { Count: 0 },
        problem,
    };
}
