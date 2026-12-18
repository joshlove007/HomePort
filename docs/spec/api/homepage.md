# API contracts: homepage data (MVP items)

Conventions: [index.md](index.md). Item catalogue and config keys: [../homepage.md](../homepage.md).

## The homepage item gate (`item` auth)

Every data route belongs to an item (or a sub-feature of one) defined by three lists of config keys:

| List | Check | Failure |
|---|---|---|
| enabled | each key must be truthy | **409** `"<key> module is not enabled"` |
| auth | caller level <= value of each key (group id threshold) | **401** `"User not approved to view this homepage item"` |
| not_empty | each key must be non-empty | **422** `"<key> was not supplied"` |

Checks run in that order and stop at the first failure (`data: null`). The same gate decides whether
the item is rendered on the homepage at all.

## Outbound HTTP conventions (for all integrations)

* User-Agent `organizr/<version>`; connect timeout 5 s; total timeout = the item's refresh interval
  (ms values >= 1000 are treated as ms and converted to seconds) or the library default.
* TLS verification is disabled when the item's `<app>DisableCertCheck` is true **or** the URL is
  `https://` with a literal IPv4 host. When `<app>UseCustomCertificate` is true and a custom CA was
  uploaded, that CA is used (hostname verification off).
* Base URLs are normalised: scheme defaults to `http`, whitespace and trailing `/` removed.
* Secrets stored encrypted (password-type keys) are decrypted just before use.

---

## GET /api/v2/homepage/plex/streams

* **Gate:** enabled `homepagePlexEnabled`, `homepagePlexStreams`; auth `homepagePlexAuth`,
  `homepagePlexStreamsAuth`; not_empty `plexURL`, `plexToken`, `plexID`.
* **Upstream:** Plex Media Server `GET {plexURL}/status/sessions?X-Plex-Token=<plexToken>` (XML).
  Sessions whose library section id is in `homepagePlexStreamsExclude` (comma list) or that have no
  library section are dropped. If Tautulli friendly names are enabled (`homepageUseCustomStreamNames`
  with `tautulliURL` + `tautulliApikey`), names are refreshed from Tautulli `GET /api/v2?apikey=..&cmd=get_users`
  and cached in config `homepageCustomStreamNames`.
* **200**; `data` = `{"content": [PlexItem...], "plexID": "<machine id>", "showNames": true, "group": "1"}`.
* Plex non-2xx -> **401**, `data: []`. Exception -> **422**, `data: ["<error text>"]`.

## GET /api/v2/homepage/plex/recent

* **Gate:** enabled `homepagePlexEnabled`, `homepagePlexRecent`; auth `homepagePlexAuth`,
  `homepagePlexRecentAuth`; not_empty as above.
* **Upstream:** three calls `GET {plexURL}/hubs/home/recentlyAdded?X-Plex-Token=..&X-Plex-Container-Start=0&X-Plex-Container-Size=<homepageRecentLimit>&type=<1|2|8>`
  (movies, TV, music). Items in `homepagePlexRecentExclude` sections dropped; merged list sorted by
  `addedAt` descending.
* **200**; same `data` shape as streams.

## GET /api/v2/homepage/plex/playlists

* **Gate:** enabled `homepagePlexEnabled`, `homepagePlexPlaylist`; auth `homepagePlexAuth`,
  `homepagePlexPlaylistAuth`; not_empty as above.
* **Upstream:** `GET {plexURL}/playlists?...` then, for every playlist with `playlistType=video` whose
  title does not contain `private` (case-insensitive), `GET {plexURL}{playlist key}?X-Plex-Token=..`.
* **200**; `data.content` is an **object** keyed by the playlist title with all non-word characters
  removed; each value is an object with `title` (original title) plus numeric keys `0..n` holding
  PlexItems. Plex non-2xx -> **500** `"Plex API error"`.

## POST /api/v2/homepage/plex/metadata

* **Gate:** enabled `homepagePlexEnabled`; auth `homepagePlexAuth`; not_empty as above.
* Body: `key` = Plex ratingKey (missing -> **422** `"Plex Metadata key is not defined"`).
* **Upstream:** `GET {plexURL}/library/metadata/<key>?X-Plex-Token=..`. **200**, same shape (list of 1).

## PlexItem (fields used by clients)

