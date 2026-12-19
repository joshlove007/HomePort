using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.EmbyLiveTv;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.EmbyLiveTv;

/// <summary>
/// The Emby Live TV settings page's rules, testable without a browser. Everything on it is how the card looks, so
/// co-admins change it all; the connection is the Emby page's. The test only ever calls the saved Emby server.
/// </summary>
internal static class EmbyLiveTvAdmin
{
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, EmbyLiveTvSettings form, CancellationToken cancellationToken)
    {
        if (Validate(form) is { } invalid)
        {
            return invalid;
        }

        var store = services.GetRequiredService<SettingsStore>();
        var stored = await store.GetAsync<EmbyLiveTvSettings>(EmbyLiveTvSettings.Section, cancellationToken);
        // The refresh interval is the widget panel's, saved on its own.
        form.RefreshMs = stored.RefreshMs;
        await store.SaveAsync(EmbyLiveTvSettings.Section, form, cancellationToken);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update", "Emby Live TV settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    internal static AdminError? Validate(EmbyLiveTvSettings form) =>
        form.DaysShown is < 1 or > 60 ? new AdminError(StatusCodes.Status422UnprocessableEntity, "Show 1 to 60 days of scheduled recordings.")
        : form.MaxItems is < 1 or > EmbyLiveTvSettings.MaxListItems || form.MaxCompletedItems is < 0 or > EmbyLiveTvSettings.MaxListItems
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"Lists show 1 to {EmbyLiveTvSettings.MaxListItems} recordings (finished ones 0 to {EmbyLiveTvSettings.MaxListItems}).")
        : null;

    /// <summary>One uncached call to <c>LiveTv/Info</c> with the saved Emby connection: null when it isn't set up.</summary>
    public static async Task<(UpstreamOutcome? Outcome, bool Enabled)> ProbeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var saved = await EmbyLiveTvFeed.ReadSavedAsync(services, cancellationToken);
        if (saved.Server() is not { } server || string.IsNullOrEmpty(saved.ApiKey))
        {
            return (null, false);
        }

        try
        {
            var answer = await services.GetRequiredService<IntegrationClients>().Create<EmbyLiveTvClient>(EmbyLiveTvFeed.ClientName, server)
                .GetInfoAsync(saved.ApiKey, cancellationToken);
            return answer.IsRejected ? (UpstreamOutcome.Refused, false)
                : answer.Body is { ValueKind: JsonValueKind.Object } body ? (UpstreamOutcome.Ok, ArrJson.Flag(body, "IsEnabled"))
                : (UpstreamOutcome.BadAnswer, false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (Upstream.OutcomeOf(exception), false);
        }
    }

    /// <summary>The settings page's test, in words.</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var (outcome, enabled) = await ProbeAsync(services, cancellationToken);
        return outcome switch
        {
            null => (false, "Set up Emby's URL and API key on the Emby page first."),
            UpstreamOutcome.Ok when enabled => (true, "Connected. Live TV is set up on Emby."),
            UpstreamOutcome.Ok => (true, "Connected, but Live TV isn't set up on Emby yet."),
            UpstreamOutcome.Refused => (false, "Emby didn't accept the API key saved on the Emby page."),
            UpstreamOutcome.BadAnswer => (false, "Emby answered, but not with its Live TV information. Check the URL on the Emby page."),
            _ => (false, "Emby couldn't be reached. Check the URL and the certificate options on the Emby page."),
        };
    }
}
