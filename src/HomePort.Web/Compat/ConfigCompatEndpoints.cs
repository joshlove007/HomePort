using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Settings;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's config routes (docs/spec/api/settings.md), level 1. HomePort has no config.php: <see cref="ConfigView"/>
/// and <see cref="ConfigUpdate"/> translate to and from its settings sections and secrets. Unlike Organizr, every secret
/// reads <c>***Secure***</c> (a documented divergence), and sending that back leaves the secret as it is.
/// </summary>
internal static class ConfigCompatEndpoints
{
    /// <summary>A config body larger than this isn't a config (Organizr's whole config.php stays well under it).</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    public static RouteGroupBuilder MapConfigCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/config", async (HttpContext http, HomePortDb db, CancellationToken cancellationToken) =>
            OrganizrResponse.Success(await ReadAsync(http, db, cancellationToken))).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/config/search/{term}", SearchAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/config/{item}", GetAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPut("/config", UpdateAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    /// <summary>
    /// The config as <paramref name="http"/>'s caller may read it: below Admin, and for an API token without the
    /// <c>admin</c> scope, the HealthChecks plugin's check ids are masked too (an id alone lets anyone send pings).
    /// </summary>
    internal static async Task<SortedDictionary<string, JsonNode?>> ReadAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var config = await ConfigView.ReadAsync(db, cancellationToken);
        if (CompatCaller.From(http) is not { GroupId: GroupLevels.Admin, IsScopedToken: false } && config.TryGetValue(HealthCheckItem.ConfigKey, out var items))
        {
            config[HealthCheckItem.ConfigKey] = HealthCheckItem.MaskIds(global::HomePort.Import.SettingsMap.Scalar(items) as string);
        }

        return config;
    }

    private static async Task<IResult> GetAsync(string item, HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var config = await ReadAsync(http, db, cancellationToken);
        return config.TryGetValue(item, out var value) && value is not null
            ? OrganizrResponse.Success(value, $"The value for {item}")
            : OrganizrResponse.Error($"{item} is not defined or is blank", StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> SearchAsync(string term, HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var config = await ReadAsync(http, db, cancellationToken);
        var found = config.Where(entry => entry.Key.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        return OrganizrResponse.Success(found, $"Search results for term: {term}");
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // Changes settings, so a browser may only send it from HomePort's own pages; scripts with the API key pass.
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return OrganizrResponse.Error($"Not authorized for current Route: {http.Request.PathBase}{http.Request.Path}", StatusCodes.Status401Unauthorized);
        }

        var (body, broken) = await ReadBodyAsync(http.Request, cancellationToken);
        if (broken)
        {
            return OrganizrResponse.Error("A name or a text in the request has half a character in it (a lone surrogate)", StatusCodes.Status422UnprocessableEntity);
        }

        if (body is null)
        {
            return OrganizrResponse.Error("Request body is too large", StatusCodes.Status413PayloadTooLarge);
        }

        var error = await ConfigUpdate.ApplyAsync(http, CompatCaller.From(http), body, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Config items updated");
    }

    /// <summary>
    /// The JSON object sent, key by key (the last of duplicate keys wins). Anything that isn't a JSON object is empty, as
    /// Organizr reads it; null when the body is over <see cref="MaxBodyBytes"/>. Broken when
    /// a text in it can't be read (<see cref="Backups.SettingsCheck.HasBrokenText"/>).
    /// </summary>
    private static async Task<(Dictionary<string, JsonNode?>? Values, bool Broken)> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return (values, false);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return (null, false);
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            if (Backups.SettingsCheck.HasBrokenText(document.RootElement))
            {
                return (values, true);
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    values[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                }
            }
        }
        catch (JsonException)
        {
            values.Clear();
        }

        return (values, false);
    }
}
