using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>The Jellyfin admin page's "Test" button: checks the saved settings against the server.</summary>
internal static class JellyfinConnectionTest
{
    public static async Task<IReadOnlyList<SsoCheck>> RunAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        if (settings.ApiUrl is not { } url)
        {
            return [new SsoCheck(false, "Set and save the Jellyfin API URL first.")];
        }

        var client = SsoHttp.JellyfinFor(services, settings);
        var caller = new JellyfinCaller(url, JellyfinSso.ServerDeviceId);
        var checks = new List<SsoCheck>();
        try
        {
            var info = await client.GetPublicInfoAsync(caller, cancellationToken);
            checks.Add(new SsoCheck(true, $"Reached {info.ServerName} (Jellyfin {info.Version})."));
            var quickConnect = await client.IsQuickConnectEnabledAsync(caller, cancellationToken);
            checks.Add(quickConnect
                ? new SsoCheck(true, "Quick Connect is on.")
                : new SsoCheck(!settings.QuickConnectForOidc, "Quick Connect is off in Jellyfin, so people who use single sign-on can't be signed in to Jellyfin or Seerr."));
            if (quickConnect && settings.QuickConnectForOidc && !JellyfinClient.ApprovesQuickConnectForOthers(info.Version))
            {
                checks.Add(new SsoCheck(false, JellyfinClient.QuickConnectTooOld(info.Version!) + " Password sign-ins still work."));
            }
        }
        catch (Exception exception) when (SsoAdmin.IsAppFailure(exception, cancellationToken))
        {
            checks.Add(new SsoCheck(false, SsoAdmin.Describe(JellyfinClient.App, exception)));
            return checks;
        }

        if (await JellyfinSso.ApiKeyAsync(services, settings, cancellationToken) is not { } apiKey)
        {
            if (services.GetRequiredService<SecretFileRule>().Problem(settings.ApiKeyFile) is { } problem)
            {
                checks.Add(new SsoCheck(false, problem));
            }

            checks.Add(new SsoCheck(false, "No API key, so Quick Connect for single sign-on and the plugin install can't work."));
            return checks;
        }

        try
        {
            await client.GetUsersAsync(caller.WithToken(apiKey), cancellationToken);
            checks.Add(new SsoCheck(true, "The API key works."));
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            checks.Add(new SsoCheck(false, $"Jellyfin refused the API key ({status})."));
        }
        catch (Exception exception) when (SsoAdmin.IsAppFailure(exception, cancellationToken))
        {
            checks.Add(new SsoCheck(false, SsoAdmin.Describe(JellyfinClient.App, exception)));
        }

        return checks;
    }
}
