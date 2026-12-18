namespace HomePort.Integrations.Ombi;

/// <summary>
/// The Ombi request widget's settings, section <c>homepage.ombi</c> (names and defaults are the importer's contract in
/// docs/import.md). The API key is the secret <see cref="ApiKeySecret"/>, never stored here.
/// </summary>
public sealed class OmbiSettings
{
    public const string Section = "homepage.ombi";

    public const string ApiKeySecret = "homepage.ombi.apiKey";

    public string Url { get; set; } = string.Empty;

    /// <summary><c>ombiAlias</c>: name people by their Ombi alias instead of their user name.</summary>
    public bool Alias { get; set; }

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary><c>homepageOmbiRequestAuth</c>: the highest group id that may search and request.</summary>
    public int RequestGroupId { get; set; } = 1;

    /// <summary><c>ombiLimitUser</c>: people below Co-Admin only see their own requests.</summary>
    public bool LimitUser { get; set; }

    public int RefreshMs { get; set; } = 600_000;

    /// <summary><c>ombiTvDefault</c>: which seasons a series request asks for, <c>all</c>, <c>first</c> or <c>last</c>.</summary>
    public string TvDefault { get; set; } = "all";

    /// <summary><c>ombiLimit</c>: the most requests listed.</summary>
    public int Limit { get; set; } = 50;

    public bool DefaultFilterAvailable { get; set; } = true;

    public bool DefaultFilterUnavailable { get; set; } = true;

    public bool DefaultFilterApproved { get; set; } = true;

    public bool DefaultFilterUnapproved { get; set; } = true;

    public bool DefaultFilterDenied { get; set; } = true;

    /// <summary>
    /// Where Ombi is and how to reach it; null when the URL is empty or not a usable http(s) URL. Requests get the shared
    /// fixed timeout, not one derived from the refresh interval.
    /// </summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
