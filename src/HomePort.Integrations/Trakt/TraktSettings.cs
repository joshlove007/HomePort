namespace HomePort.Integrations.Trakt;

/// <summary>
/// The Trakt widget's settings, section <c>homepage.trakt</c> (docs/import.md). The client secret and the account's
/// tokens are secrets (<see cref="ClientSecretSecret"/>, <see cref="AccessTokenSecret"/>, <see cref="RefreshTokenSecret"/>),
/// never stored here. Trakt is always <c>api.trakt.tv</c>, so there is no URL to set.
/// </summary>
public sealed class TraktSettings
{
    public const string Section = "homepage.trakt";

    public const string ClientSecretSecret = "homepage.trakt.clientSecret";

    public const string AccessTokenSecret = "homepage.trakt.accessToken";

    public const string RefreshTokenSecret = "homepage.trakt.refreshToken";

    /// <summary>The longest window either way: Trakt is asked in pieces of a month, so this bounds the calls.</summary>
    public const int MaxDays = 90;

    /// <summary>The Trakt app's client id (<c>traktClientId</c>); not a secret, Trakt sends it in every API call.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Days back from today (<c>calendarStartTrakt</c>).</summary>
    public int PastDays { get; set; } = 14;

    /// <summary>Days ahead of today (<c>calendarEndTrakt</c>).</summary>
    public int FutureDays { get; set; } = 14;

    /// <summary>
    /// When the access token runs out (<c>traktAccessTokenExpires</c>): HomePort writes an ISO 8601 time, and reads that,
    /// a Unix time or any date it can parse. Empty or unreadable means "unknown": the token is renewed when Trakt refuses it.
    /// </summary>
    public string AccessTokenExpires { get; set; } = string.Empty;

    /// <summary>The redirect URI the account was linked with (HomePort's own); Trakt wants the same one to renew the tokens.</summary>
    public string RedirectUri { get; set; } = string.Empty;

    /// <summary>The card's refresh interval (HomePort's own; Organizr showed Trakt in its calendar).</summary>
    public int RefreshMs { get; set; } = 600_000;
}
