using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Compat;
using HomePort.Web.Homepage.Widgets.Requests;
using HomePort.Web.Sso.Seerr;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>The Seerr requests card's hooks: its data, its setup check and its routes.</summary>
public sealed partial class OverseerrWidget
{
    public const string TypeId = "overseerr";

    /// <summary>Organizr's key for the group that may search and request.</summary>
    public const string RequestKey = "homepageOverseerrRequestAuth";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        // Every load calls Seerr, so another site can't make visitors' browsers trigger one.
        if (!CompatFormKey.IsSameOrigin(context.Http.Request))
        {
            return RequestCard.CrossSite("Seerr requests");
        }

        var connection = await OverseerrSource.OpenAsync(context.Services, context.Aborted);
        var who = await RequestCaller.FromAsync(context.Http, compat: false, context.Aborted);
        var options = OverseerrSource.Options(connection.Options);
        var (requests, _, unlinked) = await OverseerrSource.ListAsync(connection, who, "all", options.ListLimit, 0, context.Aborted);
        var rows = await OverseerrSource.RowsAsync(connection, requests, options.LimitUser && !who.IsManager,
            context.Services.GetRequiredService<OverseerrTitles>(), context.Aborted);
        var canRequest = await OverseerrSource.CanRequestAsync(connection, who, context.Aborted);
        return RequestCard.Build("Seerr requests", rows, who, options, unlinked ? OverseerrSource.Unlinked : null, canRequest);
    }

    /// <summary>Organizr's not_empty check: <c>overseerrURL</c> and <c>overseerrToken</c> (stored, or a secret file named).</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var sso = await context.Services.GetRequiredService<SettingsStore>().GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, context.Aborted);
        if (sso.ApiUrl is null)
        {
            return "overseerrURL";
        }

        return string.IsNullOrWhiteSpace(sso.ApiKeyFile) && !await context.Services.GetRequiredService<SecretStore>().ExistsAsync(SeerrSsoSettings.ApiKeySecret, context.Aborted)
            ? "overseerrToken"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(OverseerrSource.ClientName);
        builder.Services.TryAddSingleton<OverseerrTitles>();
    }

    public override void MapEndpoints(IEndpointRouteBuilder app) => OverseerrEndpoints.Map(app);

    public override void MapCompat(RouteGroupBuilder api) => OverseerrCompat.Map(api);
}
