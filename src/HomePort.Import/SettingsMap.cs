namespace HomePort.Import;

/// <summary>How a config value is converted for its HomePort setting.</summary>
public enum ValueKind
{
    Text,
    Flag,
    Number,

    /// <summary>Comma-separated text, becomes a JSON array of trimmed, non-empty strings.</summary>
    List,

    /// <summary>JSON object text (group mappings), becomes a JSON object; empty text becomes <c>{}</c>.</summary>
    JsonObject,

    /// <summary>
    /// A JSON list kept as JSON text (HealthChecks' services): a list or keyed object (a PHP array), stored compact.
    /// Empty text stays empty; anything else isn't one.
    /// </summary>
    JsonText,
}

/// <summary>
/// Organizr config key <see cref="Key"/> becomes property <see cref="Property"/> of settings section
/// <see cref="Section"/>. <see cref="Default"/> is Organizr's default (settings.md), used when the key isn't in the file
/// so the section holds the values Organizr actually ran with; null leaves the property out instead.
/// </summary>
public sealed record SettingRule(string Section, string Property, string Key, ValueKind Kind, object? Default);

/// <summary>Organizr config key <see cref="Key"/> is stored in HomePort's secret store as <see cref="Name"/>.</summary>
public sealed record SecretRule(string Name, string Key);

/// <summary>One <c>homepageOrder*</c> key and its default position (settings.md), used when the key is left out.</summary>
public sealed record OrderKey(string Key, int Default);

/// <summary>A homepage widget: HomePort's type, Organizr's enabled and group keys and its order keys (the lowest wins).</summary>
public sealed record WidgetRule(string Type, string EnabledKey, string GroupKey, params OrderKey[] OrderKeys)
{
    /// <summary>
    /// The position of a widget Organizr has no order key for (the apps that feed Organizr's calendar); such a widget
    /// keeps whatever position it has in HomePort.
    /// </summary>
    public int Position { get; init; }

    /// <summary>The group Organizr gives the widget when its group key is left out (1 for most, 999 for Donate).</summary>
    public int DefaultGroupId { get; init; } = OwnWaters.Identity.GroupLevels.CoAdmin;

    /// <summary>Where the widget goes when nothing says otherwise.</summary>
    public int DefaultOrder => OrderKeys.Length > 0 ? OrderKeys.Min(key => key.Default) : Position;
}

/// <summary>
/// The mapping from Organizr's config keys to HomePort settings sections, secrets and homepage widgets. The importer
/// reads config.php through it and the <c>/api/v2/config</c> routes translate both ways with it, so it's the one place
/// that knows which key lives where. Documented in docs/import.md; keep the two in step.
/// </summary>
public static partial class SettingsMap
{
    private const ValueKind Text = ValueKind.Text;
    private const ValueKind Flag = ValueKind.Flag;
    private const ValueKind Number = ValueKind.Number;
    private const ValueKind List = ValueKind.List;
    private const ValueKind JsonObject = ValueKind.JsonObject;

    public const string DefaultSandbox = "allow-presentation,allow-forms,allow-same-origin,allow-pointer-lock,allow-scripts,allow-popups,allow-modals,allow-top-navigation,allow-downloads,allow-orientation-lock,allow-popups-to-escape-sandbox,allow-top-navigation-by-user-activation";
    public const string DefaultIframeAllow = "fullscreen,autoplay,clipboard-read,clipboard-write,camera,microphone,speaker-selection,display-capture,web-share,encrypted-media,picture-in-picture";

