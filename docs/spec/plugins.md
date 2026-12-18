# Plugins

Seven plugins ship with Organizr. A plugin is enabled by its config key `<PREFIX>-enabled`; its other
keys use the same prefix. Keys ending in `-include` are exposed to the browser via `/launch`
(`plugins.includes`). Plugins are listed by `GET /api/v2/plugins` (see [api/plugins.md](api/plugins.md)).
Third-party/marketplace plugins (installed into `data/plugins/`) are out of scope.

| Plugin (key) | Prefix | Purpose | Routes | Tables / cron | Tier |
|---|---|---|---|---|---|
| **Bookmark** | `BOOKMARK` | Link collections grouped in categories, shown as a page/tab and as a homepage item | 17 under `/plugins/bookmark/...` | `BOOKMARK-tabs`, `BOOKMARK-categories` | **MVP** |
| **SpeedTest** | `SPEEDTEST` | Browser-to-server speed test (download/upload/ping/jitter) from the user menu | `/plugins/speedtest/settings` + static test files | – | **MVP** |
| Chat | `CHAT` | Real-time chat between portal users via Pusher Channels | `/plugins/chat/settings`, `GET/POST /plugins/chat/message` | `chatroom` | Later |
| HealthChecks | `HEALTHCHECKS` | Pings healthchecks.io (or self-hosted) for each enabled service URL; optional cron | `/plugins/healthchecks/settings`, `/plugins/healthchecks/run` | cron `HEALTHCHECKS-cron-run-*` | Later |
| Invites | `INVITES` | Invite codes that share Plex libraries / create Emby, Komga, Nextcloud accounts | `/plugins/invites[...]` (6) | `invites` | Later |
| PHP Mailer | `PHPMAILER` | SMTP email: password reset, welcome, new-device notice, invites, admin mail-out | `/plugins/php-mailer/...` (4) | – | Later |
| ShuckStop | `SHUCKSTOP` | Watches retailer deals on shuckable external drives and emails users | `/plugins/shuck-stop/settings`, `/run` | cron `SHUCKSTOP-cron-run-*` | Later |

## Bookmark (MVP)

* **Setup:** enabling `BOOKMARK-enabled` makes the routes active; the first call creates the tables.
  The admin UI then calls `setup/tab` (ensures an Organizr tab `Bookmarks` of type 0 pointing to
  `api/v2/plugins/bookmark/page`) and `setup/category` (ensures a default `Unsorted` bookmark category).
* **Admin editing:** bookmark and bookmark-category CRUD + reorder, same rules as Organizr tabs and
  categories, plus mandatory `background_color` / `text_color` (`#RGB`/`#RRGGBB`). Names unique,
  max 50 chars. Exactly one default bookmark category is maintained automatically.
* **Visibility:** a bookmark shows to callers whose group id <= its `group_id` and only if `enabled`.
  The page is reachable through the Bookmarks tab (subject to tab visibility) and through the
  Bookmarks homepage item.
