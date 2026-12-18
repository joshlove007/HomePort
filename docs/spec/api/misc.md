# API contracts: root, status, launch, ping

Conventions: [index.md](index.md).

## GET /api/v2 and GET /api/v2/

* **302** `Location: /api/v2/status` (absolute path, not base-path aware – quirk). No body.

## GET /api/v2/status

* **Auth:** none. **200**; `data`:

| Field | Type | Meaning |
|---|---|---|
| `writable` | bool | Install directory writable. |
| `minVersion` | bool | Runtime meets minimum version. |
| `os` | string | `win` or `*nix`. |
| `php` | string | Runtime version (HomePort: report its own version string here or omit; clients only use `action`). |
| `userConfigPathExists` | bool | Config file present. |
| `action` | string | Next step: `php` (runtime too old), `dependencies`, `permission`, `wizard` (not configured), `launch` (ready). |

HomePort should return `action: "launch"` once configured and `wizard` before first-run setup/import.

## GET /api/v2/launch

* **Auth:** none; content depends on the caller (cookie/API key). Primary bootstrap payload of the
  web UI; also a convenient parity probe.
* **200**; `data`:

| Key | Content |
|---|---|
| `tabs` | Tabs visible to the caller (visibility rule in api/tabs.md), URL variables substituted. Ordered by `order` **descending** when config `unsortedTabs` = `top` (default) and ascending when `bottom` (the UI prepends/appends, so the on-screen order is ascending either way). `false` when not installed. Organizr intends to add `access_url` (local URL for local clients) and a per-category `count` but, as observed, these are not emitted (unverified – check in parity tests). |
| `categories` | All categories ordered by `order` ascending (`false` when not installed). |
| `user` | User object (see api/auth.md). |
| `branch`, `theme`, `style`, `version` | Config `branch`, `theme`, `style`; product version string. |
| `settings` | Feature flags for the UI (structure below). |
| `plugins` | Every config key containing `-enabled` -> value, plus `includes`: every key containing `-include` -> value (e.g. `SPEEDTEST-Auth-include`). |
| `appearance` | `logo`, `title`, `useLogo`, `useLogoLogin`, colour keys (`headerColor`, `headerTextColor`, `sidebarColor`, `sidebarTextColor`, `accentColor`, `accentTextColor`, `buttonColor`, `buttonTextColor`, `buttonHoverColor`, `buttonTextHoverColor`), `loginWallpaper`, `randomMediaImage`, `loginLogo`, `customCss`, `customThemeCss`, `customJava`, `customThemeJava`. |
| `status` | `{status: "ok"|"wizard"|"dependencies", writable: "yes"|"no", minVersion: "yes"|"no", dependenciesActive[], dependenciesInactive[], version, os, php, php_user, userConfigPath}`. HomePort: omit host paths/user names (information leak) – compatible clients only read `status`. |
| `sso` | Values the UI copies into **localStorage** of the portal origin: `myPlexAccessToken` (= `mpt` cookie or false), `id_token` (= `Auth` cookie, Ombi, or false), `jellyfin_credentials` (= cookie or false), `komga_token` (= cookie or false), plus one entry per request cookie whose name contains `user-` (Jellyfin user JSON). |
| `warnings` | Array of warning strings (e.g. low disk) or null. |

`settings` sub-objects (all values come from config or the caller; see settings.md for meanings):

| Path | Keys |
|---|---|
| `settings.homepage` | `refresh` (every numeric config key whose name contains `Refresh`), `order` (every `homepageOrder*` key, sorted by value), `search {enabled, type}`, `requests {service}`, `ombi {...}`, `overseerr {...}`, `jackett`, `prowlarr`, `options {alternateHomepageHeaders, healthChecksTags, titles{tautulli}}`, `media {jellyfin}` |
| `settings.sso` | `misc {oAuthLogin, rememberMe, rememberMeDays}`, `plex {enabled, cookie, machineID, token, plexAdmin, strict, oAuthEnabled, backend}`, `tautulli`, `overseerr`, `petio`, `ombi`, `jellyfin {enabled, url, ssoUrl}`, `komga` – booleans/URLs only, never tokens |
| `settings.ping` | `onlineSound`, `offlineSound`, `statusSounds`, `auth`, `authMessage`, `authMs`, `ms`, `adminRefresh`, `everyoneRefresh` |
| `settings.notifications` | `backbone`, `position` |
| `settings.lockout` | `enabled`, `timer`, `minGroup`, `maxGroup` |
| `settings.user` | `agent`, `oAuthLogin`, `local` (client IP in local ranges), `ip`, `bypass` (local login bypass active) |
| `settings.login` | `rememberMe`, `rememberMeDays`, `wanDomain`, `localAddress`, `enableLocalAddressForward` |
| `settings.misc` | `installedPlugins`, `installedThemes`, `docker`, `githubCommit`, `installType`, `oidcSecretExpiry`, `schema` (admins only, else empty), `githubRepo`, `return` (Referer), `authDebug`, `minimalLoginScreen`, `unsortedTabs`, `authType`, `authBackend`, `newMessageSound`, `uuid`, `debugArea`, `debugErrors`, `sandbox`, `iframeAllow`, `expandCategoriesByDefault`, `autoCollapseCategories`, `autoExpandNavBar`, `sideMenuCollapsed`, `collapseSideMenuOnClick`, `authProxyOverrideLogout`, `authProxyLogoutURL`, `disableHomepageModals`, `checkForUpdate` |
| `settings.menuLink` | `githubMenuLink`, `organizrSupportMenuLink`, `organizrDocsMenuLink`, `organizrSignoutMenuLink`, `organizrFeatureRequestLink` |

`settings.misc.oidcSecretExpiry` (fork, admins only): object keyed by provider id with
`{name, expires: "YYYY-MM-DD", days: <int days left>}` for each enabled provider whose
`<prefix>ClientSecretExpires` is set; the UI warns when `days` <= 30.

HomePort's own UI need not consume `/launch`, but the route should exist with this shape so that
parity tests and any external dashboards keep working; the `sso` member is required for the
same-origin Plex/Jellyfin SSO model (see auth-and-sso.md).

## GET /api/v2/ping

* **Auth:** none. **200**; `data` = `"pong"`. Liveness probe; must not touch upstream services.
