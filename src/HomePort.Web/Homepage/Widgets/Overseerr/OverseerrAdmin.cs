using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Overseerr;

/// <summary>
/// What the Seerr requests settings page does, testable without a browser. The page only edits the widget's options;
/// Seerr's address and API key are single sign-on's and only Admins change them, on that page. Every action re-reads the
/// caller first (active session, still at least a Co-Admin).
/// </summary>
internal static class OverseerrAdmin
{
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, OverseerrSettings form, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        return await AdminWrite.RunAsync(db, async () =>
        {
            if (await AdminPage.ResolveCallerAsync(db, opener, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
            {
                return AdminError.NotAuthorized;
            }

            if (await RequestAdmin.ValidateAsync(db, form.RequestGroupId, form.TvDefault, form.Limit, form.RefreshMs, cancellationToken) is { } error)
            {
                return error;
            }

            form.TvDefault = form.TvDefault.Trim().ToLowerInvariant();
            await services.GetRequiredService<SettingsStore>().SaveAsync(OverseerrSettings.Section, form, cancellationToken);
            AdminAudit.Add(db, caller, time, "homepage.update", "Seerr requests settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>Lists one request with the saved connection; the message is fixed text, never Seerr's or an exception's.</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser opener, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken) is null)
        {
            return (false, AdminError.NotAuthorized.Message);
        }

        var (sso, apiKey, options) = await OverseerrSource.ReadSavedAsync(services, cancellationToken);
        if (sso.ApiUrl is null || string.IsNullOrEmpty(apiKey))
        {
            return (false, "Set Seerr's URL and API key on the Seerr single sign-on page first.");
        }

        return await TryAsync(OverseerrSource.Connect(services, sso, apiKey, options), cancellationToken);
    }

    /// <summary>One small list call: whether Seerr can be reached and takes the API key.</summary>
    internal static async Task<(bool Ok, string Message)> TryAsync(OverseerrConnection connection, CancellationToken cancellationToken)
    {
        using var deadline = RequestAdmin.Deadline(cancellationToken);
        try
        {
            var page = await connection.Client.GetRequestsAsync(connection.Caller, 1, 0, "all", null, deadline.Token);
            return (true, $"Connected. Seerr has {page.Total} request(s).");
        }
        catch (IntegrationException exception) when (exception.Status is 401 or 403)
        {
            return (false, "Seerr refused the API key.");
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            return (false, $"Seerr answered {status}. Check the URL.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (false, "Seerr couldn't be reached or sent an answer HomePort couldn't read. Check the URL and the certificate options.");
        }
    }
}