* **Contracts:** [api/plugins.md](api/plugins.md#bookmarks-plugin).

## SpeedTest

A LibreSpeed-style test running in the browser against the portal server itself (measures the
user's link to the portal, not the internet).

* **Settings:** `SPEEDTEST-enabled` (bool, default false), `SPEEDTEST-Auth-include` (group-id
  threshold, default `1`), `SPEEDTEST-option2-include` (unused). Settings form:
  `GET /api/v2/plugins/speedtest/settings`; saving via `PUT /api/v2/config`.
* **Who sees it:** when enabled, users with group id <= `SPEEDTEST-Auth-include` get a "test server
  speed" entry in the user menu that opens a dialog with Start/Stop, live download and upload gauges
  (Mbit/s), ping and jitter (ms), progress bar and the detected client IP. Organizr enforces the
  threshold **only in the browser**; the test endpoints themselves are unauthenticated. HomePort
  SHOULD require a signed-in user meeting the threshold for the endpoints too (divergence).
* **Protocol** (what HomePort must serve; paths are HomePort's choice but keep the behaviour):

| Phase | Request | Server behaviour |
|---|---|---|
| IP | `GET getIP?isp&distance=km` (optional params) | Plain-text client IP (header precedence `Client-IP`, `X-Real-IP`, first `X-Forwarded-For`, peer; `::ffff:` prefix stripped; localhost noted). With `isp`: append ISP + country (and rough distance) from an IP-info lookup – Later/optional. |
| Ping/jitter | repeated `GET empty` | Immediate empty 200, `Cache-Control: no-store, no-cache, must-revalidate, max-age=0`, `Pragma: no-cache`, keep-alive. Client measures RTT; jitter = mean absolute difference between successive pings. |
| Download | several parallel `GET garbage?ckSize=N` (N chunks, default 4, capped at 100; LibreSpeed clients typically ask for 100 – unverified for the bundled worker) | Stream N × 1 MiB of incompressible random bytes, `Content-Type: application/octet-stream`, attachment disposition, no caching, **no compression/buffering**. Client counts bytes over a fixed window (LibreSpeed default ~15 s, unverified). |
| Upload | several parallel `POST empty` with large random bodies | Read and discard the body, empty 200 (no-cache). Client counts bytes sent over ~15 s. |
| Telemetry | `POST telemetry` | Optional result storage – Later. |

  Client worker reports `status;dl;ul;ping;ip;jitter;dlProgress;ulProgress;pingProgress` every
  ~200 ms; status 1 = download, 2 = ping, 3 = upload, 4 = done, 5 = aborted. Result values: download/
  upload Mbit/s, ping/jitter ms. HomePort may use an open-source LibreSpeed client (check its licence)
  or its own implementation; Organizr's bundled worker/UI must not be copied.
* **Relation to the Speedtest homepage item:** unrelated. The homepage item shows results of an
  external Speedtest-Tracker; the plugin is an on-demand browser test.

## Chat (Later)

Settings: `CHAT-enabled`, `CHAT-Auth-include` (threshold), Pusher `CHAT-authKey-include`,
`CHAT-appID-include`, `CHAT-cluster-include`, `CHAT-secret`, `CHAT-useSSL`, `CHAT-messageLoadLimit`
(200), `CHAT-userRefreshTimeout` (60 000), sound keys. `POST /plugins/chat/message` (`message` field)
stores a row (username, Gravatar, uid, date, IP, text) and triggers a Pusher event; `GET` returns the
last `messageLoadLimit` messages.

## HealthChecks (Later)

Settings: `HEALTHCHECKS-enabled`, `HEALTHCHECKS-PingURL` (default hc-ping.com), `HEALTHCHECKS-all-items`
(JSON list of `{name, url, uuid, internal/external URL, enabled}`), `HEALTHCHECKS-401-enabled`,
`HEALTHCHECKS-403-enabled` (treat 401/403 as up), `HEALTHCHECKS-Auth-include`,
`HEALTHCHECKS-cron-run-enabled`, `HEALTHCHECKS-cron-run-schedule` (`*/5 * * * *`). A run requests each
service URL and pings (exact success/fail URL scheme unverified) `<PingURL>/<uuid>` (success) or `<PingURL>/<uuid>/fail`.

## Invites (Later)

Settings: `INVITES-enabled`, `INVITES-Auth-include`, `INVITES-type-include` (`plex`/`emby`),
`INVITES-plexLibraries`, `INVITES-add-plex-home`, label keys, `INVITES-EmbyTemplate`,
`INVITES-maximum-invites`, `INVITES-allow-delete-include`, Komga and Nextcloud provisioning keys.
Codes (short random strings, exact length unverified) are stored in `invites`; redeeming (`POST /plugins/invites/{code}` as a guest)
shares the Plex server with the given Plex username/email (or creates an Emby user from a template),
optionally creates Komga/Nextcloud accounts, marks the code used. Email via PHP Mailer.

## PHP Mailer (Later)

SMTP settings `PHPMAILER-smtpHost`, `-smtpHostPort`, `-smtpHostAuth`, `-smtpHostUsername`,
`-smtpHostPassword` (enc), `-smtpHostSenderName`, `-smtpHostSenderEmail`, `-smtpHostType`
(`tls`/`ssl`/none), `-verifyCert`, `-domain` (public URL used in emails), template and logo keys,
four custom templates. Template placeholders: `{user}`, `{domain}`, `{password}`, `{inviteCode}`.
Used by: recovery, registration welcome, new-device notice, invites, admin "send email".

## ShuckStop (Later)

Settings: `SHUCKSTOP-enabled`, `SHUCKSTOP-emails`, drive family and capacity toggles
(`SHUCKSTOP-easystore`, `-my-book`, `-elements`, `-8`..`-20` TB), cron keys. Compares a bundled deal list
and emails matching deals.
