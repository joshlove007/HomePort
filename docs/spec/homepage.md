# Homepage and integrations

The homepage is an internal ("Organizr", type 0) tab whose URL is `api/v2/page/homepage`. Its
content is a vertical list of **items**; each item is shown only when its gate passes (enabled
flags, group-id threshold, required connection keys – see [api/homepage.md](api/homepage.md)).
Items poll their data route on an interval and re-render. HomePort builds its own UI; only the data
contracts, gating, ordering and upstream behaviour are specified here.

## Ordering

* Every item (and sub-block) has a config key `homepageOrder<id>` holding an integer as string
  (defaults 1–48 in the order listed in settings.md). Items are rendered in ascending value order;
  equal values keep config order. Disabled/denied items are skipped (no placeholder).
* Order ids: `customhtml01..08`, `transmission`, `qBittorrent`, `deluge`, `nzbget`, `sabnzbd`,
  `plexnowplaying`, `plexrecent`, `plexplaylist`, `embynowplaying`, `embyrecent`, `ombi`, `calendar`,
  `rTorrent`, `downloader` (legacy), `healthchecks`, `jdownloader`, `unifi`, `Pihole`, `tautulli`,
  `Monitorr`, `WeatherAndAir`, `Speedtest`, `Netdata`, `SonarrQueue`, `RadarrQueue`, `Octoprint`,
  `jellyfinnowplaying`, `jellyfinrecent`, `Jackett`, `uTorrent`, `overseerr`, `Bookmarks`, `Donate`,
  `Adguard`, `Prowlarr`, `UptimeKuma`, `PromPage`, `EmbyLiveTVTracker`, `UserWatchStats` (no
  implementation in this version), `JellyStat`.
* The admin "homepage order" editor rewrites these keys via `PUT /api/v2/config`.
* Refresh intervals: `settings.homepage.refresh` in `/launch` lists every numeric config key whose
  name contains `Refresh`; each item polls its own key (ms).

## Integration catalogue

41 homepage modules exist (40 with a settings page; `iCal` is a helper of Calendar, `Misc` only holds
the YouTube key). "License" = only offered when config `license` is `personal` (vs. all).
Upstream endpoints are the third-party products' public APIs.

