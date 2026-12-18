using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Plugins.Speedtest;

public enum SpeedtestAccessResult
{
    Allowed,
    Disabled,
    SignInRequired,
    Forbidden,
}

/// <summary>
/// Who may run the speed test: the plugin is on and the caller is signed in and within <see cref="SpeedtestSettings.MenuGroupId"/>.
/// Organizr only hides the menu entry and leaves the test endpoints open (docs/spec/plugins.md); HomePort checks the
/// endpoints too, so nobody can use the server to burn bandwidth anonymously.
/// </summary>
internal static class SpeedtestAccess
{
    public static async Task<SpeedtestAccessResult> CheckAsync(HttpContext http)
    {
        var settings = await http.RequestServices.GetRequiredService<SettingsStore>()
            .GetAsync<SpeedtestSettings>(SpeedtestSettings.Section, http.RequestAborted);
        return Check(settings, CurrentUser.From(http));
    }

    public static SpeedtestAccessResult Check(SpeedtestSettings settings, CurrentUser caller) =>
        !settings.Enabled ? SpeedtestAccessResult.Disabled
        : !caller.IsSignedIn ? SpeedtestAccessResult.SignInRequired
        : !caller.Meets(settings.MenuGroupId) ? SpeedtestAccessResult.Forbidden
        : SpeedtestAccessResult.Allowed;

    /// <summary>404 while the plugin is off, 401 for guests, 403 for groups above the threshold.</summary>
    public static TBuilder RequireSpeedtestAccess<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) => await CheckAsync(context.HttpContext) switch
        {
            SpeedtestAccessResult.Allowed => await next(context),
            SpeedtestAccessResult.Disabled => Results.NotFound(),
            SpeedtestAccessResult.SignInRequired => Results.Unauthorized(),
            _ => Results.StatusCode(StatusCodes.Status403Forbidden),
        });
}
