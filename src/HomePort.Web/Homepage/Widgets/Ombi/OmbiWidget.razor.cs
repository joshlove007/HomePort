using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ombi;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Ombi;

/// <summary>The Ombi requests card's hooks: its data, its setup check and its routes.</summary>
public sealed partial class OmbiWidget
{
    public const string TypeId = "ombi";

    /// <summary>Organizr's key for the group that may search and request.</summary>
    public const string RequestKey = "homepageOmbiRequestAuth";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        // Every load calls Ombi, so another site can't make visitors' browsers trigger one.
        if (!CompatFormKey.IsSameOrigin(context.Http.Request))
        {
            return RequestCard.CrossSite("Ombi requests");
        }

        var connection = await OmbiSource.OpenAsync(context);
        var who = await RequestCaller.FromAsync(context.Http, compat: false, context.Aborted);
        var options = OmbiSource.Options(connection.Settings);
        var (requests, _, unlinked) = await OmbiSource.ListAsync(connection, who, "all", options.ListLimit, 0, context.Aborted);
        var mine = options.LimitUser && !who.IsManager;
        var rows = requests.Select(r => OmbiSource.Row(r, connection.Settings.Alias, mine)).ToList();
        var canRequest = await OmbiSource.CanRequestAsync(connection, who, context.Aborted);
        return RequestCard.Build("Ombi requests", rows, who, options, unlinked ? OmbiSource.Unlinked : null, canRequest);
    }

    /// <summary>Organizr's not_empty check: <c>ombiURL</c> and <c>ombiToken</c>, on the request's snapshot.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, _) = await OmbiSource.ReadSavedAsync(context);
        return settings.Server() is null ? "ombiURL"
            : !await context.Services.GetRequiredService<SecretStore>().ExistsAsync(OmbiSettings.ApiKeySecret, context.Aborted) ? "ombiToken"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder) => builder.Services.AddIntegrationClient(OmbiSource.ClientName);

    public override void MapEndpoints(IEndpointRouteBuilder app) => OmbiEndpoints.Map(app);

    public override void MapCompat(RouteGroupBuilder api) => OmbiCompat.Map(api);
}
