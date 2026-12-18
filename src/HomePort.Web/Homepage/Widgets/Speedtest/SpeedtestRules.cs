using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Speedtest;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Speedtest;

/// <summary>What the Speedtest settings page does, kept here so it's testable without a browser.</summary>
internal static class SpeedtestRules
{
    public const int MaxHeaderLength = 100;

    public const int MaxUrlLength = 2048;

    /// <summary>
    /// Checks and saves the settings. The TLS options decide which certificates HomePort trusts, so only an admin
    /// (not a co-admin) can change them; for anyone else the stored values are kept. Run it inside
    /// <see cref="AdminWrite.RunAsync"/> with the caller as they are now.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(HomePortDb db, TimeProvider time, CurrentUser caller, SpeedtestSettings submitted, CancellationToken cancellationToken)
    {
        if (Check(submitted) is { } error)
        {
            return error;
        }

        var store = new SettingsStore(db, time);
        var stored = await store.GetAsync<SpeedtestSettings>(SpeedtestWidget.SettingsSection, cancellationToken);
        var settings = Effective(submitted, stored, caller);
        settings.Url = settings.Url.Trim();
        settings.Header = settings.Header.Trim();
        await store.SaveAsync(SpeedtestWidget.SettingsSection, settings, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", "Homepage widget 'speedtest': settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary><paramref name="submitted"/>, with the stored TLS options unless the caller is an admin.</summary>
    public static SpeedtestSettings Effective(SpeedtestSettings submitted, SpeedtestSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return new SpeedtestSettings
        {
            Url = submitted.Url ?? string.Empty,
            Header = submitted.Header ?? string.Empty,
            HeaderToggle = submitted.HeaderToggle,
            RefreshMs = submitted.RefreshMs,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
        };
    }

    public static AdminError? Check(SpeedtestSettings settings)
    {
        var url = settings.Url?.Trim() ?? string.Empty;
        if (url.Length > MaxUrlLength || (url.Length > 0 && !IntegrationServer.TryNormalize(url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter Speedtest-Tracker's address, for example http://speedtest.lan:8080.");
        }

        if ((settings.Header?.Length ?? 0) > MaxHeaderLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {MaxHeaderLength} characters.");
        }

        return settings.RefreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= HomepageRules.MaxRefreshSeconds * 1000)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
    }

    /// <summary>
    /// Asks Speedtest-Tracker for its latest result with these settings (not cached) and says how it went. The text is
    /// for the admin: it never includes the exception's message, only what kind of failure it was.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IntegrationClients clients, SpeedtestSettings settings, CancellationToken cancellationToken)
    {
        if (Check(settings) is { } error)
        {
            return (false, error.Message);
        }

        if (SpeedtestFeed.ServerFor(settings) is not { } server)
        {
            return (false, "Enter Speedtest-Tracker's address first.");
        }

        try
        {
            var answer = await SpeedtestFeed.TestAsync(clients, server, cancellationToken);
            if (answer.Body is not { } body)
            {
                return (false, $"Speedtest-Tracker answered {(int)answer.Status} ({answer.Status}) without a result. Is this the right address?");
            }

            var card = SpeedtestView.PointOf(body);
            return card is null
                ? (true, "Connected, but Speedtest-Tracker has no successful test yet.")
                : (true, $"Connected. Latest test: {SpeedtestView.Format(card.Download)} Mbit/s down, {SpeedtestView.Format(card.Upload)} Mbit/s up.");
        }
        catch (HttpRequestException exception)
        {
            return (false, exception.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Couldn't find that host name.",
                HttpRequestError.SecureConnectionError => "The HTTPS connection failed. Check the certificate options.",
                HttpRequestError.ConnectionError => "Couldn't connect to that address.",
                _ => "Couldn't reach Speedtest-Tracker.",
            });
        }
        catch (Exception exception) when (exception is IOException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (false, "Speedtest-Tracker didn't answer in time.");
        }
    }
}