| # | Item (settings name) | Category | Shows | Data route(s) | Upstream calls | Refresh key (default) | Tier |
|---|---|---|---|---|---|---|---|
| 1 | **Bookmarks** | Links | Bookmark categories + links (plugin) | `GET /plugins/bookmark/page` | none | `homepageBookmarksRefresh` (3 600 000) | **MVP** |
| 2 | **Plex** | Media Server | Now playing, recently added, playlists, details, search | `/homepage/plex/streams`, `/recent`, `/playlists`, `POST /plex/metadata`, `/plex/search/{q}`, `/homepage/image` | PMS `/status/sessions`, `/hubs/home/recentlyAdded?type=1|2|8`, `/playlists`, `/library/metadata/<key>`, `/search?query=`, `/photo/:/transcode`, `/servers`; plex.tv `/api/servers/<id>` (library list); Tautulli `get_users` (names) | `homepageStreamRefresh` (60 000), `homepageRecentRefresh` (60 000) | **MVP** |
| 3 | **Speedtest** | Monitor | Latest download/upload/ping (+avg/min/max) from Speedtest-Tracker | `/homepage/speedtest/data` | `GET /api/speedtest/latest` | `homepageSpeedtestRefresh` (1 800 000) | **MVP** |
| 4 | **UniFi** | Monitor | Controller health per subsystem (WAN/WLAN/LAN/VPN: status, clients, throughput, latency) | `/homepage/unifi/data` | `/api/login` or `/api/auth/login`, `/api/s/<site>/stat/health` or `/proxy/network/api/s/default/stat/health`, `/api/self/sites` | `homepageUnifiRefresh` (600 000) | **MVP** |
| 5 | **qBittorrent** | Downloader | Torrent queue (name, state, progress, speed, ETA, size) | `/homepage/qbittorrent/queue` | `/api/v2/auth/login` + `/api/v2/torrents/info` (or v1 `/login` + `/query/torrents`) | `qBittorrentRefresh` (60 000) | **MVP** |
| 6 | CustomHTML (8 blocks) | Custom | Admin HTML/JS blocks `customHTML01..08` | none (rendered inline) | – | – | Later |
| 7 | Calendar | HOMEPAGE (license) | Month/week/day calendar merging Sonarr, Radarr, Lidarr, SickRage, CouchPotato, Trakt, iCal | `/homepage/calendar`, `/homepage/<app>/calendar` | see those apps | `calendarRefresh` (60 000) | Later |
| 8 | iCal (helper) | – | Events from iCal URLs (`calendariCal`) incl. RRULE expansion | `/homepage/ical/calendar` | GET of each ICS URL | – | Later |
| 9 | Sonarr | PVR | Calendar + download queue | `/homepage/sonarr/calendar`, `/sonarr/queue` | `/api/v3/calendar?start=&end=&unmonitored=`, `/api/v3/queue`, `/api/v3/rootfolder` (test) | `homepageSonarrQueueRefresh` | Later |
| 10 | Radarr | PVR | Calendar (cinema/digital/physical) + queue | `/homepage/radarr/calendar`, `/radarr/queue` | `/api/v3/calendar`, `/api/v3/queue`, `/api/v3/rootfolder` | `homepageRadarrQueueRefresh` | Later |
| 11 | Lidarr | PMR | Album calendar | `/homepage/lidarr/calendar` | `/api/v1/calendar`, `/api/v1/queue` | – | Later |
| 12 | CouchPotato | PVR | Wanted movies on calendar | `/homepage/couchpotato/calendar` | `/api/<key>/media.list` | – | Later |
| 13 | SickRage / SickChill | PVR | Upcoming episodes | `/homepage/sickrage/calendar` | `/api/<key>/?cmd=future` | – | Later |
| 14 | Trakt | Calendar | Personal show/movie calendar (OAuth) | `/homepage/trakt/calendar`, `/oauth/trakt` | `api.trakt.tv/calendars/my/shows|movies/<start>/<days>` | – | Later |
| 15 | Emby | Media Server | Now playing, recent, details | `/homepage/emby/streams|recent`, `POST /emby/metadata` | `/Sessions`, `/Users/<id>/Items/Latest`, `/Items/<id>` | stream/recent | Later |
| 16 | Jellyfin | Media Server | Now playing, recent, details | `/homepage/jellyfin/streams|recent`, `POST /jellyfin/metadata` | `/Sessions?Fields=...`, `/Users`, `/Users/<id>/Items/Latest`, `/Items/<id>` (Authorization header with API key) | stream/recent | Later |
| 17 | EmbyLiveTVTracker | Media Server | Emby Live TV recordings, timers, activity | `/homepage/embyLiveTVTracker/stats|activity` | `/emby/LiveTv/Info|Recordings|Timers|SeriesTimers`, `/emby/Users` | `homepageEmbyLiveTVTrackerRefresh` (5, unit unclear – unverified) | Later |
| 18 | JellyStat | Media Server | Watch statistics (native widgets or iframe) | `/homepage/jellystat`, `POST /jellystat/metadata` | JellyStat `/api/getLibraries|getHistory|getItem...`, Jellyfin images | `homepageJellyStatRefresh` | Later |
| 19 | Tautulli | Monitor | Library stats, top/popular lists, platforms | `/homepage/tautulli/data`, `/tautulli/names` | `/api/v2?apikey=&cmd=get_home_stats|get_libraries_table|get_users` | `homepageTautulliRefresh` | Later |
| 20 | Ombi | Requests | Request list, request/approve/deny | `/homepage/ombi/requests...` | `/api/v1/Request/movie|tv`, `/api/v1/Search/...`, TMDB metadata | `ombiRefresh` (600 000) | Later |
| 21 | Overseerr / Seerr | Requests | Request list, create/approve/deny/delete, metadata | `/homepage/overseerr/...` | `/api/v1/request`, `/api/v1/movie|tv/<tmdbId>`, `/api/v1/service/radarr|sonarr`, `/api/v1/auth/me` | `overseerrRefresh` (600 000) | Later |
| 22 | SABnzbd | Downloader | Queue + history; pause/resume | `/homepage/sabnzbd/queue`, `.../pause|resume` | `/api?mode=queue|history&output=json&apikey=` | `sabnzbdRefresh` | Later |
| 23 | NZBGet | Downloader | Groups + history | `/homepage/nzbget/queue` | `/jsonrpc/listgroups`, `/jsonrpc/history` | `nzbgetRefresh` | Later |
| 24 | Transmission | Downloader | Torrents | `/homepage/transmission/queue` | RPC `/rpc` (`torrent-get`, session-id handshake) | `transmissionRefresh` | Later |
| 25 | Deluge | Downloader | Torrents (needs deluge-webapi plugin) | `/homepage/deluge/queue` | Web JSON-RPC `/json` | `delugeRefresh` | Later |
| 26 | rTorrent | Downloader | Torrents | `/homepage/rtorrent/queue` | XML-RPC `/RPC2` | `rTorrentRefresh` | Later |
| 27 | uTorrent | Downloader | Torrents | `/homepage/utorrent/queue` | `/gui/token.html`, `/gui/?token=&list=1` | `uTorrentRefresh` | Later |
| 28 | JDownloader | Downloader | Downloads via a myjd-api bridge service | `/homepage/jdownloader/queue` | GET of the configured bridge URL | `jdownloaderRefresh` | Later |
| 29 | Jackett | Utility | Indexer search, blackhole download | `/homepage/jackett/{q}`, `POST /jackett/download/` | `/api/v2.0/indexers/all/results?apikey=&Query=` | – | Later |
| 30 | Prowlarr | Utility | Indexer search, blackhole download | `/homepage/prowlarr/{q}`, `POST /prowlarr/download/` | `/api/v1/search?apikey=&query=` | – | Later |
| 31 | Pi-hole | Monitor | Queries/blocked/percent (v6 API) | `/homepage/pihole/stats` | `/api/auth` (session), `/api/stats/summary`, top blocked domains, session cleanup | `homepagePiholeRefresh` (10 000) | Later |
| 32 | AdGuardHome | Monitor | Queries, blocked, processing time, top domains | `/homepage/adguard/stats` | `/control/stats`, `/control/filtering/status` (basic auth) | `homepageAdGuardRefresh` (10 000) | Later |
| 33 | Netdata | Monitor | Up to 7 gauges/charts (CPU, RAM, net, IO, disk, custom) | `/homepage/netdata/data` | `/api/v1/data?chart=...` | `homepageNetdataRefresh` (10 000) | Later |
| 34 | Monitorr | Monitor | Service up/down list | `/homepage/monitorr/data` | `<url>/assets/php/loop.php` | `homepageMonitorrRefresh` | Later |
| 35 | UptimeKuma | Monitor | Monitor status + latency | `/homepage/kuma/data` | `/metrics` (Prometheus text, basic auth with API key) | `homepageUptimeKumaRefresh` | Later |
| 36 | PromPage | Monitor | Status page services | `/homepage/prompage/data` | `/api/services` | `homepagePromPageRefresh` | Later |
| 37 | Octoprint | Monitor | Job progress, temperatures | `/homepage/octoprint/data` | `/api/job`, `/api/printer` (X-Api-Key) | `homepageOctoprintRefresh` (10 000) | Later |
| 38 | HealthChecks | Monitor | healthchecks.io check states | `/homepage/healthchecks[/{tags}]` | `<healthChecksURL>/<tags>` with X-Api-Key | `homepageHealthChecksRefresh` (60 000) | Later |
| 39 | Weather-Air | Monitor | Weather, air quality, pollen for lat/long | `/homepage/weather/data`, `POST /weather/coordinates` | BreezoMeter weather/air/pollen APIs; Mapbox geocoding (upstream ships vendor keys – HomePort must require the admin's own) | `homepageWeatherAndAirRefresh` (3 600 000) | Later |
| 40 | Donate | Requests | Stripe checkout + donation history | `/homepage/donate...` | Stripe Checkout/Charges API | – | Later |
| 41 | Misc | Custom | YouTube API key for trailers | `/homepage/youtube/{q}` | YouTube Data API search | – | Later |

## MVP item behaviour

### Bookmarks

* Gate: `homepageBookmarksEnabled`, `homepageBookmarksAuth` (and the Bookmark plugin enabled).
* Content: categories in `order`; inside each, enabled bookmarks the viewer may see
  (`bookmark.group_id >= viewer group id`), in `order`; empty categories hidden. Each bookmark is a
  link opening in a new browser tab, with icon, name, its text colour and a horizontal gradient
  based on its background colour (darker left ~−30%, base at 70%, lighter right ~+10%; border ~+30%).
  Same data powers a full-page Bookmarks tab (`api/v2/plugins/bookmark/page`).
* Refresh: `homepageBookmarksRefresh` ms.

### Plex

Sub-blocks, each with its own enable/auth keys:
* **Now playing** (`homepagePlexStreams`, `homepagePlexStreamsAuth`): one card per session with
  backdrop, title lines, progress bar (elapsed vs duration), transcode progress, play/pause state,
  stream decision details; user name/avatar and player IP only within the "show names" permissions.
  Sessions from excluded libraries hidden. Refresh `homepageStreamRefresh`.
* **Recently added** (`homepagePlexRecent`, `homepagePlexRecentAuth`): carousel of posters filtered by
  type (movie/TV/music), newest first, up to `homepageRecentLimit` per type. Refresh
  `homepageRecentRefresh`.
* **Playlists** (`homepagePlexPlaylist`, `homepagePlexPlaylistAuth`): one carousel per video playlist,
  playlists with "private" in the title hidden. Loaded once.
* **Details pop-up** (unless `disableHomepageModals`): `POST /homepage/plex/metadata` by `metadataKey`,
  shows summary, genres, actors, rating, year; link to Plex (`address`) or into the Plex tab when
  `plexTabName`/`plexTabURL` are set.
* **Media search** (Later): `mediaSearch`, `mediaSearchAuth`, `mediaSearchType`.
* Images always go through the image proxy/cache (sizes scaled by `cacheImageSize`).
* Required: `plexURL`, `plexToken`, `plexID`; master gate `homepagePlexEnabled` + `homepagePlexAuth`.

### Speedtest

* Shows the latest test (download, upload, ping; plus average/maximum/minimum if the Tracker returns
  them) with title `speedtestHeader` (hidden when `speedtestHeaderToggle` false). Values are as
  reported by Speedtest-Tracker (Mbit/s, ms).

### UniFi

* Shows each subsystem returned by the health call (e.g. `wan`, `www`, `wlan`, `lan`, `vpn`) with
  status (`ok`/`warning`/`error`/`unknown`), and the counters the controller provides (users/guests/
  devices adopted/disconnected, gateway/ISP info, tx/rx rates, latency, speedtest values on `www`).
  Credentials: local controller account (UniFi OS: a local admin, no 2FA). Classic controllers need
  `unifiSiteName` (site *name*, often `default`); UniFi OS always uses site `default`.

### qBittorrent

* Table of torrents: name, state, progress %, download/upload speed, ETA, size, category; optional
  hiding of seeding/completed; ordering by `qBittorrentSortOrder` (+reverse). With
  `qBittorrentCombine` the list is merged into one "Downloaders" widget with other downloaders.

## Socks (API pass-through, Later)

`/api/v2/socks/<app>/<path>` and `/api/v2/multiple/socks/<app>/<instance>/<path>` forward the request
to the app's configured URL (with its API key added) when `<app>SocksEnabled` and the caller meets
`<app>SocksAuth`. Supported apps include sonarr, radarr, lidarr, sabnzbd, nzbget, qbittorrent,
tautulli. Lets browser widgets talk to an app's API without exposing its key.
