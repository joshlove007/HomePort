# HomePort – Organizr compatibility specification

This folder is the behaviour specification HomePort engineers build from. HomePort is an original,
Apache-2.0 C# homepage portal that is **compatible** with Organizr; it is not a port of Organizr.

## Index

| File | Content |
|---|---|
| [features.md](features.md) | Feature inventory with MVP / Later tags. |
| [auth-and-sso.md](auth-and-sso.md) | Sign-in methods, LDAP "both" mode, session JWT, cookies, forward-auth, OIDC (Entra) flow, SSO into Plex / Jellyfin / Overseerr, avatars. |
| [api/index.md](api/index.md) | Complete route inventory (264 routes), envelope, auth resolution, error conventions. |
| [api/auth.md](api/auth.md) | Contracts: login, logout, forward-auth, token, OIDC. |
| [api/tabs.md](api/tabs.md) | Contracts: tabs, categories, visibility rule. |
| [api/users-groups.md](api/users-groups.md) | Contracts: users, groups, registration/recovery (reference). |
| [api/settings.md](api/settings.md) | Contracts: config read/write, connection tests, Jellyfin plugin install. |
| [api/homepage.md](api/homepage.md) | Contracts: homepage gate, Plex, image proxy, Speedtest, UniFi, qBittorrent. |
| [api/plugins.md](api/plugins.md) | Contracts: plugin list, Bookmarks, SpeedTest. |
| [api/misc.md](api/misc.md) | Contracts: root redirect, status, launch, ping. |
| [settings.md](settings.md) | Every config key (970) with type, default, meaning, tier, secret class. |
| [data-model.md](data-model.md) | DB tables, file locations, `config.php` parsing, secret encryption, password hashes, import scope. |
| [homepage.md](homepage.md) | All 41 homepage modules, ordering, MVP item behaviour. |
| [plugins.md](plugins.md) | The 7 bundled plugins; SpeedTest protocol. |
| [compatibility.md](compatibility.md) | nginx gate, Jellyfin SSO plugin, cookies other apps read, importer checklist, 64 parity tests. |

## Method statement

* **Author:** written by an AI spec-writer (GitHub Copilot) acting as the "dirty-room" side of a light
  clean-room process for the owner (GitHub `joshlove007`), on **2026-12-17**.
* **Sources studied (read-only):**
  * `C:\Repos\organizr` – the owner's fork of causefx/Organizr (GPL-3.0). Studied at fork commit
    **`2853c1385ac6cc0532756faa0af5b47e34636866`** (`origin/v2-master`, 2026-12-16), which contains upstream
    `causefx/Organizr` v2-master **`6b27515ff3bc6f4998ed83aca8c08be0998fd118`** (2026-05-19, product
    version string `2.1.5000`) plus 24 fork commits. Read from a `git archive` snapshot; nothing in the
    repository was modified.
  * `C:\Repos\jellyfin-plugin-organizr-sso` at `49b73d11fd39bf2a17c997df59e492b4e6e1bb48` (the owner's own
    plugin; cited by file/line where useful).
  * No running Organizr instance, NAS, or container was contacted. Public web docs were not needed.
* **Clean-room rules applied:**
  * Only behaviour and interfaces are described: URL paths, methods, field names, JSON shapes (as field
    tables or short examples written for this spec), status codes, cookie/header names and attributes,
    config key names and defaults, table/column names, and data formats needed for import (secret
    encryption parameters, password hash format, JWT layout).
  * No source code, pseudo-code mirroring Organizr functions, copied comments, copied documentation
    prose, UI text, translations, images, icons, CSS or JavaScript. Internal function/class names are
    not used. Long default texts (email templates, slogans) and vendor API keys embedded upstream are
    deliberately not reproduced. Upstream assets (logos, icons, sounds, the speed-test worker) must not
    be reused.
  * Organised by behaviour/feature, not by Organizr's file layout.
  * Where the reading was ambiguous the text says **unverified**; such points are covered by the parity
    tests in compatibility.md.
  * Quirks and security weaknesses found are documented as observed, and where HomePort should behave
    differently a **deliberate divergence** is called out (auth-and-sso.md §9).