    public static readonly SettingRule[] Settings =
    [
        // ldap: "enabled" and "directoryType" are worked out in code from authBackend/authType and ldapType.
        new("ldap", "mode", "authType", Text, "internal"),
        new("ldap", "hosts", "authBackendHost", List, ""),
        new("ldap", "userPrefix", "authBackendHostPrefix", Text, ""),
        new("ldap", "userSuffix", "authBackendHostSuffix", Text, ""),
        new("ldap", "bindUsername", "ldapBindUsername", Text, ""),
        new("ldap", "useSsl", "ldapSSL", Flag, false),
        new("ldap", "useStartTls", "ldapTLS", Flag, false),
        new("ldap", "baseDn", "authBaseDN", Text, ""),

        new("oidc", "enabled", "oidcEnabled", Flag, false),
        new("oidc", "autoRedirect", "oidcAutoRedirect", Flag, false),
        new("oidc", "autoRedirectProvider", "oidcAutoRedirectProvider", Text, ""),
        new("oidc", "autoRedirectLogoutUrl", "oidcAutoRedirectLogoutUrl", Text, ""),
        new("oidc", "autoCreateUsers", "oidcAutoCreateUsers", Flag, true),
        new("oidc", "linkExistingUsers", "oidcLinkExistingUsers", Flag, true),
        new("oidc", "defaultGroupId", "oidcDefaultGroupId", Number, 4),
        new("oidc", "groupClaim", "oidcGroupClaimName", Text, "groups"),
        new("oidc", "groupMappings", "oidcGroupMappings", JsonObject, "{}"),
        new("oidc", "groupMappingMode", "oidcGroupMappingMode", Text, "first"),
        new("oidc", "updateGroupsOnLogin", "oidcUpdateGroupsOnLogin", Flag, false),

        new("oidc.entra", "enabled", "oidcEntraEnabled", Flag, false),
        new("oidc.entra", "name", "oidcEntraName", Text, "Microsoft"),
        new("oidc.entra", "tenantId", "oidcEntraTenantId", Text, ""),
        new("oidc.entra", "clientId", "oidcEntraClientId", Text, ""),
        new("oidc.entra", "clientSecretExpires", "oidcEntraClientSecretExpires", Text, ""),
        new("oidc.entra", "discoveryUrl", "oidcEntraDiscoveryUrl", Text, ""),
        new("oidc.entra", "scopes", "oidcEntraScopes", List, "openid,profile,email,User.Read"),
        new("oidc.entra", "groupClaim", "oidcEntraGroupClaim", Text, ""),
        new("oidc.entra", "groupMappings", "oidcEntraGroupMappings", JsonObject, ""),
        new("oidc.entra", "updateGroupsOnLogin", "oidcEntraUpdateGroupsOnLogin", Text, "global"),

        new("oidc.synology", "enabled", "oidcSynologyEnabled", Flag, false),
        new("oidc.synology", "name", "oidcSynologyName", Text, "Synology"),
        new("oidc.synology", "clientId", "oidcSynologyClientId", Text, ""),
        new("oidc.synology", "discoveryUrl", "oidcSynologyDiscoveryUrl", Text, ""),
        new("oidc.synology", "scopes", "oidcSynologyScopes", List, "openid,email,groups"),
        new("oidc.synology", "groupClaim", "oidcSynologyGroupClaim", Text, ""),
        new("oidc.synology", "groupMappings", "oidcSynologyGroupMappings", JsonObject, ""),
        new("oidc.synology", "updateGroupsOnLogin", "oidcSynologyUpdateGroupsOnLogin", Text, "global"),

        new("signin", "layout", "oidcLoginLayout", Text, "classic"),
        new("signin", "resetUrl", "loginResetUrl", Text, ""),
        new("signin", "resetText", "loginResetText", Text, ""),
        new("signin", "forgotUsernameUrl", "loginForgotUsernameUrl", Text, ""),
        new("signin", "forgotUsernameText", "loginForgotUsernameText", Text, ""),
        new("signin", "registerUrl", "loginRegisterUrl", Text, ""),
        new("signin", "registerText", "loginRegisterText", Text, ""),
        new("signin", "newTab", "loginLinksNewTab", Flag, true),
        new("signin", "rememberMeDays", "rememberMeDays", Number, 7),
        new("signin", "rememberMeDefault", "rememberMe", Flag, true),
        new("signin", "maxLoginAttempts", "loginAttempts", Number, 5),
        new("signin", "lockoutMs", "loginLockout", Number, 60000),
        new("signin", "matchUserAgent", "matchUserAgents", Flag, false),
        new("signin", "matchUserIp", "matchUserIP", Flag, false),

        // "recoveryEnabled" and "registration" are worked out in code from disableRecoverPass, hideRegistration and
        // registrationPassword (OrganizrImport.SelfService.cs).
        new("signin.selfservice", "recoveryText", "customForgotPassText", Text, ""),

        new("sso.jellyfin", "enabled", "ssoJellyfin", Flag, false),
        new("sso.jellyfin", "url", "jellyfinURL", Text, ""),
        new("sso.jellyfin", "publicUrl", "jellyfinSSOURL", Text, ""),
        new("sso.jellyfin", "quickConnectForOidc", "jellyfinOIDCQuickConnect", Flag, true),
        new("sso.jellyfin", "disableCertCheck", "jellyfinDisableCertCheck", Flag, false),
        new("sso.jellyfin", "useCustomCertificate", "jellyfinUseCustomCertificate", Flag, false),
        new("sso.jellyfin", "pluginRepository", "jellyfinPluginRepository", Text, null),

        new("sso.seerr", "enabled", "ssoOverseerr", Flag, false),
        new("sso.seerr", "url", "overseerrURL", Text, ""),
        new("sso.seerr", "authType", "overseerrAuthType", Text, "auto"),
        new("sso.seerr", "fallbackUser", "overseerrFallbackUser", Text, ""),
        new("sso.seerr", "disableCertCheck", "overseerrDisableCertCheck", Flag, false),
        new("sso.seerr", "useCustomCertificate", "overseerrUseCustomCertificate", Flag, false),

        new("sso.plex", "enabled", "ssoPlex", Flag, false),

        new("homepage.plex", "url", "plexURL", Text, ""),
        new("homepage.plex", "tabUrl", "plexTabURL", Text, ""),
        new("homepage.plex", "tabName", "plexTabName", Text, ""),
        new("homepage.plex", "disableCertCheck", "plexDisableCertCheck", Flag, false),
        new("homepage.plex", "useCustomCertificate", "plexUseCustomCertificate", Flag, false),
        new("homepage.plex", "streams", "homepagePlexStreams", Flag, false),
        new("homepage.plex", "streamsGroupId", "homepagePlexStreamsAuth", Number, 1),
        new("homepage.plex", "streamsExclude", "homepagePlexStreamsExclude", Text, ""),
        new("homepage.plex", "recent", "homepagePlexRecent", Flag, false),
        new("homepage.plex", "recentGroupId", "homepagePlexRecentAuth", Number, 1),
        new("homepage.plex", "recentExclude", "homepagePlexRecentExclude", Text, ""),
        new("homepage.plex", "playlist", "homepagePlexPlaylist", Flag, false),
        new("homepage.plex", "playlistGroupId", "homepagePlexPlaylistAuth", Number, 1),
        new("homepage.plex", "searchExclude", "homepagePlexSearchExclude", Text, ""),
        new("homepage.plex", "recentlyAddedMethod", "homepagePlexRecentlyAddedMethod", Text, "legacy"),
        new("homepage.plex", "streamRefreshMs", "homepageStreamRefresh", Number, 60000),
        new("homepage.plex", "recentRefreshMs", "homepageRecentRefresh", Number, 60000),
        new("homepage.plex", "recentLimit", "homepageRecentLimit", Number, 50),
        new("homepage.plex", "showStreamNames", "homepageShowStreamNames", Flag, false),
        new("homepage.plex", "showStreamNamesGroupId", "homepageShowStreamNamesAuth", Number, 1),
        new("homepage.plex", "showStreamNamesWithoutIp", "homepageShowStreamNamesWithoutIp", Flag, false),
        new("homepage.plex", "showStreamNamesWithoutIpGroupId", "homepageShowStreamNamesWithoutIpAuth", Number, 1),
        new("homepage.plex", "useCustomStreamNames", "homepageUseCustomStreamNames", Flag, false),
        new("homepage.plex", "cacheImageSize", "cacheImageSize", Number, 2),

        new("homepage.speedtest", "url", "speedtestURL", Text, ""),
        new("homepage.speedtest", "header", "speedtestHeader", Text, "Speedtest"),
        new("homepage.speedtest", "headerToggle", "speedtestHeaderToggle", Flag, true),
        new("homepage.speedtest", "disableCertCheck", "speedtestDisableCertCheck", Flag, false),
        new("homepage.speedtest", "useCustomCertificate", "speedtestUseCustomCertificate", Flag, false),
        new("homepage.speedtest", "refreshMs", "homepageSpeedtestRefresh", Number, 1800000),

        new("homepage.unifi", "url", "unifiURL", Text, ""),
        new("homepage.unifi", "username", "unifiUsername", Text, ""),
        new("homepage.unifi", "siteName", "unifiSiteName", Text, ""),
        new("homepage.unifi", "disableCertCheck", "unifiDisableCertCheck", Flag, true),
        new("homepage.unifi", "useCustomCertificate", "unifiUseCustomCertificate", Flag, false),
        new("homepage.unifi", "refreshMs", "homepageUnifiRefresh", Number, 600000),

        new("homepage.qbittorrent", "url", "qBittorrentURL", Text, ""),
        new("homepage.qbittorrent", "username", "qBittorrentUsername", Text, ""),
        new("homepage.qbittorrent", "hideSeeding", "qBittorrentHideSeeding", Flag, false),
        new("homepage.qbittorrent", "hideCompleted", "qBittorrentHideCompleted", Flag, false),
        new("homepage.qbittorrent", "sortOrder", "qBittorrentSortOrder", Text, "eta"),
        new("homepage.qbittorrent", "reverseSorting", "qBittorrentReverseSorting", Flag, false),
        new("homepage.qbittorrent", "combine", "qBittorrentCombine", Flag, false),
        new("homepage.qbittorrent", "apiVersion", "qBittorrentApiVersion", Text, "1"),
        new("homepage.qbittorrent", "disableCertCheck", "qBittorrentDisableCertCheck", Flag, false),
        new("homepage.qbittorrent", "useCustomCertificate", "qBittorrentUseCustomCertificate", Flag, false),
        new("homepage.qbittorrent", "refreshMs", "qBittorrentRefresh", Number, 60000),
        new("homepage.qbittorrent", "socksEnabled", "qBittorrentSocksEnabled", Flag, false),
        new("homepage.qbittorrent", "socksGroupId", "qBittorrentSocksAuth", Number, 999),

        new("homepage.ombi", "url", "ombiURL", Text, ""),
        new("homepage.ombi", "alias", "ombiAlias", Flag, false),
        new("homepage.ombi", "disableCertCheck", "ombiDisableCertCheck", Flag, false),
        new("homepage.ombi", "useCustomCertificate", "ombiUseCustomCertificate", Flag, false),
        new("homepage.ombi", "requestGroupId", "homepageOmbiRequestAuth", Number, 1),
        new("homepage.ombi", "limitUser", "ombiLimitUser", Flag, false),
        new("homepage.ombi", "refreshMs", "ombiRefresh", Number, 600000),
        new("homepage.ombi", "tvDefault", "ombiTvDefault", Text, "all"),
        new("homepage.ombi", "limit", "ombiLimit", Number, 50),
        new("homepage.ombi", "defaultFilterAvailable", "ombiDefaultFilterAvailable", Flag, true),
        new("homepage.ombi", "defaultFilterUnavailable", "ombiDefaultFilterUnavailable", Flag, true),
        new("homepage.ombi", "defaultFilterApproved", "ombiDefaultFilterApproved", Flag, true),
        new("homepage.ombi", "defaultFilterUnapproved", "ombiDefaultFilterUnapproved", Flag, true),
        new("homepage.ombi", "defaultFilterDenied", "ombiDefaultFilterDenied", Flag, true),

        // Seerr's URL, API key and certificate options are sso.seerr's: Organizr uses one set for both.
        new("homepage.overseerr", "requestGroupId", "homepageOverseerrRequestAuth", Number, 1),
        new("homepage.overseerr", "limitUser", "overseerrLimitUser", Flag, false),
        new("homepage.overseerr", "refreshMs", "overseerrRefresh", Number, 600000),
        new("homepage.overseerr", "tvDefault", "overseerrTvDefault", Text, "all"),
        new("homepage.overseerr", "prefer4k", "overseerrPrefer4K", Flag, false),
        new("homepage.overseerr", "limit", "overseerrLimit", Number, 50),
        new("homepage.overseerr", "defaultFilterAvailable", "overseerrDefaultFilterAvailable", Flag, true),
        new("homepage.overseerr", "defaultFilterUnavailable", "overseerrDefaultFilterUnavailable", Flag, true),
        new("homepage.overseerr", "defaultFilterApproved", "overseerrDefaultFilterApproved", Flag, true),
        new("homepage.overseerr", "defaultFilterUnapproved", "overseerrDefaultFilterUnapproved", Flag, true),
        new("homepage.overseerr", "defaultFilterDenied", "overseerrDefaultFilterDenied", Flag, true),
        // Jellyfin's URL, key and certificate options are the sso.jellyfin ones (one set of keys in Organizr).
        new("homepage.jellyfin", "streams", "homepageJellyfinStreams", Flag, false),
        new("homepage.jellyfin", "streamsGroupId", "homepageJellyStreamsAuth", Number, 1),
        new("homepage.jellyfin", "recent", "homepageJellyfinRecent", Flag, false),
        new("homepage.jellyfin", "recentGroupId", "homepageJellyfinRecentAuth", Number, 1),
        new("homepage.jellyfin", "link", "homepageJellyfinLink", Text, null),
        new("homepage.jellyfin", "tabUrl", "jellyfinTabURL", Text, null),
        new("homepage.jellyfin", "tabName", "jellyfinTabName", Text, ""),

        new("homepage.emby", "url", "embyURL", Text, ""),
        new("homepage.emby", "disableCertCheck", "embyDisableCertCheck", Flag, false),
        new("homepage.emby", "useCustomCertificate", "embyUseCustomCertificate", Flag, false),
        new("homepage.emby", "streams", "homepageEmbyStreams", Flag, false),
        new("homepage.emby", "streamsGroupId", "homepageEmbyStreamsAuth", Number, 1),
        new("homepage.emby", "recent", "homepageEmbyRecent", Flag, false),
        new("homepage.emby", "recentGroupId", "homepageEmbyRecentAuth", Number, 1),
        new("homepage.emby", "link", "homepageEmbyLink", Text, null),
        new("homepage.emby", "tabUrl", "embyTabURL", Text, ""),
        new("homepage.emby", "tabName", "embyTabName", Text, ""),
        // Sonarr, Radarr, Lidarr (several servers: comma-separated URLs, one API key per URL in the token secret).
        new("homepage.sonarr", "url", "sonarrURL", Text, ""),
        new("homepage.sonarr", "unmonitored", "sonarrUnmonitored", Flag, false),
        new("homepage.sonarr", "disableCertCheck", "sonarrDisableCertCheck", Flag, false),
        new("homepage.sonarr", "useCustomCertificate", "sonarrUseCustomCertificate", Flag, false),
        new("homepage.sonarr", "queueRefreshMs", "homepageSonarrQueueRefresh", Number, 60000),
        new("homepage.radarr", "url", "radarrURL", Text, ""),
        new("homepage.radarr", "unmonitored", "radarrUnmonitored", Flag, false),
        new("homepage.radarr", "physicalRelease", "radarrPhysicalRelease", Flag, true),
        new("homepage.radarr", "digitalRelease", "radarrDigitalRelease", Flag, false),
        new("homepage.radarr", "cinemaRelease", "radarrCinemaRelease", Flag, false),
        new("homepage.radarr", "disableCertCheck", "radarrDisableCertCheck", Flag, false),
        new("homepage.radarr", "useCustomCertificate", "radarrUseCustomCertificate", Flag, false),
        new("homepage.radarr", "queueRefreshMs", "homepageRadarrQueueRefresh", Number, 60000),
        new("homepage.lidarr", "url", "lidarrURL", Text, ""),
        new("homepage.lidarr", "disableCertCheck", "lidarrDisableCertCheck", Flag, false),
        new("homepage.lidarr", "useCustomCertificate", "lidarrUseCustomCertificate", Flag, false),
        new("homepage.calendar", "pastDays", "calendarStart", Number, 14),
        new("homepage.calendar", "futureDays", "calendarEnd", Number, 14),
        new("homepage.calendar", "defaultView", "calendarDefault", Text, "month"),
        new("homepage.calendar", "firstDay", "calendarFirstDay", Number, 1),
        new("homepage.calendar", "timeFormat", "calendarTimeFormat", Text, "h(:mm)t"),
        new("homepage.calendar", "limit", "calendarLimit", Number, 1000),
        new("homepage.calendar", "refreshMs", "calendarRefresh", Number, 60000),

        new("homepage.sabnzbd", "url", "sabnzbdURL", Text, ""),
        new("homepage.sabnzbd", "combine", "sabnzbdCombine", Flag, false),
        new("homepage.sabnzbd", "disableCertCheck", "sabnzbdDisableCertCheck", Flag, false),
        new("homepage.sabnzbd", "useCustomCertificate", "sabnzbdUseCustomCertificate", Flag, false),
        new("homepage.sabnzbd", "refreshMs", "sabnzbdRefresh", Number, 60000),
        new("homepage.sabnzbd", "socksEnabled", "sabnzbdSocksEnabled", Flag, false),
        new("homepage.sabnzbd", "socksGroupId", "sabnzbdSocksAuth", Number, 999),

        new("homepage.nzbget", "url", "nzbgetURL", Text, ""),
        new("homepage.nzbget", "username", "nzbgetUsername", Text, ""),
        new("homepage.nzbget", "combine", "nzbgetCombine", Flag, false),
        new("homepage.nzbget", "disableCertCheck", "nzbgetDisableCertCheck", Flag, false),
        new("homepage.nzbget", "useCustomCertificate", "nzbgetUseCustomCertificate", Flag, true),
        new("homepage.nzbget", "refreshMs", "nzbgetRefresh", Number, 60000),
        new("homepage.nzbget", "socksEnabled", "nzbgetSocksEnabled", Flag, false),
        new("homepage.nzbget", "socksGroupId", "nzbgetSocksAuth", Number, 999),

        new("homepage.transmission", "url", "transmissionURL", Text, ""),
        new("homepage.transmission", "username", "transmissionUsername", Text, ""),
        new("homepage.transmission", "hideSeeding", "transmissionHideSeeding", Flag, false),
        new("homepage.transmission", "hideCompleted", "transmissionHideCompleted", Flag, false),
        new("homepage.transmission", "combine", "transmissionCombine", Flag, false),
        new("homepage.transmission", "disableCertCheck", "transmissionDisableCertCheck", Flag, true),
        new("homepage.transmission", "useCustomCertificate", "transmissionUseCustomCertificate", Flag, false),
        new("homepage.transmission", "refreshMs", "transmissionRefresh", Number, 60000),

        new("homepage.deluge", "url", "delugeURL", Text, ""),
        new("homepage.deluge", "hideSeeding", "delugeHideSeeding", Flag, false),
        new("homepage.deluge", "hideCompleted", "delugeHideCompleted", Flag, false),
        new("homepage.deluge", "hideStatus", "delugeHideStatus", Flag, true),
        new("homepage.deluge", "combine", "delugeCombine", Flag, false),
        new("homepage.deluge", "disableCertCheck", "delugeDisableCertCheck", Flag, false),
        new("homepage.deluge", "useCustomCertificate", "delugeUseCustomCertificate", Flag, false),
        new("homepage.deluge", "refreshMs", "delugeRefresh", Number, 60000),
        .. MoreDownloaderSettings(),
        new("homepage.tautulli", "url", "tautulliURL", Text, ""),
        new("homepage.tautulli", "disableCertCheck", "tautulliDisableCertCheck", Flag, false),
        new("homepage.tautulli", "useCustomCertificate", "tautulliUseCustomCertificate", Flag, false),
        new("homepage.tautulli", "refreshMs", "homepageTautulliRefresh", Number, 60000),
        new("homepage.tautulli", "libraryGroupId", "homepageTautulliLibraryAuth", Number, 1),
        new("homepage.tautulli", "libraryStatsExclude", "homepageTautulliLibraryStatsExclude", Text, ""),
        new("homepage.tautulli", "viewsGroupId", "homepageTautulliViewsAuth", Number, 1),
        new("homepage.tautulli", "viewingStatsExclude", "homepageTautulliViewingStatsExclude", Text, ""),
        new("homepage.tautulli", "miscGroupId", "homepageTautulliMiscAuth", Number, 1),
        new("homepage.tautulli", "libraries", "tautulliLibraries", Flag, true),
        new("homepage.tautulli", "topMovies", "tautulliTopMovies", Flag, true),
        new("homepage.tautulli", "topTv", "tautulliTopTV", Flag, true),
        new("homepage.tautulli", "topUsers", "tautulliTopUsers", Flag, true),
        new("homepage.tautulli", "topPlatforms", "tautulliTopPlatforms", Flag, true),
        new("homepage.tautulli", "popularMovies", "tautulliPopularMovies", Flag, true),
        new("homepage.tautulli", "popularTv", "tautulliPopularTV", Flag, true),
        new("homepage.tautulli", "header", "tautulliHeader", Text, "Tautulli"),
        new("homepage.tautulli", "headerToggle", "tautulliHeaderToggle", Flag, true),
        new("homepage.tautulli", "friendlyName", "tautulliFriendlyName", Flag, true),
        new("homepage.tautulli", "socksEnabled", "tautulliSocksEnabled", Flag, false),
        new("homepage.tautulli", "socksGroupId", "tautulliSocksAuth", Number, 999),
        .. MonitorSettings(),
        .. PvrAndStatsSettings(),
        .. ExtraSettings(),
        .. IndexerSettings(),
        new("homepage.pihole", "url", "piholeURL", Text, ""),
        new("homepage.pihole", "combine", "homepagePiholeCombine", Flag, false),
        new("homepage.pihole", "headerToggle", "piholeHeaderToggle", Flag, true),
        new("homepage.pihole", "refreshMs", "homepagePiholeRefresh", Number, 10000),

        new("homepage.adguard", "url", "adguardURL", Text, ""),
        new("homepage.adguard", "username", "adGuardUsername", Text, ""),
        new("homepage.adguard", "combine", "homepageAdGuardCombine", Flag, false),
        new("homepage.adguard", "queriesToggle", "adguardQueriesToggle", Flag, true),
        new("homepage.adguard", "queriesBlockedToggle", "adguardQueriesBlockedToggle", Flag, true),
        new("homepage.adguard", "percentToggle", "adguardPercentToggle", Flag, true),
        new("homepage.adguard", "processingToggle", "adguardProcessingToggle", Flag, true),
        new("homepage.adguard", "domainListToggle", "adguardDomainListToggle", Flag, false),
        new("homepage.adguard", "headerToggle", "adguardHeaderToggle", Flag, true),
        new("homepage.adguard", "refreshMs", "homepageAdGuardRefresh", Number, 10000),

        new("bookmarks", "pluginEnabled", "BOOKMARK-enabled", Flag, false),
        new("bookmarks", "header", "homepageBookmarksHeader", Text, null),
        new("bookmarks", "headerToggle", "homepageBookmarksHeaderToggle", Flag, null),
        new("bookmarks", "refreshMs", "homepageBookmarksRefresh", Number, 3600000),

        new("speedtest", "enabled", "SPEEDTEST-enabled", Flag, false),
        new("speedtest", "menuGroupId", "SPEEDTEST-Auth-include", Number, 1),
        .. PluginSettings(),

        new("compat", "uuid", "uuid", Text, null),
        new("compat", "forwardAuthRedirect", "traefikAuthEnable", Flag, false),
        new("compat", "forwardAuthRedirectUrl", "traefikDomainOverride", Text, ""),

        new("portal", "title", "title", Text, null),
        new("portal", "unsortedTabs", "unsortedTabs", Text, "top"),
        new("portal", "sandbox", "sandbox", Text, DefaultSandbox),
        new("portal", "iframeAllow", "iframeAllow", Text, DefaultIframeAllow),
        new("portal", "expandCategoriesByDefault", "expandCategoriesByDefault", Flag, false),
        new("portal", "autoCollapseCategories", "autoCollapseCategories", Flag, false),
        new("portal", "autoExpandNavBar", "autoExpandNavBar", Flag, true),

        new("avatars", "sync", "syncUserAvatars", Flag, true),
        new("avatars", "overwrite", "syncUserAvatarsOverwrite", Flag, false),
        new("avatars", "fromDirectory", "syncUserAvatarsFromDirectory", Flag, true),
        new("avatars", "cronEnabled", "avatarSyncCronEnabled", Flag, false),
        new("avatars", "cronSchedule", "avatarSyncCronSchedule", Text, "30 3 * * *"),
    ];

