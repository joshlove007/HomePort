namespace HomePort.Integrations.Seerr;

/// <summary>
/// The Seerr (Overseerr) request widget's options, section <c>homepage.overseerr</c> (names and defaults are the
/// importer's contract in docs/import.md). Where Seerr is and its API key aren't here: Organizr keeps one
/// <c>overseerrURL</c> and <c>overseerrToken</c> for single sign-on and the homepage, and so does HomePort, in the
/// <c>sso.seerr</c> section and its <c>sso.seerr.apiKey</c> secret.
/// </summary>
public sealed class OverseerrSettings
{
    public const string Section = "homepage.overseerr";

    /// <summary><c>homepageOverseerrRequestAuth</c>: the highest group id that may search and request.</summary>
    public int RequestGroupId { get; set; } = 1;

    /// <summary><c>overseerrLimitUser</c>: people below Co-Admin only see their own requests.</summary>
    public bool LimitUser { get; set; }

    public int RefreshMs { get; set; } = 600_000;

    /// <summary><c>overseerrTvDefault</c>: which seasons a series request asks for, <c>all</c>, <c>first</c> or <c>last</c>.</summary>
    public string TvDefault { get; set; } = "all";

    /// <summary><c>overseerrPrefer4K</c>: request in 4K when Seerr has a 4K server for the media type.</summary>
    public bool Prefer4k { get; set; }

    /// <summary><c>overseerrLimit</c>: the most requests listed.</summary>
    public int Limit { get; set; } = 50;

    public bool DefaultFilterAvailable { get; set; } = true;

    public bool DefaultFilterUnavailable { get; set; } = true;

    public bool DefaultFilterApproved { get; set; } = true;

    public bool DefaultFilterUnapproved { get; set; } = true;

    public bool DefaultFilterDenied { get; set; } = true;
}