* **Fork-only features documented** (not in upstream causefx/Organizr): Microsoft Entra ID OIDC
  provider (tenant discovery, ID-token claims, Graph group overage, Graph profile photo, readable token
  errors, client-secret expiry warning); Synology SSO Server provider; per-provider OIDC group
  mappings and update-on-login override with directory-aware group-name matching; SSO-first / SSO-only
  login layouts; configurable password-reset / registration links on the login page; Jellyfin SSO
  across subdomains (parent-domain `jellyfin_credentials` + Jellyfin plugin / bridge script), Jellyfin
  10.11 `Authorization` header, Quick Connect SSO for OIDC logins; Seerr SSO (Jellyfin sign-in,
  auto-detect, Quick Connect for OIDC); one-click Jellyfin SSO plugin install/status routes; profile
  picture sync from LDAP/IdP with overwrite option and scheduled directory refresh; LDAP user lookup
  by sAMAccountName/UPN/mail/uid; OIDC no longer forcing 2FA; configurable update source repository
  (`githubRepo`) and Docker in-place updates.

## Glossary

| Term | Meaning |
|---|---|
| **Group id / level** | Integer privilege level. Lower = more privileged. A requirement "level N" is met when the caller's group id <= N. |
| 0 – Admin | Full control. Also the level of the API key. |
| 1 – Co-Admin | Admin API access (most admin routes require <= 1). |
| 2 – Super User, 3 – Power User | Built-in intermediate levels. |
| 4 – User | Default group for new users at install. |
| 5+ | Custom groups (next free id assigned on creation). |
| 998 | Threshold meaning "any signed-in user" (no group has this id). |
| 999 – Guest | Not signed in (also a real group row). Threshold 999 = everyone. |
| Tab | Menu entry: iframe (type 1), internal page (type 0), new window (type 2). |
| Category | Menu group of tabs (`category_id` 0 = Unsorted). |
| Homepage item | A data widget on the internal homepage tab, gated by enabled/auth/required keys. |
| Forward-auth | `/api/v2/auth/<group>` used by reverse proxies to authorise requests to other apps. |
| API key | Install-wide 20-char secret (`organizrAPI`) granting level 0. |
| Form key | Organizr's CSRF token for some POST routes (bcrypt of part of `organizrHash`). |
| `organizrHash` | Install secret chosen at setup; JWT HMAC key and secret-encryption key. |
| `uuid` | Install UUID; the session cookie is `organizr_token_<uuid>`. |
| SSO (downstream) | Signing the user into other apps (Plex, Jellyfin, Seerr...) by setting their cookies. |
| OIDC | Signing into the portal with an external identity provider (Entra ID etc.). |
| MVP / Later | Release tiers (see features.md). |
| Quick Connect | Jellyfin's device-approval sign-in, used for passwordless SSO. |
| Seerr | Successor/fork of Overseerr (`overseerr*` keys cover both). |

## Open questions and uncertainties

1. **Plex SSO for the owner**: Organizr only sets the Plex cookie (`mpt`) when the sign-in itself produced a
   Plex token (Plex backend or Plex OAuth). With LDAP "both" and Entra OIDC there is no Plex token, so
   Plex SSO is effectively inactive. Does the owner expect HomePort to obtain a Plex token another way (e.g.
   stored per-user `plex_token`, or Plex OAuth linking)? Also, Plex Web reads `myPlexAccessToken` from
   *its own* origin's localStorage, so this only works when Plex is served under the portal origin.
2. **Login layout**: assumed the owner uses `oidcLoginLayout = sso_first` with Entra; confirm (and whether
   `oidcAutoRedirect` is on).
3. **nginx gate config** was not inspected (NAS off-limits): confirm the group numbers used, whether it
   uses `auth_request_set` with `X-Organizr-*` headers, and whether it passes `X-Forwarded-For`.
4. **Legacy `?group=` form** of forward-auth: the internal URI rewrite makes behaviour with additional
   query parameters unclear (unverified).
5. **Bookmarks page authorisation** is effectively "anyone if a Bookmarks tab exists" in Organizr (an
   array is passed to the level check). Spec recommends tightening; confirm the owner is fine with that.
6. **Token timestamps** in user objects (`tokenDate`, `tokenExpire`) are serialised date objects; exact
   JSON shape unverified.
7. **`GET /users/{id}` for an unknown id**: returns null or false with 200 (unverified which).
8. **Registration password stored by the wizard in clear text** likely fails to verify until re-saved
   (unverified, Later feature).
9. **Speed-test client details** (chunk counts, durations) are LibreSpeed defaults, not verified against
   the bundled minified worker.
10. Some Later-tier homepage upstream endpoints (Tautulli commands, Octoprint, Uptime Kuma auth) were
    summarised from partial reading – verify before implementing those items.
11. **OIDC fallback group** when `oidcDefaultGroupId` is empty: as read, new OIDC users land in the
    group flagged `default` (normally 4), but another reading gives 3. Treated as "group flagged
    default"; verify with a parity test.