    public static readonly SecretRule[] Secrets =
    [
        new("ldap.bindPassword", "ldapBindPassword"),
        new("oidc.entra.clientSecret", "oidcEntraClientSecret"),
        new("oidc.synology.clientSecret", "oidcSynologyClientSecret"),
        new("sso.jellyfin.apiKey", "jellyfinToken"),
        new("sso.seerr.apiKey", "overseerrToken"),
        new("sso.seerr.fallbackPassword", "overseerrFallbackPassword"),
        new("homepage.plex.token", "plexToken"),
        new("homepage.plex.machineId", "plexID"),
        new("homepage.unifi.password", "unifiPassword"),
        new("homepage.qbittorrent.password", "qBittorrentPassword"),
        new("homepage.ombi.apiKey", "ombiToken"),
        new("homepage.emby.apiKey", "embyToken"),
        new("homepage.sonarr.token", "sonarrToken"),
        new("homepage.radarr.token", "radarrToken"),
        new("homepage.lidarr.token", "lidarrToken"),
        // The iCal addresses can carry a private key, so they're a secret (comma separated, as Organizr keeps them).
        new("homepage.calendar.ical", "calendariCal"),
        new("homepage.sabnzbd.apiKey", "sabnzbdToken"),
        new("homepage.nzbget.password", "nzbgetPassword"),
        new("homepage.transmission.password", "transmissionPassword"),
        new("homepage.deluge.password", "delugePassword"),
        .. MoreDownloaderSecrets(),
        new("homepage.tautulli.apiKey", "tautulliApikey"),
        .. MonitorSecrets(),
        .. PvrAndStatsSecrets(),
        .. ExtraSecrets(),
        .. IndexerSecrets(),
        new("homepage.pihole.token", "piholeToken"),
        new("homepage.adguard.password", "adGuardPassword"),
        new("compat.organizrHash", "organizrHash"),
        new("compat.apiKey", "organizrAPI"),
        // HomePort.Web's SelfServiceSettings.RegistrationPasswordSecret. Registration itself is worked out in code.
        new("signin.registrationPassword", "registrationPassword"),
    ];