| Field | Meaning |
|---|---|
| `type` | `movie`, `tv`, `music`, `clip`. `originalType` = Plex type (`movie`, `episode`, `show`, `season`, `track`, `album`, `clip`). |
| `title`, `secondaryTitle`, `summary` | Display strings (show title / "Season - Episode N", year, etc.). |
| `nowPlayingTitle`, `nowPlayingBottom` | Lines for the now-playing card (e.g. "Show - Episode", `S1 · E2`). |
| `ratingKey`, `metadataKey`, `uid` | Plex keys (metadataKey is what `/plex/metadata` expects). |
| `thumb`, `nowPlayingThumb` | Plex image paths (poster / backdrop). |
| `key`, `nowPlayingKey` | Cache keys (`<ratingKey>-list`, `<ratingKey>-np`; `no-list`/`no-np` when no art). |
| `imageURL`, `nowPlayingImageURL` | URL to use: either `data/cache/<key>.jpg` (fresh cache) or `api/v2/homepage/image?source=plex&img=<thumb>&height=H&width=W&key=<key>`. |
| `originalImage`, `nowPlayingOriginalImage` | Same proxy URL with `$<random>` appended to `key` (forces refresh). |
| `elapsed`, `duration` (ms), `watched` (% int), `transcoded` (% ahead), `addedAt` (unix) | Progress. |
| `state` | `play` or `pause`. `sessionType` `Transcoding`/`Direct Playing`. `stream` decision. |
| `id` (player machine id), `session`, `bandwidth`, `bandwidthType` (`lan`/`wan`) | Session info. |
| `user`, `userThumb` | Only filled when `homepageShowStreamNames` (+auth `homepageShowStreamNamesAuth`) or `homepageShowStreamNamesWithoutIp` (+its auth) allow; otherwise empty. Friendly names applied if enabled. |
| `userAddress` | Player IP when `homepageShowStreamNames` allowed, else `x.x.x.x`. |
| `address` | Deep link: `<plexTabURL>/web/index.html#!/server/<plexID>/details?key=/library/metadata/<ratingKey>` or the `app.plex.tv` equivalent. |
| `openTab`, `tabName` | True/name when `plexTabURL` and `plexTabName` set (open inside the portal tab). |
| `userStream` | `{platform, product, device, stream, videoResolution, throttled, sourceVideoCodec, videoCodec, audioCodec, sourceAudioCodec, videoDecision, audioDecision, container, audioChannels}`; decisions normalised to `Transcode`/`Direct Stream`/`Direct Play`. |
| `metadata` | `{guid, summary, rating, duration, originallyAvailableAt, year, studio, tagline, genres[], actors[{name, role, thumb}]}`. |
| `useImage` | Present for live TV (`plugins/images/homepage/livetv.png` – HomePort uses its own asset). |

Items added within the last 300 s get the placeholder image (Plex art not ready yet).

## GET /api/v2/homepage/image

* **Auth:** none in Organizr (open image proxy). HomePort SHOULD require the caller to pass the
  gate of the item matching `source` (deliberate hardening). HomePort's image cache is **not** served
  as public static files: cached artwork is only returned through this gated route, and `imageURL` /
  `nowPlayingImageURL` always point at the route (never at a `data/cache/...` path).
* **Query:** `source` (`plex`, `emby`, `jellyfin`), `img` (Plex: image path such as
  `/library/metadata/1/thumb/123`; Emby/Jellyfin: item id), `height`, `width`, `key` (cache name; a
  `$...` suffix forces refresh), `type` (Emby/Jellyfin image type, e.g. `Primary`, `Backdrop`).
* **Upstream:** Plex `GET {plexURL}/photo/:/transcode?height=H&width=W&upscale=1&url=<img>&X-Plex-Token=..`;
  Emby/Jellyfin `GET {url}/Items/<img>/Images/<type>?maxHeight=H&maxWidth=W`.
* **Response:** `Content-Type: image/jpeg` body bytes. Cached as `data/cache/<key>.jpg` for 7 days.
  Missing parameters, unknown source or upstream failure -> a placeholder JPEG (HTTP 200).
* Image sizes used by Organizr: list `300x200` and now-playing `675x1200` (height x width), each
  multiplied by config `cacheImageSize` (default 2).

---

## GET /api/v2/homepage/speedtest/data

