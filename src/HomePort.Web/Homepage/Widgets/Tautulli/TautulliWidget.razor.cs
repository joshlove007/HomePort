using HomePort.Integrations;
using HomePort.Integrations.Tautulli;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>The Tautulli card's hooks: its data, its setup check, its routes and its artwork.</summary>
public sealed partial class TautulliWidget
{
    public const string TypeId = "tautulli";

    public const string SettingsPagePath = "/admin/homepage/tautulli";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        // The gate checked the settings a moment ago; a change in between counts as not set up (a 502 for the card).
        var connection = await TautulliConnection.OpenSavedAsync(context.Services, context.Aborted)
            ?? throw new HttpRequestException("Tautulli isn't set up.");
        var stats = await context.Services.GetRequiredService<TautulliFeed>().GetStatsAsync(context.Services, connection, context.Aborted);
        return stats.Outcome == TautulliOutcome.Ok
            ? TautulliCard.Build(stats, connection.Settings, context.CallerGroupId)
            : throw new HttpRequestException("Tautulli had no usable stats.");
    }

    /// <summary>Organizr's not_empty check: <c>tautulliURL</c>, then <c>tautulliApikey</c>.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, apiKey) = await TautulliConnection.ReadSavedAsync(context.Services, context.Aborted);
        return MissingSetting(settings, apiKey);
    }

    internal static string? MissingSetting(TautulliSettings settings, string? apiKey) =>
        settings.Server() is null ? "tautulliURL"
        : TautulliSettings.First(apiKey).Length == 0 ? "tautulliApikey"
        : null;

    public override void AddServices(WebApplicationBuilder builder)
    {
        builder.Services.AddIntegrationClient(TautulliConnection.ClientName);
        builder.Services.AddSingleton<TautulliFeed>();
    }

    public override void MapCompat(RouteGroupBuilder api) => TautulliCompat.Map(api);

    /// <summary>
    /// Artwork of the rows the caller's card or compat data contains, and nothing else: <c>img</c> must be the thumb,
    /// show poster or art of a movie or TV row in a list the caller may see (so nobody can step through rating keys, or
    /// see items from excluded libraries). Fetched through Tautulli, which adds the Plex token itself; HomePort adds the
    /// API key here, on the server.
    /// </summary>
    public override async Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context)
    {
        var (connection, allowed) = await AllowsAsync(request, context);
        if (allowed is null)
        {
            // Unknown (Tautulli is down) isn't "no": a refusal would delete the cached copy for good.
            throw new HttpRequestException("Tautulli couldn't say whether the image is shown.");
        }

        if (allowed is false)
        {
            throw new HomepageImageRefusedException();
        }

        return await connection!.Client(context.Services).GetImageAsync(connection.ApiKey, request.Image, request.Width, request.Height, context.Aborted);
    }

    /// <summary>The same rule for a cached copy, so a list switched off or a library excluded later stops showing at once.</summary>
    public override async Task<bool> CanServeCachedImageAsync(HomepageImageRequest request, HomepageWidgetContext context) =>
        (await AllowsAsync(request, context)).Allowed ?? throw new HttpRequestException("Tautulli couldn't say whether the image is shown.");

    /// <summary>Tautulli's address: artwork cached through another Tautulli (and so maybe another Plex) is never served.</summary>
    public override async Task<string?> ImageCacheScopeAsync(HomepageWidgetContext context) =>
        (await context.GetSettingsAsync<TautulliSettings>()).Server()?.BaseUri.AbsoluteUri;

    /// <summary>Whether <paramref name="request"/>'s image belongs to a row the caller's card or compat data contains; null when Tautulli couldn't be asked.</summary>
    private static async Task<(TautulliConnection? Connection, bool? Allowed)> AllowsAsync(HomepageImageRequest request, HomepageWidgetContext context)
    {
        if (!TautulliClient.IsImagePath(request.Image))
        {
            return (null, false);
        }

        if (await TautulliConnection.OpenSavedAsync(context.Services, context.Aborted) is not { } connection)
        {
            return (null, false);
        }

        var stats = await context.Services.GetRequiredService<TautulliFeed>().GetStatsAsync(context.Services, connection, context.Aborted);
        return stats.Outcome != TautulliOutcome.Ok
            ? (connection, null)
            : (connection, TautulliRows.ImagePaths(stats, connection.Settings, context.CallerGroupId).Contains(request.Image));
    }
}
