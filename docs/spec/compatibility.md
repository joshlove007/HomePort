# Compatibility surface

What HomePort must reproduce so that the things around the current Organizr keep working
unchanged, plus an importer checklist and black-box parity tests.

## A. organizr-gate (nginx `auth_request`)

The owner's nginx "organizr-gate" protects other apps by sub-requesting Organizr's forward-auth endpoint;
LAN bypass is done in nginx (`satisfy any` / `allow` rules), not by the app. HomePort must provide:

1. **Path**: `/api/v2/auth/{group}` (and the aliases `/api/v2/auth`, `/api/v2/auth/{group}/{type}[/{ips}]`,
   `/api/v2/organizr-auth/...`, `/api/v2/auth-{group}`, `?group=N`) on the same host/port the gate
   proxies to. Trailing slash optional.
2. **Any HTTP method** (nginx may forward the original method, including HEAD/POST/PUT); no request
   body needed (gates usually strip it with `proxy_pass_request_body off`).
3. **Identity from the browser cookie** forwarded by nginx: `organizr_token_<uuid>` with the
   **same `<uuid>`** as the Organizr install (import `uuid`), validated as in auth-and-sso.md §3. Sessions
   HomePort issued are always valid here; imported Organizr sessions only if the admin opted in
   (auth-and-sso.md §9 item 8). API key (`Token` header / `apikey`) also accepted.
4. **Status codes**: `200` = allow, `401` = deny (nginx treats any other status as a 500 error, so never
   answer 403/404/302 for a denial unless Traefik mode is on).
5. **Group semantics**: allow iff caller group id <= `{group}` and the user is not locked; non-numeric
   `{group}` = threshold of the first tab whose name contains it; `0` when absent/unmatched.
6. **Response headers on allow**: `X-Organizr-User`, `X-Organizr-Email`, `X-Organizr-Group` (for
   `auth_request_set $x $upstream_http_x_organizr_user;` etc.). HomePort may add
   `X-HomePort-*` duplicates but must keep these names.
7. **Allow/deny IP lists** in the path/query exactly as in api/auth.md (exact-match IPv4/hostnames).
8. **Client IP** taken from `X-Forwarded-For` first element when the gate passes it (affects lists
   and `matchUserIP`).
9. **Latency**: called on every protected request; must not contact upstream services, must be
   cacheable in-process (token lookups), target < 10 ms.
10. **Side effects tolerated by nginx**: Organizr may add `Set-Cookie` (fresh `organizr_user_uuid`,
    deletion of an invalid session cookie) to the sub-request response; nginx discards them. HomePort
    should avoid setting cookies on this route.
11. **The owner's actual gate (read from its config on 2026-12-17)**: only the numeric path form is used, with
    thresholds `0` (12 hosts), `3` (1 host) and `4` (4 hosts). The sub-request is sent with the browser's
    `Cookie` header, `Host: homepage.<domain>`, `X-Real-IP` and `X-Forwarded-For` set to the client
    address, `X-Forwarded-Proto: https`, and no request body. The gate does **not** read any
    `X-Organizr-*` response header. On `401` it redirects the browser to the portal's root URL. LAN
    clients (`192.168.0.0/24`) are allowed by nginx before the sub-request matters (`satisfy any`).

## B. Jellyfin "Organizr SSO" plugin (the owner's repo, GPL-3.0, separate program)

The plugin **calls no Organizr endpoint**. Its only inputs are a cookie and Jellyfin's own web page.
References are to `C:\Repos\jellyfin-plugin-organizr-sso` at commit `49b73d1`.