    public static readonly WidgetRule[] Widgets =
    [
        new("plex", "homepagePlexEnabled", "homepagePlexAuth",
            new("homepageOrderplexnowplaying", 8), new("homepageOrderplexrecent", 9), new("homepageOrderplexplaylist", 10)),
        new("speedtest", "homepageSpeedtestEnabled", "homepageSpeedtestAuth", new OrderKey("homepageOrderSpeedtest", 24)),
        new("unifi", "homepageUnifiEnabled", "homepageUnifiAuth", new OrderKey("homepageOrderunifi", 19)),
        new("qbittorrent", "homepageqBittorrentEnabled", "homepageqBittorrentAuth", new OrderKey("homepageOrderqBittorrent", 4)),
        new("emby", "homepageEmbyEnabled", "homepageEmbyAuth", new("homepageOrderembynowplaying", 11), new("homepageOrderembyrecent", 12)),
        new("jellyfin", "homepageJellyfinEnabled", "homepageJellyfinAuth", new("homepageOrderjellyfinnowplaying", 29), new("homepageOrderjellyfinrecent", 30)),
        new("sabnzbd", "homepageSabnzbdEnabled", "homepageSabnzbdAuth", new OrderKey("homepageOrdersabnzbd", 7)),
        new("nzbget", "homepageNzbgetEnabled", "homepageNzbgetAuth", new OrderKey("homepageOrdernzbget", 6)),
        new("transmission", "homepageTransmissionEnabled", "homepageTransmissionAuth", new OrderKey("homepageOrdertransmission", 3)),
        new("deluge", "homepageDelugeEnabled", "homepageDelugeAuth", new OrderKey("homepageOrderdeluge", 5)),
        .. MoreDownloaderWidgets(),
        new("tautulli", "homepageTautulliEnabled", "homepageTautulliAuth", new OrderKey("homepageOrdertautulli", 21)),
        new("pihole", "homepagePiholeEnabled", "homepagePiholeAuth", new OrderKey("homepageOrderPihole", 20)),
        new("adguard", "homepageAdGuardEnabled", "homepageAdGuardAuth", new OrderKey("homepageOrderAdguard", 42)),
        new("bookmarks", "homepageBookmarksEnabled", "homepageBookmarksAuth", new OrderKey("homepageOrderBookmarks", 40)),
        new("ombi", "homepageOmbiEnabled", "homepageOmbiAuth", new OrderKey("homepageOrderombi", 13)),
        new("overseerr", "homepageOverseerrEnabled", "homepageOverseerrAuth", new OrderKey("homepageOrderoverseerr", 39)),
        new("calendar", "homepageCalendarEnabled", "homepageCalendarAuth", new OrderKey("homepageOrdercalendar", 14)),
        // Organizr shows these three inside its calendar item, so they have no order key of their own.
        new("sonarr", "homepageSonarrEnabled", "homepageSonarrAuth") { Position = 14 },
        new("radarr", "homepageRadarrEnabled", "homepageRadarrAuth") { Position = 14 },
        new("lidarr", "homepageLidarrEnabled", "homepageLidarrAuth") { Position = 14 },
        new("sonarrqueue", "homepageSonarrQueueEnabled", "homepageSonarrQueueAuth", new OrderKey("homepageOrderSonarrQueue", 26)),
        new("radarrqueue", "homepageRadarrQueueEnabled", "homepageRadarrQueueAuth", new OrderKey("homepageOrderRadarrQueue", 27)),
        .. MonitorWidgets(),
        .. PvrAndStatsWidgets(),
        .. ExtraWidgets(),
        .. IndexerWidgets(),
    ];
}
