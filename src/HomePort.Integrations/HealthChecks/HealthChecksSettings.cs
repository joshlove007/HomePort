namespace HomePort.Integrations.HealthChecks;

/// <summary>
/// The HealthChecks widget's settings, section <c>homepage.healthchecks</c> (names and defaults are the importer's
/// contract in docs/import.md). The API key is a secret, <see cref="ApiKeySecret"/>, never stored here. As in Organizr,
/// <see cref="Url"/> and the key may be comma-separated lists, one key per URL in the same order, for several
/// projects or instances.
/// </summary>
public sealed class HealthChecksSettings
{
    public const string Section = "homepage.healthchecks";

    public const string ApiKeySecret = "homepage.healthchecks.apiKey";

    public const string DefaultUrl = "https://healthchecks.io/api/v1/checks/";

    /// <summary>More instances than this are ignored.</summary>
    public const int MaxInstances = 5;

    public const int MaxTags = 10;

    /// <summary>The checks endpoint itself (<c>.../api/v1/checks/</c>), not the site's address.</summary>
    public string Url { get; set; } = DefaultUrl;

    /// <summary>Only checks with all of these tags (space or comma separated); empty shows every check.</summary>
    public string Tags { get; set; } = string.Empty;

    public bool ShowDesc { get; set; }

    public bool ShowTags { get; set; }

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 60_000;

    /// <summary>The configured URLs, at most <see cref="MaxInstances"/>, in order.</summary>
    public IReadOnlyList<string> Urls() => SplitList(Url).Take(MaxInstances).ToList();

    /// <summary>The servers for <see cref="Urls"/>; null when any of them isn't a usable http(s) URL or there's none.</summary>
    public IReadOnlyList<IntegrationServer>? Servers()
    {
        var servers = Urls().Select(url => IntegrationServer.Create(url, DisableCertCheck, UseCustomCertificate)).ToList();
        return servers.Count == 0 || servers.Any(server => server is null) ? null : servers.OfType<IntegrationServer>().ToList();
    }

    /// <summary>The tag filter, at most <see cref="MaxTags"/> tags.</summary>
    public IReadOnlyList<string> TagList() => SplitTags(Tags).Take(MaxTags).ToList();

    /// <summary>A comma-separated list (URLs, API keys), trimmed, without empty entries.</summary>
    public static IEnumerable<string> SplitList(string? text) =>
        (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Tags separated by spaces or commas, as healthchecks.io writes them space-separated.</summary>
    public static IEnumerable<string> SplitTags(string? text) =>
        (text ?? string.Empty).Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal);
}