| Dependency | Where | Requirement for HomePort |
|---|---|---|
| Cookie name `jellyfin_credentials` | `src/Jellyfin.Plugin.OrganizrSso/Web/organizr-sso-bridge.js` line 15, read at line 19-25 | Set a cookie with exactly this name. |
| Cookie visible on the Jellyfin subdomain | README "Requirements"; bridge reads `document.cookie` | `domain=.<parent domain>`, `path=/`, **not HttpOnly**, `Secure; SameSite=None` on HTTPS is fine. |
| Value encoding | bridge line 25 `decodeURIComponent` then `JSON.parse` | Percent-encode the JSON (Organizr uses RFC 3986 encoding). |
| JSON shape | bridge line 55 uses `Servers[0]`; lines 57, 74, 90, 94 use `AccessToken`, `Id`, `UserId`, `ManualAddress` | `{"Servers":[{"ManualAddress": "<public Jellyfin URL>", "Id": "<Jellyfin ServerId>", "UserId": "<Jellyfin user id>", "AccessToken": "<Jellyfin access token>"}]}` – first element is the one used. |
| Sign-out propagation | bridge lines 57-68: when the cookie is missing/has no token, it removes the token it previously handed over (marker key `organizr_sso_token` in Jellyfin's localStorage) | Logout must **delete** `jellyfin_credentials` on the parent domain (and host). |
| New sign-in propagation | bridge line 74: applies a token only if it differs from the marker | Each portal sign-in must produce a **new** Jellyfin access token (Organizr's QC/password flows do). |
| Reload-once | bridge lines 17, 95 (`organizr_sso_reloaded` in sessionStorage) | No portal requirement. |
| Script delivery | `BridgeMiddleware.cs` lines 17, 50, 63-70, 127-134 (serves `/web/organizr-sso-bridge.js`, injects `<script src="organizr-sso-bridge.js">` after `<head>` of `/web/`, `/web/index.html`) | None (Jellyfin-side only). |
| Plugin identity | `Plugin.cs` lines 26, 29: name `Organizr SSO`, GUID `00f007bb-3e0e-4c7b-a3b1-b7f1dd19e0c0` | Used by `GET/POST /api/v2/sso/jellyfin/plugin` (status/install); manifest URL `https://raw.githubusercontent.com/joshlove007/jellyfin-plugin-organizr-sso/manifest/manifest.json`. |

Also produced by Organizr for same-origin setups (not used by the plugin): cookie
`user-<UserId>-<ServerId>` (JSON of the Jellyfin user) and the localStorage copies written by the
portal page. The fork's `js/jellyfin-sso-bridge.js` + `contrib/jellyfin/organizr-sso-entrypoint.sh`
is an equivalent non-plugin bridge with the same cookie contract.

**When the cookie is set** (auth-and-sso.md §7.2): on every portal sign-in when `ssoJellyfin` is on –
password sign-ins via Jellyfin `AuthenticateByName` with the portal username/password; OIDC sign-ins via
Quick Connect approval with the Jellyfin API key for the matched Jellyfin user. Lifetime
`rememberMeDays`.

## C. Cookies and storage other apps (or the gate) read

| Cookie / key | Consumer | Must match |
|---|---|---|
| `organizr_token_<uuid>` | nginx gate (via forward-auth), any app calling `/api/v2/auth` | Name, parent-domain scope, JWT validity of imported sessions. |
| `jellyfin_credentials` | Jellyfin web (plugin/bridge or same-origin portal) | §B. |
| `user-<UserId>-<ServerId>` | Portal page -> localStorage for same-origin Jellyfin | JSON of Jellyfin `User`. |
| `connect.sid` | Overseerr/Seerr on its own subdomain | Exact session value returned by Seerr (URL-decoded, then re-encoded on set), parent domain. Organizr makes it script-readable; HomePort sets it HttpOnly (auth-and-sso.md §9 item 12). |
| `mpt` | Portal page -> localStorage `myPlexAccessToken` (Plex Web same-origin) | Plex token. |
| `Auth`, `tautulli_token_<uuid>`, `petio_jwt`, `komga_token` | Ombi, Tautulli, Petio, Komga (Later) | As in auth-and-sso.md §4.2. |
| localStorage `myPlexAccessToken`, `id_token`, `jellyfin_credentials`, `komga_token`, `user-*` | Apps served under the portal origin | Written by the portal page from `/launch` `sso`; removed when the cookie disappears (stale `user-*` keys removed). |

All of these must be (a) set on the parent domain **and** the portal host, (b) deleted on logout
(see api/auth.md logout list), (c) script-readable except the session cookie (and, in HomePort, `connect.sid`, see auth-and-sso.md §9 item 12).

## D. Importer checklist

1. Locate `config.php` (`data/config/` first, then `api/config/`), parse it **without executing PHP**
   (data-model.md §2). Abort if `organizrHash` or `uuid` missing.
2. Read `dbLocation` + `dbName`; take a **consistent** snapshot of the SQLite file: either use SQLite's
   online backup API against the live file, or stop Organizr, checkpoint, and copy the database while it
   stays stopped. Never copy the main file and its `-wal` separately from a running install (a
   checkpoint between the copies gives an inconsistent snapshot). Open the snapshot read-only.
3. Import `groups` (keep `group_id`), `users` (keep `id`, bcrypt hash, `group_id`, flags), `categories`
   (keep `category_id`), `tabs` (keep ids/order/ranges/types), `BOOKMARK-*`, and unexpired `tokens`
   **only if the admin opts in** (auth-and-sso.md §9 item 8).
4. Decrypt every `enc` secret (data-model.md §3); take `clear` secrets as they are (they are plaintext,
   do not try to decrypt them). Store both classes in HomePort's secret store; report decryption
   failures of `enc` values (likely plaintext that was never encrypted).
5. Copy files: `data/userTabs/*`, `plugins/images/userAvatars/*`; rewrite references to HomePort paths.
   Map bundled icon paths (`plugins/images/tabs/*.png`) to HomePort's own icon set (do not copy
   upstream assets); keep `fontawesome::`/`materialize::` style references if HomePort supports the
   same icon fonts, else map.
6. Map internal tab URLs: `api/v2/page/homepage` -> HomePort homepage, `api/v2/page/settings` -> settings,
   `api/v2/plugins/bookmark/page` -> bookmarks page.
7. Import config for MVP features (settings.md "MVP" rows): auth/LDAP, OIDC (global + Entra), SSO
   (Plex/Jellyfin/Seerr), homepage MVP items + `homepageOrder*`, plugins `BOOKMARK-*`, `SPEEDTEST-*`,
   `rememberMe*`, `sandbox`, `iframeAllow`, `unsortedTabs`, `title`. Preserve all other keys verbatim in
   an "unmapped" bag.
8. Keep `organizrHash` (protected like any secret) for verifying opted-in imported sessions; keep
   `organizrAPI` (scripts and the gate may use it); keep `uuid` (cookie name).
9. Normalise booleans/integers stored as strings.
10. Validate after import: every user's `group_id` exists; every tab's `category_id` exists (else
    Unsorted); exactly one default group and category.
11. Dry-run mode that prints counts and problems without writing.
12. Re-run safety: idempotent (upsert by id) so the import can be repeated right before cut-over.

## E. Black-box parity tests

Run each against real Organizr (fork commit `2853c138`) and HomePort with the same imported data.
"Same" = same status code and same JSON `response.result`; messages may differ unless stated; field
sets compared where listed. Use a test user `alice` (group 4), `bob` (group 1), admin `admin` (0),
and an API key `K`.

| # | Request | Expected (both) |
|---|---|---|
| 1 | `GET /api/v2/ping` | 200, `data` = `"pong"`. |
| 2 | `GET /api/v2/status` | 200, `data.action` = `launch`. |
| 3 | `GET /api/v2/nope` | 404, `data.endpoint`, `data.method`. |
| 4 | `POST /api/v2/login` form `username=alice&password=wrong` | 401. No session cookie. |
| 5 | Same with `loginAttempts=6` | 403 and a `lockout` cookie. |
| 6 | `POST /api/v2/login` JSON `{"username":"ALICE","password":"<ok>"}` | 200; two `Set-Cookie: organizr_token_<uuid>=...` (parent domain + host); expiry ~1 day. |
| 7 | Same with `remember=1` | Expiry ~`rememberMeDays`. |
| 8 | Login with email instead of username | 200. |
| 9 | LDAP user not yet local (both mode) | 200; user now exists with default group, email from `mail`. |
| 10 | LDAP down, previously synced LDAP user (both mode) | 200 via local hash. |
| 11 | JWT from #6: decode payload | `iss`/`aud` `Organizr`, claims `name, group, groupID, email, image, userID`, HS256 verifies with `organizrHash`. |
| 12 | `GET /api/v2/token/me` with cookie | 200; `data.username` alice, `groupID` 4, `loggedin` true. |
| 13 | `GET /api/v2/auth/4` with alice cookie | 200; headers `X-Organizr-User: alice`, `X-Organizr-Group: 4`, `X-Organizr-Email`. |
| 14 | `GET /api/v2/auth/1` with alice cookie | 401. |
| 15 | `HEAD`/`POST /api/v2/auth/1` with bob cookie | 200. |
| 16 | `GET /api/v2/auth/0` with header `Token: K` | 200, `X-Organizr-User: Organizr API`. |
| 17 | `GET /api/v2/auth/999` without cookie | 200, `X-Organizr-User: Guest`, group 999. |
| 18 | `GET /api/v2/auth/0/whitelist/<client ip>` without cookie (XFF = client ip) | 200 `User is whitelisted`, no identity headers. |
| 19 | `GET /api/v2/auth/999/blacklist/<client ip>` | 401. |
| 20 | `GET /api/v2/auth/1/bogus` | 401 `bogus is not a valid type`. |
| 21 | `GET /api/v2/auth/<tab name>` for a tab with group_id 2, bob cookie | 200; alice 401. |
| 22 | `GET /api/v2/auth?group=1` with bob cookie | 200 (legacy form). |
| 23 | Revoked/garbage cookie -> `GET /api/v2/auth/999` | 200 as Guest; response deletes the cookie. |
| 24 | `GET /api/v2/logout` with alice cookie, then #13 with the same cookie | Logout 200 with deletion cookies for the list in api/auth.md; then 401. |
| 25 | `GET /api/v2/launch` as alice | `data.tabs` = exactly the tabs passing the visibility rule; `data.user.groupID` 4; `data.sso` keys present. |
| 26 | `GET /api/v2/launch` as guest | Only group-999 tabs. |
| 27 | `GET /api/v2/tabs` as alice | 401 `Not Authorized`. |
| 28 | `GET /api/v2/tabs` with `Token: K` | 200; keys `tabs`, `categories`, `groups`. |
| 29 | `POST /api/v2/tabs` with `Token: K`, JSON name/url/image | 200 `Tab added`; appears in #28 with defaults (`type` 1, `enabled` 0, order max+1). |
| 30 | `POST /api/v2/tabs` with bob cookie and **no** form key | 401 (FK) – HomePort: 401/403 from its CSRF check. |
| 31 | `POST /api/v2/tabs` duplicate name (different case) | 409. |
| 32 | `PUT /api/v2/tabs/{id}` `{"group_id":1,"group_id_max":2}` | 409 (range). |
| 33 | `PUT /api/v2/tabs` `[{"id":X,"order":5}]` | 200; order changed. |
| 34 | `DELETE /api/v2/tabs/99999` | 404. |
| 35 | `POST /api/v2/categories` + `DELETE` | 200 / 204. |
| 36 | `POST /api/v2/users` (admin) bad email | 409 `Email is not a valid email`. |
| 37 | `PUT /api/v2/users/<alice id>` as alice `{"group_id":0}` | 401. |
| 38 | `PUT /api/v2/users/<admin id>` as bob | 401 `Cannot update admin unless you are admin`. |
| 39 | `DELETE /api/v2/users/<own id>` as admin | 409. |
| 40 | `DELETE /api/v2/groups/<id of group 4 row>` with users in it | 409. |
| 41 | `PUT /api/v2/groups/<row>` `{"group_id":7}` | 409 `Cannot change group_id`. |
| 42 | `GET /api/v2/config/organizrHash` (admin) | 200, `data` = `***Secure***`. |
| 43 | `PUT /api/v2/config` `{"unifiPassword":"x"}` then `GET /api/v2/config/unifiPassword` | Organizr: Base64 ciphertext that decrypts to `x` with the scheme in data-model.md §3. HomePort: masked (documented divergence). |
| 44 | `PUT /api/v2/config` `{}` | 409. |
| 45 | `GET /api/v2/oidc/providers` | `data` has `entra` with display name; `[]` when disabled. |
| 46 | `GET /api/v2/oidc/entra/authorize` | 302 to Entra with `code_challenge_method=S256`, `redirect_uri` ending `/api/v2/oidc/entra/callback`. |
| 47 | Full Entra login (browser) | Ends on portal root signed in; user group = mapped group; `jellyfin_credentials` + `connect.sid` set on parent domain when Jellyfin/Seerr SSO on. |
| 48 | Callback replay (reload callback URL) | Error page mentioning the link was already used. |
| 49 | Jellyfin subdomain after #47 (plugin installed) | Jellyfin web opens signed in as the matched user; after portal logout and Jellyfin reload, signed out. |
| 50 | `GET /api/v2/homepage/plex/streams` as a user above `homepagePlexAuth` | 401 `User not approved to view this homepage item`. |
| 51 | Same with `homepagePlexEnabled=false` | 409 `homepagePlexEnabled module is not enabled`. |
| 52 | `GET /api/v2/homepage/plex/recent` (allowed) | 200; `data.content[]` items have `type`, `title`, `imageURL`, `addedAt` sorted desc. |
| 53 | `GET /api/v2/homepage/speedtest/data` | 200; `data.data.current` equals Tracker's latest `data`. |
| 54 | `GET /api/v2/homepage/unifi/data` | 200; `data.content.unifi.data[]` subsystems. |
| 55 | `GET /api/v2/homepage/qbittorrent/queue` with hide-seeding | No torrents in states `uploading`/`stalledUP`/`queuedUP`. |
| 56 | `GET /api/v2/plugins/bookmark/page` as alice with Bookmarks tab present | 200; only bookmarks with `group_id >= 4`, enabled, grouped by category order. |
| 57 | `POST /api/v2/plugins/bookmark/tabs` with `background_color` `red` | 422 `Tab background color is invalid`. |
| 58 | Bookmark routes with `BOOKMARK-enabled=false` | 200 with `data: null` (no-op). |
| 59 | `GET /api/v2/plugins` as guest | 200; contains `Bookmark`, `SpeedTest` with `enabled` flags. |
| 60 | Speed test: `GET garbage?ckSize=2` | 2 MiB `application/octet-stream`, not compressed. |
| 61 | `GET /api/v2/sso/jellyfin/plugin` (admin) | 200 `data.installed` true/false. |
| 62 | Cookie attributes over HTTPS for #6 | `SameSite=None; Secure; HttpOnly` on session cookie; `jellyfin_credentials` without HttpOnly. |
| 63 | Host `portal.example.co.uk` login | Cookie domain `.example.co.uk`. |
| 64 | Blacklisted client IP, any page | HTML block page (Later feature; skip if not implemented). |

Tests 43, 50-52 (image proxy hardening), 30 and others touching documented divergences must assert
HomePort's documented behaviour, not Organizr's.
