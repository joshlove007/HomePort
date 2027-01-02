# API route inventory

All routes are served under the base path **`/api/v2`** (Organizr also answers when it is
installed in a sub-folder; the base path is whatever precedes `api/v2/` in the request URI).
Total routes studied: **264** (core + bundled plugins), of which **74** are tagged **MVP**.
Full contracts for MVP routes are in the per-area files linked in the last column.

The legacy entry point `GET /api/?v1/auth&group=N` is not a route of its own: it answers
with a redirect to `v2/auth?group=N` (see [auth.md](auth.md#legacy-forms)). Any other
request to `/api/` redirects to `/api/v2/`.

## Common conventions (apply to every route unless the contract says otherwise)

### Response envelope

Almost every route answers `Content-Type: application/json;charset=UTF-8` (a few use plain
`application/json`) with this shape:

```json
{
  "response": {
    "result": "success",
    "message": null,
    "data": null
  }
}
```

| Field | Type | Meaning |
|---|---|---|
| `response.result` | string | `success`, `error`, or (only for the 2FA prompt on login) `warning`. |
| `response.message` | string or null | Human readable status; often null on success reads. |
| `response.data` | any or null | Payload. `null` when nothing is returned. |
| `response.exceptions` | object (optional) | Only present when PHP warnings/errors happened **and** the caller is level <= 1. Keys `errors`, `warnings`, `notice`, `other`, each a list of `{error, message, file, line}` (max ~11 per kind). HomePort SHOULD NOT emit this (never leak internals); clients must ignore it. |

* The HTTP status code mirrors the outcome (200 default). The JSON is pretty-printed, slashes
  are not escaped, and double quotes inside string values are emitted as `\u0022`
  (JSON_HEX_QUOT). Any conforming JSON parser handles this; HomePort may emit normal JSON.
* Several "delete" routes set HTTP **204** while still writing the JSON envelope. Behind a normal
  web server the body is dropped. Clients must not depend on a body for 204.
* Some routes answer with HTML or binary instead (noted per route): `/organizr/{page}` (HTML),
  `/homepage/image` (JPEG), `/oidc/.../authorize|callback` (302 or HTML error page),
  `/backup/{filename}` (zip), donate pages (HTML).
* Unknown route: **404** with `result: error`, `message: "Endpoint Not Found or Defined"`, and
  `data: {"endpoint": "<path>", "method": "<METHOD>"}`. Any method on any unmatched path.

### Request bodies

* `POST`: if the `Content-Type` header contains `application/json`, the raw body is parsed as
  JSON. Otherwise the form body (`application/x-www-form-urlencoded` or multipart) is used.
* `PUT`, `DELETE`, `PATCH`: only a JSON body (`Content-Type: application/json`) is read; any other
  content type means "no data".
* HomePort also reads JSON sent without that content type, on all of them: when the body starts with `{` or `[`. JSON that can't
  be read is refused (`400`), and so is a form that can't be read. Making an invite also refuses a body in the wrong form.
  Everywhere else unknown fields are ignored, as [below](#common-error-payloads-used-by-many-write-routes). An empty body, `{}` and `[]` mean "no data".
* `GET`: query string only.
* The Organizr web UI sends POST as form-encoded and PUT as JSON, always adding a `formKey`
  field/header (see below).

### Identity and authorization (how a caller is resolved)

1. **API key**: request header `Token: <key>` (header name case-insensitive) or query parameter
   `?apikey=<key>`. If the value is exactly 20 characters and equals config `organizrAPI`, the
   caller is treated as level **0** (Admin) and, if no session cookie is present, as the synthetic
   user `Organizr API` (groupID 0, not logged in).
2. **Session cookie** `organizr_token_<uuid>` (see [../auth-and-sso.md](../auth-and-sso.md)). If it
   holds a valid, non-revoked token, the caller is that user with that user's **current** DB group.
   An invalid/revoked token is ignored and the response deletes the cookie.
3. Otherwise the caller is **Guest** (group id 999).

The API key wins for authorization level even if a cookie is present. There is no
`Authorization: Bearer` support; the `Token` header carrying a JWT does **not** authenticate (the
UI sends it, but only the 20-char API key form is honoured).

**Level check.** A route requiring level *N* passes when `caller_group_id <= N`. Failure:
**401**, `result: error`, `message: "Not Authorized"`, `data: null`.

| Min auth value in table | Meaning |
|---|---|
| `none` | No check at all. |
| `0` | Admin only. |
| `1` | Admin or Co-Admin (group id <= 1) or API key. |
| `998` | Any signed-in user (everything except Guest 999). |
| `999` | Anyone, including Guest. |
| `item` | Homepage item gate: the item's enable key(s) must be true (**409** `"<key> module is not enabled"`), the caller must meet the item's auth-level key(s) (**401** `"User not approved to view this homepage item"`), required connection keys must be non-empty (**422** `"<key> was not supplied"`). See [../homepage.md](../homepage.md). |
| `cfg X` | Level taken from config key X at request time. |
| `cookie/API key` | Forward-auth semantics, see [auth.md](auth.md). |

**FK column (form key / CSRF).** For routes marked `FK`, a **POST** must carry either the API key
(as above) or a valid form key in the body field `formKey` or the header `formKey`. The form key is
any bcrypt hash whose plaintext is characters 3..12 (zero-based offset 2, length 10) of config
`organizrHash`; the UI receives one when the main page loads. Missing/invalid: **401**,
`message: "Not authorized for current Route: /api/v2/<path>"`. The check is skipped for these
paths: `/api/v2/upgrade`, `/update`, `/force`, `/auth`, `/wizard`, `/login`, `/wizard/path`,
`/login/api`, `/plex/register`, `/oidc/providers`. Non-POST methods are never form-key checked.
HomePort may implement any CSRF scheme for its own UI but MUST accept the API key in place of it.

### Common error payloads used by many write routes

| Status | `message` pattern | When |
|---|---|---|
| 422 | `no data was sent` / `<field> was not supplied` / `id was not set` | Missing body or required field. |
| 404 | `id not found` / `No tab info found` / `User was not found` | Unknown id. |
| 409 | `<Thing> name: X is already taken` | Uniqueness clash (case-insensitive `LIKE`). |
| 409 | `String is over limit of: N` | Length limits (names 50, emails 50, passwords 200). |
| 500 | various | Upstream/DB failure. |

Unknown body fields on create/update are silently dropped (only real table columns are kept).

## Inventory

Legend: **Tier** MVP = must be implemented with a compatible contract; Later = may be omitted or
stubbed (respond 404 envelope or 501) in the first release. Path syntax: `{name}` = path parameter
(one segment unless shown as `{route:.*}`), `[...]` = optional part (nested brackets allowed).
Sections are named after the area (core route group or `plugin:<name>`).


### 2fa

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/2fa` | 998 |  | Later | Verify a TOTP code against a secret. |
| PUT | `/api/v2/2fa` | 998 |  | Later | Save 2FA secret for current user. |
| POST | `/api/v2/2fa/{type}` | 998 |  | Later | Create a new 2FA secret + QR URL (type `google`). |
| DELETE | `/api/v2/2fa` | 998 |  | Later | Remove 2FA from current user. |

### backup

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/backup` | 1 |  | Later | List backups. |
| POST | `/api/v2/backup` | 1 |  | Later | Create backup zip. |
| GET | `/api/v2/backup/{filename}` | 1 |  | Differs | Always 403 in HomePort, on purpose: an Admin downloads backups on *Backup & restore*. |
| DELETE | `/api/v2/backup/{filename}` | 1 |  | Later | Delete backup. |

### categories

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/categories` | 1 |  | MVP | Same payload as `GET /tabs` (tabs + categories + groups). ([contract](tabs.md)) |
| POST | `/api/v2/categories` | 1 | FK | MVP | Create category. ([contract](tabs.md)) |
| PUT | `/api/v2/categories` | 1 |  | MVP | Bulk reorder categories. ([contract](tabs.md)) |
| PUT | `/api/v2/categories/{id}` | 1 |  | MVP | Update category. ([contract](tabs.md)) |
| DELETE | `/api/v2/categories/{id}` | 1 |  | MVP | Delete category. ([contract](tabs.md)) |

### certificate

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/certificate/custom` | 1 |  | Later | Upload a custom CA certificate. |

### config

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/config[/{item}[/{term}]]` | 1 |  | MVP | Read whole config, one key, or `search/{term}`. ([contract](settings.md)) |
| PUT | `/api/v2/config` | 1 |  | MVP | Update config keys (password-like keys auto-encrypted). ([contract](settings.md)) |

### connectionTester

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/test/ldap` | 1 |  | MVP | Test LDAP bind with saved settings. ([contract](settings.md)) |
| POST | `/api/v2/test/ldap/login` | 1 |  | MVP | Test an LDAP user login (`username`, `password`). ([contract](settings.md)) |
| POST | `/api/v2/test/iframe` | 1 |  | Later | Check whether a URL allows framing (X-Frame-Options). |
| POST | `/api/v2/test/path` | none (disabled once installed) |  | Later | Wizard: check/create a writable path. |
| POST | `/api/v2/test/plex` | 1 |  | MVP | Test saved Plex URL/token. ([contract](settings.md)) |
| POST | `/api/v2/test/emby` | 1 |  | Later | Test saved emby connection settings. |
| POST | `/api/v2/test/embyLiveTVTracker` | 1 |  | Later | Test saved embyLiveTVTracker connection settings. |
| POST | `/api/v2/test/jellyfin` | 1 |  | Later | Test saved jellyfin connection settings. |
| POST | `/api/v2/test/sabnzbd` | 1 |  | Later | Test saved sabnzbd connection settings. |
| POST | `/api/v2/test/pihole` | 1 |  | Later | Test saved pihole connection settings. |
| POST | `/api/v2/test/adguard` | 1 |  | Later | Test saved adguard connection settings. |
| POST | `/api/v2/test/rtorrent` | 1 |  | Later | Test saved rtorrent connection settings. |
| POST | `/api/v2/test/sonarr` | 1 |  | Later | Test saved sonarr connection settings. |
| POST | `/api/v2/test/radarr` | 1 |  | Later | Test saved radarr connection settings. |
| POST | `/api/v2/test/lidarr` | 1 |  | Later | Test saved lidarr connection settings. |
| POST | `/api/v2/test/sickrage` | 1 |  | Later | Test saved sickrage connection settings. |
| POST | `/api/v2/test/ombi` | 1 |  | Later | Test saved ombi connection settings. |
| POST | `/api/v2/test/overseerr` | 1 |  | Later | Test saved overseerr connection settings. |
| POST | `/api/v2/test/nzbget` | 1 |  | Later | Test saved nzbget connection settings. |
| POST | `/api/v2/test/utorrent` | 1 |  | Later | Test saved utorrent connection settings. |
| POST | `/api/v2/test/deluge` | 1 |  | Later | Test saved deluge connection settings. |
| POST | `/api/v2/test/jdownloader` | 1 |  | Later | Test saved jdownloader connection settings. |
| POST | `/api/v2/test/transmission` | 1 |  | Later | Test saved transmission connection settings. |
| POST | `/api/v2/test/qbittorrent` | 1 |  | MVP | Test saved qBittorrent login + list. ([contract](settings.md)) |
| POST | `/api/v2/test/unifi` | 1 |  | MVP | Test saved UniFi controller login + health call. ([contract](settings.md)) |
| POST | `/api/v2/test/unifi/site` | 1 |  | MVP | List UniFi sites (classic controller only). ([contract](settings.md)) |
| POST | `/api/v2/test/tautulli` | 1 |  | Later | Test saved tautulli connection settings. |
| POST | `/api/v2/test/cron` | 1 |  | Later | Validate a cron expression. |
| GET | `/api/v2/test/cron` | 1 |  | Later | Check cron runner heartbeat file. |
| POST | `/api/v2/test/folder` | 1 |  | Later | Check a folder is writable. |
| POST | `/api/v2/test/database` | 1 |  | Later | Test DB connection (wizard/migration). |
| POST | `/api/v2/test/jackett` | 1 |  | Later | Test saved jackett connection settings. |
| POST | `/api/v2/test/prowlarr` | 1 |  | Later | Test saved prowlarr connection settings. |
| POST | `/api/v2/test/slack-logs` | 1 |  | Later | Send a test log line to Slack. |
| POST | `/api/v2/test/jellystat` | 1 |  | Later | Test saved jellystat connection settings. |

### database

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/database/journal` | 1 |  | Later | Get SQLite journal mode. |
| PUT | `/api/v2/database/journal/{option}` | 1 |  | Later | Set SQLite journal mode (WAL/DELETE). |

### emby

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/emby/register` | none | FK | Later | Create an Emby user from a template user (Emby "join"). |

### groups

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/groups` | 1 |  | MVP | List groups (`?includeUsers` adds users). ([contract](users-groups.md)) |
| GET | `/api/v2/groups/{id}` | 1 |  | MVP | Get group by row id. ([contract](users-groups.md)) |
| POST | `/api/v2/groups` | 1 | FK | MVP | Create group (next group_id auto-assigned). ([contract](users-groups.md)) |
| PUT | `/api/v2/groups/{id}` | 1 |  | MVP | Update group name/image/default. ([contract](users-groups.md)) |
| DELETE | `/api/v2/groups/{id}` | 1 |  | MVP | Delete an empty, non-system group. ([contract](users-groups.md)) |

### help

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/help/smtp` | 1 |  | Later | Fetch SMTP presets from upstream help site. |

### homepage

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/homepage/image` | none |  | MVP | Image proxy/cache for Plex/Emby/Jellyfin artwork (returns JPEG). ([contract](homepage.md)) |
| GET | `/api/v2/homepage/calendar` | item |  | Later | Combined calendar (Sonarr/Radarr/Lidarr/SickRage/CouchPotato/Trakt/iCal). |
| GET | `/api/v2/homepage/plex/streams` | item |  | MVP | Plex now-playing sessions. ([contract](homepage.md)) |
| GET | `/api/v2/homepage/emby/streams` | item |  | Later | Emby now-playing sessions. |
| GET | `/api/v2/homepage/jellyfin/streams` | item |  | Later | Jellyfin now-playing sessions. |
| GET | `/api/v2/homepage/plex/recent` | item |  | MVP | Plex recently added (movies, TV, music). ([contract](homepage.md)) |
| GET | `/api/v2/homepage/emby/recent` | item |  | Later | Emby recently added. |
| GET | `/api/v2/homepage/jellyfin/recent` | item |  | Later | Jellyfin recently added. |
| GET | `/api/v2/homepage/plex/playlists` | item |  | MVP | Plex video playlists with items. ([contract](homepage.md)) |
| POST | `/api/v2/homepage/plex/metadata` | item |  | MVP | Plex item metadata by `key` (ratingKey). ([contract](homepage.md)) |
| POST | `/api/v2/homepage/emby/metadata` | item |  | Later | Emby item metadata. |
| POST | `/api/v2/homepage/jellyfin/metadata` | item |  | Later | Jellyfin item metadata. |
| GET | `/api/v2/homepage/plex/search/{query}` | item |  | Later | Plex library search (media search feature). |
| GET | `/api/v2/homepage/pihole/stats` | item |  | Later | Pi-hole summary stats. |
| GET | `/api/v2/homepage/adguard/stats` | item |  | Later | AdGuard Home stats. |
| GET | `/api/v2/homepage/rtorrent/queue` | item |  | Later | rtorrent download queue. |
| GET | `/api/v2/homepage/sonarr/queue` | item |  | Later | sonarr download queue. |
| GET | `/api/v2/homepage/sonarr/calendar` | item |  | Later | sonarr calendar entries. |
| GET | `/api/v2/homepage/radarr/queue` | item |  | Later | radarr download queue. |
| GET | `/api/v2/homepage/radarr/calendar` | item |  | Later | radarr calendar entries. |
| GET | `/api/v2/homepage/lidarr/calendar` | item |  | Later | lidarr calendar entries. |
| GET | `/api/v2/homepage/couchpotato/calendar` | item |  | Later | couchpotato calendar entries. |
| GET | `/api/v2/homepage/sickrage/calendar` | item |  | Later | sickrage calendar entries. |
| GET | `/api/v2/homepage/ical/calendar` | item |  | Later | ical calendar entries. |
| GET | `/api/v2/homepage/deluge/queue` | item |  | Later | deluge download queue. |
| GET | `/api/v2/homepage/transmission/queue` | item |  | Later | transmission download queue. |
| GET | `/api/v2/homepage/qbittorrent/queue` | item |  | MVP | qBittorrent torrent list. ([contract](homepage.md)) |
| GET | `/api/v2/homepage/utorrent/queue` | item |  | Later | utorrent download queue. |
| GET | `/api/v2/homepage/jdownloader/queue` | item |  | Later | jdownloader download queue. |
| GET | `/api/v2/homepage/nzbget/queue` | item |  | Later | nzbget download queue. |
| GET | `/api/v2/homepage/sabnzbd/queue` | item |  | Later | sabnzbd download queue. |
| POST | `/api/v2/homepage/sabnzbd/queue/resume` | 1 + item |  | Later | Resume SABnzbd queue. |
| POST | `/api/v2/homepage/sabnzbd/queue/pause` | 1 + item |  | Later | Pause SABnzbd queue. |
| GET | `/api/v2/homepage/unifi/data` | item |  | MVP | UniFi site health. ([contract](homepage.md)) |
| GET | `/api/v2/homepage/tautulli/data` | item |  | Later | Tautulli stats (libraries, top lists). |
| GET | `/api/v2/homepage/tautulli/names` | 1 |  | Later | Tautulli friendly user names. |
| GET | `/api/v2/homepage/netdata/data` | item |  | Later | Netdata chart values. |
| GET | `/api/v2/homepage/monitorr/data` | item |  | Later | Monitorr service status. |
| GET | `/api/v2/homepage/kuma/data` | item |  | Later | Uptime Kuma monitor status (Prometheus metrics). |
| GET | `/api/v2/homepage/prompage/data` | item (enabled only) |  | Later | PromPage status page services. |
| GET | `/api/v2/homepage/speedtest/data` | item |  | MVP | Latest result from Speedtest-Tracker. ([contract](homepage.md)) |
| GET | `/api/v2/homepage/octoprint/data` | item |  | Later | OctoPrint job/printer state. |
| GET | `/api/v2/homepage/weather/data` | item |  | Later | Weather / air quality / pollen. |
| POST | `/api/v2/homepage/weather/coordinates` | item |  | Later | Geocode a city name to coordinates. |
| GET | `/api/v2/homepage/healthchecks` | item |  | Later | Healthchecks.io checks. |
| GET | `/api/v2/homepage/healthchecks/{tags}` | item |  | Later | Healthchecks.io checks filtered by tags. |
| GET | `/api/v2/homepage/overseerr/metadata/{type}/{id}` | item |  | Later | Overseerr movie/tv metadata. |
| GET | `/api/v2/homepage/overseerr/requests[/{type}[/{limit}[/{offset}]]]` | item |  | Later | Overseerr request list. |
| POST | `/api/v2/homepage/overseerr/requests/{type}/{id}/available` | item |  | Later | Overseerr request action: available. |
| POST | `/api/v2/homepage/overseerr/requests/{type}/{id}/unavailable` | item |  | Later | Overseerr request action: unavailable. |
| POST | `/api/v2/homepage/overseerr/requests/{type}/{id}/pending` | item |  | Later | Overseerr request action: pending. |
| POST | `/api/v2/homepage/overseerr/requests/{type}/{id}/approve` | item |  | Later | Overseerr request action: approve. |
| PUT | `/api/v2/homepage/overseerr/requests/{type}/{id}/deny` | item |  | Later | Overseerr request action: deny. |
| DELETE | `/api/v2/homepage/overseerr/requests/{type}/{id}` | item |  | Later | Delete Overseerr request. |
| POST | `/api/v2/homepage/overseerr/requests/{type}/{id}[/{seasons}]` | item |  | Later | Create Overseerr request. |
| GET | `/api/v2/homepage/ombi/requests[/{type}[/{limit}[/{offset}]]]` | item |  | Later | Ombi request list. |
| POST | `/api/v2/homepage/ombi/requests/{type}/{id}` | item |  | Later | Create Ombi request. |
| POST | `/api/v2/homepage/ombi/requests/{type}/{id}/available` | item |  | Later | Ombi request action: available. |
| POST | `/api/v2/homepage/ombi/requests/{type}/{id}/unavailable` | item |  | Later | Ombi request action: unavailable. |
| POST | `/api/v2/homepage/ombi/requests/{type}/{id}/approve` | item |  | Later | Ombi request action: approve. |
| PUT | `/api/v2/homepage/ombi/requests/{type}/{id}/deny` | item |  | Later | Ombi request action: deny. |
| DELETE | `/api/v2/homepage/ombi/requests/{type}/{id}` | item |  | Later | Delete Ombi request. |
| GET | `/api/v2/homepage/youtube/{query}` | none |  | Later | YouTube search (trailers). |
| POST | `/api/v2/homepage/scrape` | none |  | Later | Fetch an external URL server-side (internal URLs refused). |
| GET | `/api/v2/homepage/jackett/{query}` | item |  | Later | Search Jackett indexers. |
| POST | `/api/v2/homepage/jackett/download/` | item |  | Later | Send a Jackett result to blackhole. |
| GET | `/api/v2/homepage/prowlarr/{query}` | item |  | Later | Search Prowlarr indexers. |
| POST | `/api/v2/homepage/prowlarr/download/` | item |  | Later | Send a Prowlarr result to blackhole. |
| GET | `/api/v2/homepage/trakt/calendar` | item |  | Later | Trakt calendar. |
| GET | `/api/v2/homepage/donate/success` | none |  | Later | Stripe checkout success page (HTML). |
| GET | `/api/v2/homepage/donate/cancel` | none |  | Later | Stripe checkout cancel page (HTML). |
| GET | `/api/v2/homepage/donate/error` | none |  | Later | Stripe checkout error page (HTML). |
| GET | `/api/v2/homepage/donate` | item |  | Later | Donation history (Stripe charges). |
| GET | `/api/v2/homepage/donate/[{amount}]` | item |  | Later | Create Stripe checkout session. |
| POST | `/api/v2/homepage/donate` | item |  | Later | Create Stripe checkout session. |
| GET | `/api/v2/homepage/embyLiveTVTracker/stats` | item |  | Later | Emby Live TV stats. |
| GET | `/api/v2/homepage/embyLiveTVTracker/activity` | item |  | Later | Emby Live TV recordings/timers. |
| GET | `/api/v2/homepage/jellystat` | item |  | Later | JellyStat statistics. |
| POST | `/api/v2/homepage/jellystat/metadata` | item |  | Later | JellyStat item metadata. |

### icon

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/icon` | 1 |  | Later | Icon font catalogue for the icon picker. |

### image

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/image` | 1 |  | Later | List tab images (built-in + uploaded). |
| GET | `/api/v2/image/select` | 1 |  | Later | Paged/searchable image list for pickers. |
| DELETE | `/api/v2/image/{image}` | 1 |  | Later | Delete an uploaded image from `data/userTabs`. |
| POST | `/api/v2/image` | 1 |  | Later | Upload an image (multipart `file`) to `data/userTabs`. |

### ip

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/ip/{ip}` | 1 |  | Later | Geo/IP lookup via a third-party service. |

### log

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/log[/{number}[/{trace_id}]]` | 1 |  | Later | Read log file / trace. |
| DELETE | `/api/v2/log[/{number}]` | 1 |  | Later | Purge log file(s). |

### login

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/login` | none |  | MVP | Sign in (password, auth proxy, Plex OAuth, local bypass); sets session cookie. ([contract](auth.md)) |

### logout

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/logout` | none |  | MVP | Sign out; revokes token, clears session and SSO cookies. ([contract](auth.md)) |

### news

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/news` | 1 |  | Later | List ignored news ids. |
| POST | `/api/v2/news/{id}` | 1 | FK | Later | Ignore a news item. |

### oauth

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/oauth/trakt` | 1 |  | Later | Trakt OAuth callback/handler. |

### oidc

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/oidc/providers` | none |  | MVP | List enabled OIDC providers (id -> display name). ([contract](auth.md)) |
| GET | `/api/v2/oidc/{provider}/authorize` | none |  | MVP | Start OIDC authorization-code + PKCE flow (302 to IdP). ([contract](auth.md)) |
| GET | `/api/v2/oidc/{provider}/callback` | none |  | MVP | OIDC redirect URI: exchange code, link/create user, set session, 302 home. ([contract](auth.md)) |
| GET | `/api/v2/oidc/{provider}/test` | 1 |  | MVP | Test discovery document for a provider. ([contract](settings.md)) |

### organizr

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/organizr/{page}[/{var1}[/{var2}]]` | none / page-specific |  | Later | Internal page served as `text/html`. |

### pages

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/page/{page}` | none / page-specific |  | Later | HTML fragment for an internal page (homepage, settings...). |
| GET | `/api/v2/page` | none |  | Later | List internal page names. |

### ping

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/ping` | none |  | MVP | Liveness: returns data `pong`. ([contract](misc.md)) |
| POST | `/api/v2/ping` | cfg `pingAuth` |  | Later | Ping hosts in `list` (string or array); returns latency ms. |
| GET | `/api/v2/ping/{ping}` | cfg `pingAuth` |  | Later | Ping one host. |

### plex

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/plex/register` | none |  | Later | Create a new plex.tv account (Plex "join"). |
| GET | `/api/v2/plex/servers` | 1 |  | Later | List the admin's Plex servers (machine ids) via plex.tv. |

### plugins

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins` | none |  | MVP | All installed plugins with enabled flag. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/disabled` | none |  | MVP | Disabled plugins. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/enabled` | none |  | MVP | Enabled plugins. ([contract](plugins.md)) |
| POST | `/api/v2/plugins/manage/{plugin}` | 1 |  | Later | Install plugin from marketplace. |
| DELETE | `/api/v2/plugins/manage/{plugin}` | 1 |  | Later | Remove plugin. |
| GET | `/api/v2/plugins/marketplace` | 1 |  | Later | Plugin marketplace listing. |

### root

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2` | none |  | MVP | Redirect (302) to `/api/v2/status`. ([contract](misc.md)) |
| GET | `/api/v2/` | none |  | MVP | Redirect (302) to `/api/v2/status`. ([contract](misc.md)) |
| GET | `/api/v2/status[/]` | none |  | MVP | Install/runtime status (PHP version, writable, next setup step). ([contract](misc.md)) |
| ANY | `/api/v2/auth-[{group}[/]]` | cookie/API key |  | MVP | Forward-auth check, legacy form (`auth-<group>`; also reached via `?group=`). ([contract](auth.md)) |
| ANY | `/api/v2/auth[/[{group}[/{type}[/{ips}]]]]` | cookie/API key |  | MVP | Forward-auth check for reverse proxies (nginx `auth_request`, Traefik). ([contract](auth.md)) |
| ANY | `/api/v2/organizr-auth[/[{group}[/{type}[/{ips}]]]]` | cookie/API key |  | MVP | Alias of `/auth/...`. ([contract](auth.md)) |
| GET | `/api/v2/launch[/]` | none (result depends on session) |  | MVP | Front-end bootstrap: user, visible tabs/categories, settings, SSO values. ([contract](misc.md)) |

### rox

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/rox` | none |  | Later | Easter egg. |

### settings

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/settings/appearance` | 1 |  | Later | Appearance settings form definition. |
| GET | `/api/v2/settings/plugin` | 1 |  | Later | Plugin list for settings. |
| GET | `/api/v2/settings/theme` | 1 |  | Later | Theme settings. |
| GET | `/api/v2/settings/main` | 1 |  | Later | Main settings form definition. |
| GET | `/api/v2/settings/sso` | 1 |  | Later | SSO + OIDC settings form definition. |
| GET | `/api/v2/settings/homepage` | 1 |  | Later | List of homepage items. |
| GET | `/api/v2/settings/homepage/{item}` | 1 |  | Later | Settings form for one homepage item. |
| GET | `/api/v2/settings/homepage/{item}/debug` | 1 |  | Later | Redacted settings dump for one homepage item. |

### socks

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| ANY | `/api/v2/multiple/socks/{app}/{instance}/{route:.*}` | cfg `<app>SocksAuth` |  | Later | Authenticated API proxy ("socks") to a multi-instance app. |
| ANY | `/api/v2/socks/{app}/{route:.*}` | cfg `<app>SocksAuth` |  | Later | Authenticated API proxy ("socks") to an app (sonarr, radarr, ...). |

### sponsors

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/sponsors/opencollective` | none |  | Later | Upstream sponsor list. |
| GET | `/api/v2/sponsors/github` | none |  | Later | Upstream sponsor list. |
| GET | `/api/v2/sponsors/all` | none |  | Later | Upstream sponsor list. |

### sso

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/sso/jellyfin/plugin` | 1 |  | MVP | Fork: check whether the Organizr SSO Jellyfin plugin is installed. ([contract](settings.md)) |
| POST | `/api/v2/sso/jellyfin/plugin` | 1 |  | MVP | Fork: add repo, install the Jellyfin SSO plugin, restart Jellyfin. ([contract](settings.md)) |

### tabs

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/tabs` | 1 |  | MVP | All tabs + categories + groups (editor view). ([contract](tabs.md)) |
| GET | `/api/v2/tabs/{id}` | 1 |  | MVP | One tab, if caller may see it. ([contract](tabs.md)) |
| POST | `/api/v2/tabs` | 1 | FK | MVP | Create tab. ([contract](tabs.md)) |
| PUT | `/api/v2/tabs` | 1 |  | MVP | Bulk reorder tabs. ([contract](tabs.md)) |
| PUT | `/api/v2/tabs/{id}` | 1 |  | MVP | Update tab fields. ([contract](tabs.md)) |
| DELETE | `/api/v2/tabs/{id}` | 1 |  | MVP | Delete tab. ([contract](tabs.md)) |

### themes

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/themes/manage/{theme}` | 1 |  | Later | Install theme. |
| DELETE | `/api/v2/themes/manage/{theme}` | 1 |  | Later | Remove theme. |
| GET | `/api/v2/themes/marketplace` | 1 |  | Later | Theme marketplace listing. |
| GET | `/api/v2/themes` | 1 |  | Later | Installed themes. |

### token

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/token/me` | none |  | MVP | Return the resolved current user object. ([contract](auth.md)) |
| POST | `/api/v2/token/validate` | 999 |  | MVP | Validate a token passed as `Token` request field. ([contract](auth.md)) |
| DELETE | `/api/v2/token/{id}` | 998 |  | MVP | Revoke one of the caller's own sessions by token row id. ([contract](auth.md)) |

### update

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/update` | 1 |  | Later | Start self-update (install-type aware). |
| GET | `/api/v2/update/download/{branch}` | 1 |  | Later | Manual update step: download. |
| GET | `/api/v2/update/unzip/{branch}` | 1 |  | Later | Manual update step: unzip. |
| GET | `/api/v2/update/move/{branch}` | 1 |  | Later | Manual update step: move files. |
| GET | `/api/v2/update/cleanup/{branch}` | 1 |  | Later | Manual update step: cleanup. |
| GET | `/api/v2/update/docker` | 1 |  | Later | Docker in-place update. |
| GET | `/api/v2/update/windows` | 1 |  | Later | Windows update script. |
| GET | `/api/v2/update/linux` | 1 |  | Later | Linux update script. |
| GET | `/api/v2/update/migrate/{version}` | 1 |  | Later | Run a version migration. |
| GET | `/api/v2/update/reset/{feature}` | 1 |  | Later | Reset an update feature flag. |

### users

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/users` | 1 |  | MVP | List all users (`?includeGroups` adds groups). ([contract](users-groups.md)) |
| POST | `/api/v2/users` | 1 |  | MVP | Create user. ([contract](users-groups.md)) |
| GET | `/api/v2/users/{id}` | 1 |  | MVP | Get one user row. ([contract](users-groups.md)) |
| PUT | `/api/v2/users/{id}` | 998 (+1 for others) |  | MVP | Update user (self allowed for limited fields; admins for any). ([contract](users-groups.md)) |
| DELETE | `/api/v2/users/{id}` | 1 |  | MVP | Delete user and revoke their tokens. ([contract](users-groups.md)) |
| POST | `/api/v2/users/lock` | 998 |  | Later | Lock current user (lock screen). |
| POST | `/api/v2/users/unlock` | 998 |  | Later | Unlock current user with password. |
| POST | `/api/v2/users/lock/{id}` | 1 |  | Later | Lock a user. |
| POST | `/api/v2/users/unlock/{id}` | 1 |  | Later | Unlock a user. |
| POST | `/api/v2/users/import/{type}` | 1 |  | Later | Import users from `plex`, `jellyfin` or `emby`. |
| POST | `/api/v2/users/register` | none |  | Later | Self-registration with the registration password. |
| POST | `/api/v2/users/recover` | none |  | Later | Password reset by email (needs PHP Mailer plugin). |

### wizard

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| POST | `/api/v2/wizard` | none (disabled once installed) |  | Later | First-run setup: write config, create DB, first admin. |

### plugin:bookmark

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/bookmark/settings` | 1 |  | Later | Bookmark plugin settings panel (Organizr UI HTML). |
| GET | `/api/v2/plugins/bookmark/page` | see plugins.md |  | MVP | Rendered bookmark page / homepage block (HTML string in `data`). ([contract](plugins.md)) |
| GET | `/api/v2/plugins/bookmark/setup/tab` | 1 |  | MVP | Ensure an Organizr tab pointing at the bookmark page exists. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/bookmark/setup/category` | 1 |  | MVP | Ensure a default bookmark category exists. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/bookmark/settings_tab_editor_bookmark_tabs` | 1 |  | Later | Editor HTML for bookmarks (Organizr UI). |
| GET | `/api/v2/plugins/bookmark/settings_tab_editor_bookmark_categories` | 1 |  | Later | Editor HTML for bookmark categories (Organizr UI). |
| GET | `/api/v2/plugins/bookmark/tabs` | 1 |  | MVP | All bookmarks + bookmark categories + groups. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/bookmark/tabs/{id}` | bookmark group_id |  | MVP | One bookmark if caller may see it. ([contract](plugins.md)) |
| POST | `/api/v2/plugins/bookmark/tabs` | 1 | FK | MVP | Create bookmark. ([contract](plugins.md)) |
| PUT | `/api/v2/plugins/bookmark/tabs` | 1 |  | MVP | Reorder bookmarks. ([contract](plugins.md)) |
| PUT | `/api/v2/plugins/bookmark/tabs/{id}` | 1 |  | MVP | Update bookmark. ([contract](plugins.md)) |
| DELETE | `/api/v2/plugins/bookmark/tabs/{id}` | 1 |  | MVP | Delete bookmark. ([contract](plugins.md)) |
| GET | `/api/v2/plugins/bookmark/categories` | 1 |  | MVP | Same payload as `GET /plugins/bookmark/tabs`. ([contract](plugins.md)) |
| POST | `/api/v2/plugins/bookmark/categories` | 1 | FK | MVP | Create bookmark category. ([contract](plugins.md)) |
| PUT | `/api/v2/plugins/bookmark/categories` | 1 |  | MVP | Reorder bookmark categories. ([contract](plugins.md)) |
| PUT | `/api/v2/plugins/bookmark/categories/{id}` | 1 |  | MVP | Update bookmark category. ([contract](plugins.md)) |
| DELETE | `/api/v2/plugins/bookmark/categories/{id}` | 1 |  | MVP | Delete bookmark category. ([contract](plugins.md)) |

### plugin:chat

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/chat/settings` | 1 |  | Later | Chat plugin settings. |
| GET | `/api/v2/plugins/chat/message` | cfg `CHAT-Auth-include` |  | Later | Load chat history. |
| POST | `/api/v2/plugins/chat/message` | cfg `CHAT-Auth-include` | FK | Later | Post chat message (Pusher broadcast). |

### plugin:healthChecks

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/healthchecks/settings` | 1 |  | Later | HealthChecks plugin settings. |
| GET | `/api/v2/plugins/healthchecks/run` | cfg `HEALTHCHECKS-Auth-include` |  | Later | Run HealthChecks pings now. |

### plugin:invites

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/invites/settings` | 1 |  | Later | Invites plugin settings. |
| GET | `/api/v2/plugins/invites` | cfg `INVITES-Auth-include` |  | Later | List invite codes. |
| POST | `/api/v2/plugins/invites` | cfg `INVITES-Auth-include` | FK | Later | Create invite code (optionally email it). |
| GET | `/api/v2/plugins/invites/{code}` | 999 |  | Later | Verify invite code. |
| POST | `/api/v2/plugins/invites/{code}` | 999 | FK | Later | Redeem invite code (share Plex/Emby, Komga, Nextcloud). |
| DELETE | `/api/v2/plugins/invites/{code}` | cfg `INVITES-Auth-include` |  | Later | Delete invite code. |

### plugin:php-mailer

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/php-mailer/settings` | 1 |  | Later | PHP Mailer settings. |
| GET | `/api/v2/plugins/php-mailer/email/test` | 1 |  | Later | Send test email. |
| POST | `/api/v2/plugins/php-mailer/email/send` | 1 | FK | Later | Admin sends email to users. |
| GET | `/api/v2/plugins/php-mailer/email/list` | 1 |  | Later | List user emails. |

### plugin:shuck-stop

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/shuck-stop/settings` | 1 |  | Later | ShuckStop settings. |
| GET | `/api/v2/plugins/shuck-stop/run` | 1 |  | Later | Run ShuckStop deal check now. |

### plugin:speedTest

| Method | Path | Min auth | FK | Tier | Purpose |
|---|---|---|---|---|---|
| GET | `/api/v2/plugins/speedtest/settings` | 1 |  | MVP | SpeedTest plugin settings (minimum group). ([contract](plugins.md)) |