* **Gate:** enabled `homepageSpeedtestEnabled`; auth `homepageSpeedtestAuth`; not_empty `speedtestURL`.
* **Upstream:** Speedtest-Tracker (the henrywhitaker3 project; newer forks that keep the legacy
  endpoint should also work – unverified) `GET {speedtestURL}/api/speedtest/latest`.
* **200**; `data`:

| Key | Content |
|---|---|
| `data.current` | The upstream response's `data` object as-is (fields such as `download`, `upload`, `ping`, `created_at` – depends on the Tracker version). |
| `data.average`, `data.maximum`, `data.minimum` | Copied from upstream top-level `average`, `max`/`maximum`, `minimum` when present. |
| `options.title` | `speedtestHeader`. |
| `options.titleToggle` | `speedtestHeaderToggle`. |

* Upstream non-2xx -> **409** `"SpeedTest connection error"`; transport -> **500**.
* Refresh: client polls every `homepageSpeedtestRefresh` ms (default 1 800 000).

## GET /api/v2/homepage/unifi/data

* **Gate:** enabled `homepageUnifiEnabled`; auth `homepageUnifiAuth`; not_empty `unifiURL`,
  `unifiUsername`, `unifiPassword`.
* **Upstream algorithm** (redirects followed):
  1. `GET {unifiURL}` – if the response has an `X-CSRF-Token` header the controller is **UniFi OS**.
  2. Login: UniFi OS -> `POST {unifiURL}/api/auth/login` (form fields `username`, `password`,
     `remember=true`, `strict=true`, header `x-csrf-token`); classic -> `POST {unifiURL}/api/login`
     (same fields as JSON). Response cookies are kept.
  3. Health: UniFi OS -> `GET {unifiURL}/proxy/network/api/s/default/stat/health` (header
     `x-csrf-token`); classic -> `GET {unifiURL}/api/s/<unifiSiteName>/stat/health`.
* **200**; `data` = `{"content": {"unifi": <controller JSON>}}` where the controller JSON is
  `{"meta": {...}, "data": [subsystem objects (wan, www, wlan, lan, vpn, ...)]}` as returned.
* Errors: if the probe GET in step 1 fails, Organizr records **409** `"Unifi response error - Check URL"`
  but still tries the classic login; when the later steps succeed the status becomes 200 again (the
  stale message text may remain – quirk). Login non-2xx -> **409**
  `"Unifi response error - Check Credentials"`; health non-2xx -> **409** (generic); transport **500**.
* Refresh: the Organizr UI (quirk) polls using `homepageHealthChecksRefresh`, not
  `homepageUnifiRefresh`; HomePort should use `homepageUnifiRefresh` (default 600 000 ms).

## GET /api/v2/homepage/qbittorrent/queue

* **Gate:** enabled `homepageqBittorrentEnabled`; auth `homepageqBittorrentAuth`; not_empty `qBittorrentURL`.
* **Upstream:** login `POST {base}/login` (API v1) or `POST {base}/api/v2/auth/login` (API v2,
  `qBittorrentApiVersion` = `2`) with form fields `username`, `password`; take cookie `SID`; then
  `GET {base}/query/torrents?sort=<order>&reverse=<true|false>` (v1) or
  `GET {base}/api/v2/torrents/info?sort=<order>&reverse=<true|false>` (v2) with `Cookie: SID=...`.
  `<order>` = `qBittorrentSortOrder` (default `eta`), reverse = `qBittorrentReverseSorting`.
* Filtering: `qBittorrentHideSeeding` drops states `uploading`, `stalledUP`, `queuedUP`;
  `qBittorrentHideCompleted` drops `pausedUP`.
* **200**; `data` = `{"content": {"queueItems": [qBittorrent torrent objects as returned], "historyItems": false}}`.
* No `SID` -> **409** `"qBittorrent Connect Function - Error: Could not get session ID"`; transport **500**.
* Refresh: `qBittorrentRefresh` ms (default 60 000). `qBittorrentCombine` merges this list with other
  downloaders into one combined widget (UI only).

---

## Bookmarks

The Bookmarks homepage item has no data route of its own; it renders
`GET /api/v2/plugins/bookmark/page` (see [plugins.md](plugins.md)). Gate: enabled
`homepageBookmarksEnabled`, auth `homepageBookmarksAuth`; refresh `homepageBookmarksRefresh`.
