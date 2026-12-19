namespace HomePort.Import;

// CouchPotato, SickRage, Trakt, Emby Live TV and JellyStat, spread into the lists in SettingsMap.cs. Methods, not
// fields: static fields in partial files initialise in an unspecified order.
public static partial class SettingsMap
{
    private static SettingRule[] PvrAndStatsSettings() =>
    [
        // Several servers: comma-separated URLs, one API key per URL in the token secret, as for Sonarr.
        new("homepage.couchpotato", "url", "couchpotatoURL", Text, ""),
        new("homepage.couchpotato", "disableCertCheck", "couchpotatoDisableCertCheck", Flag, false),
        new("homepage.couchpotato", "useCustomCertificate", "couchpotatoUseCustomCertificate", Flag, false),
        new("homepage.sickrage", "url", "sickrageURL", Text, ""),
        new("homepage.sickrage", "disableCertCheck", "sickrageDisableCertCheck", Flag, false),
        new("homepage.sickrage", "useCustomCertificate", "sickrageUseCustomCertificate", Flag, false),

        new("homepage.trakt", "clientId", "traktClientId", Text, ""),
        new("homepage.trakt", "pastDays", "calendarStartTrakt", Number, 14),
        new("homepage.trakt", "futureDays", "calendarEndTrakt", Number, 14),
        new("homepage.trakt", "accessTokenExpires", "traktAccessTokenExpires", Text, ""),

        // The Emby connection is homepage.emby's (embyURL, embyToken).
        new("homepage.embylivetvtracker", "daysShown", "homepageEmbyLiveTVTrackerDaysShown", Number, 7),
        new("homepage.embylivetvtracker", "compactView", "homepageEmbyLiveTVTrackerCompactView", Flag, false),
        new("homepage.embylivetvtracker", "showDuration", "homepageEmbyLiveTVTrackerShowDuration", Flag, true),
        new("homepage.embylivetvtracker", "showSeriesInfo", "homepageEmbyLiveTVTrackerShowSeriesInfo", Flag, true),
        new("homepage.embylivetvtracker", "showUserInfo", "homepageEmbyLiveTVTrackerShowUserInfo", Flag, false),
        new("homepage.embylivetvtracker", "maxItems", "homepageEmbyLiveTVTrackerMaxItems", Number, 10),
        new("homepage.embylivetvtracker", "showCompleted", "homepageEmbyLiveTVTrackerShowCompleted", Flag, true),
        new("homepage.embylivetvtracker", "maxCompletedItems", "homepageEmbyLiveTVTrackerMaxCompletedItems", Number, 5),

        new("homepage.jellystat", "url", "jellyStatURL", Text, ""),
        new("homepage.jellystat", "internalUrl", "jellyStatInternalURL", Text, ""),
        new("homepage.jellystat", "disableCertCheck", "jellyStatDisableCertCheck", Flag, false),
        new("homepage.jellystat", "useCustomCertificate", "jellyStatUseCustomCertificate", Flag, false),
        new("homepage.jellystat", "displayMode", "homepageJellyStatDisplayMode", Text, "native"),
        new("homepage.jellystat", "days", "homepageJellyStatDays", Number, 30),
        new("homepage.jellystat", "showLibraries", "homepageJellyStatShowLibraries", Flag, true),
        new("homepage.jellystat", "showUsers", "homepageJellyStatShowUsers", Flag, true),
        new("homepage.jellystat", "showMostWatched", "homepageJellyStatShowMostWatched", Flag, true),
        new("homepage.jellystat", "showRecentActivity", "homepageJellyStatShowRecentActivity", Flag, true),
        new("homepage.jellystat", "maxItems", "homepageJellyStatMaxItems", Number, 10),
        new("homepage.jellystat", "showMostWatchedMovies", "homepageJellyStatShowMostWatchedMovies", Flag, true),
        new("homepage.jellystat", "showMostWatchedShows", "homepageJellyStatShowMostWatchedShows", Flag, true),
        new("homepage.jellystat", "showMostListenedMusic", "homepageJellyStatShowMostListenedMusic", Flag, true),
        new("homepage.jellystat", "mostWatchedCount", "homepageJellyStatMostWatchedCount", Number, 10),
        new("homepage.jellystat", "iframeHeight", "homepageJellyStatIframeHeight", Number, 800),
        new("homepage.jellystat", "iframeScrolling", "homepageJellyStatIframeScrolling", Flag, true),
    ];

    private static SecretRule[] PvrAndStatsSecrets() =>
    [
        new("homepage.couchpotato.token", "couchpotatoToken"),
        new("homepage.sickrage.token", "sickrageToken"),
        new("homepage.trakt.clientSecret", "traktClientSecret"),
        new("homepage.trakt.accessToken", "traktAccessToken"),
        new("homepage.trakt.refreshToken", "traktRefreshToken"),
        new("homepage.jellystat.apiKey", "jellyStatApikey"),
    ];

    private static WidgetRule[] PvrAndStatsWidgets() =>
    [
        // Organizr shows these three inside its calendar item, so they have no order key of their own.
        new("couchpotato", "homepageCouchpotatoEnabled", "homepageCouchpotatoAuth") { Position = 14 },
        new("sickrage", "homepageSickrageEnabled", "homepageSickrageAuth") { Position = 14 },
        new("trakt", "homepageTraktEnabled", "homepageTraktAuth") { Position = 14 },
        new("embylivetvtracker", "homepageEmbyLiveTVTrackerEnabled", "homepageEmbyLiveTVTrackerAuth", new OrderKey("homepageOrderEmbyLiveTVTracker", 46)),
        new("jellystat", "homepageJellyStatEnabled", "homepageJellyStatAuth", new OrderKey("homepageOrderJellyStat", 48)),
    ];
}
