using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Seerr;

namespace HomePort.Web.Sso.Seerr;

/// <summary>The Seerr admin page's "Test" button: checks the saved settings against the server.</summary>
internal static class SeerrConnectionTest
{
    public static async Task<IReadOnlyList<SsoCheck>> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
        if (settings.ApiUrl is not { } url)
        {
            return [new SsoCheck(false, "Set and save the Seerr URL first.")];
        }

        var client = SsoHttp.SeerrFor(services, settings);
        var caller = new SeerrCaller(url);
        var checks = new List<SsoCheck>();
        try
        {
            var status = await client.GetStatusAsync(caller, cancellationToken);
            checks.Add(new SsoCheck(true, $"Reached Seerr {status.Version}."));
            var server = new SeerrServer(client, caller, settings);
            var authType = await server.AuthTypeAsync(cancellationToken);
            checks.Add(new SsoCheck(true, authType == SeerrSsoSettings.AuthJellyfin
                ? "People are signed in with their Jellyfin name and password, single sign-on users with Quick Connect."
                : (await server.PublicSettingsAsync(cancellationToken)).UsesPlex
                    ? "Seerr uses Plex: people who linked their Plex account are signed in with it, others with their email address and password."
                    : "People are signed in with their email address and password; single sign-on users aren't signed in."));
        }
        catch (Exception exception) when (SsoAdmin.IsAppFailure(exception, cancellationToken))
        {
            checks.Add(new SsoCheck(false, SsoAdmin.Describe(SeerrClient.App, exception)));
            return checks;
        }

        var files = services.GetRequiredService<SecretFileRule>();
        foreach (var problem in new[] { files.Problem(settings.ApiKeyFile), files.Problem(settings.FallbackPasswordFile) }.OfType<string>().Distinct())
        {
            checks.Add(new SsoCheck(false, problem));
        }

        var apiKey = await services.GetRequiredService<SecretStore>().ResolveAsync(
            SeerrSsoSettings.ApiKeySecret, string.IsNullOrWhiteSpace(settings.ApiKeyFile) ? null : settings.ApiKeyFile.Trim(), cancellationToken);
        if (!string.IsNullOrEmpty(apiKey))
        {
            try
            {
                await client.CheckApiKeyAsync(caller with { ApiKey = apiKey }, cancellationToken);
                checks.Add(new SsoCheck(true, "The API key works."));
            }
            catch (IntegrationException exception) when (exception.Status is { } status)
            {
                checks.Add(new SsoCheck(false, $"Seerr refused the API key ({status})."));
            }
            catch (Exception exception) when (SsoAdmin.IsAppFailure(exception, cancellationToken))
            {
                checks.Add(new SsoCheck(false, SsoAdmin.Describe(SeerrClient.App, exception)));
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.FallbackUser))
        {
            checks.Add(new SsoCheck(true, $"People whose own sign-in fails get the fallback account {settings.FallbackUser}."));
        }

        return checks;
    }
}
