using HomePort.Data;
using HomePort.Integrations.Plex;
using HomePort.Integrations.PlexTv;
using HomePort.Web.Sso.Plex;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's Plex and Emby account routes (docs/spec/api/index.md "plex", "emby"). <c>GET /plex/servers</c> lists the
/// servers of the Plex account HomePort holds a token for. The two "join" routes, which create accounts on plex.tv or
/// an Emby server for anyone who asks, are not offered: the spec has no contract for them, they would act on a third
/// party's service for anonymous callers, and HomePort has no Emby integration. They answer 501.
/// </summary>
internal static class PlexCompatEndpoints
{
    public static RouteGroupBuilder MapPlexCompat(this RouteGroupBuilder api)
    {
        // Admin only (the spec says level 1): the list holds the machine ids, which only admins see on the Plex page.
        api.MapGet("/plex/servers", ServersAsync).RequireCompatGroup(GroupLevels.Admin);
        api.MapPost("/plex/register", () =>
            OrganizrResponse.Error("Creating plex.tv accounts is not available in HomePort", StatusCodes.Status501NotImplemented));
        api.MapPost("/emby/register", () =>
            OrganizrResponse.Error("Creating Emby accounts is not available in HomePort", StatusCodes.Status501NotImplemented));
        return api;
    }

    private static async Task<IResult> ServersAsync(HttpContext http, SecretStore secrets, PlexTvClient plex, CancellationToken cancellationToken)
    {
        // The calling admin's own linked Plex account first, else the server owner's token from the Plex settings.
        var caller = CompatCaller.From(http);
        var token = caller.Id is { } id ? await secrets.GetAsync(PlexSsoSettings.TokenSecretName(id), cancellationToken) : null;
        if (!PlexTvClient.IsTokenShaped(token))
        {
            token = (await secrets.GetAsync(PlexSettings.TokenSecret, cancellationToken))?.Trim();
        }

        if (!PlexTvClient.IsTokenShaped(token))
        {
            return OrganizrResponse.Error("Plex Token not setup", StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var servers = await plex.GetServersAsync(await PlexSso.ClientIdAsync(http, cancellationToken), token!, cancellationToken);
            return OrganizrResponse.Success(servers.Select(s => new Dictionary<string, object?>
            {
                ["name"] = s.Name,
                ["machineIdentifier"] = s.MachineIdentifier,
                ["owned"] = s.Owned,
                ["presence"] = s.Presence,
                ["platform"] = s.Platform,
                ["productVersion"] = s.ProductVersion,
            }).ToList());
        }
        catch (PlexTvException exception) when (exception.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return OrganizrResponse.Error("plex.tv refused the Plex token", StatusCodes.Status422UnprocessableEntity);
        }
        catch (PlexTvException)
        {
            return OrganizrResponse.Error("plex.tv couldn't be reached", StatusCodes.Status500InternalServerError);
        }
    }
}
