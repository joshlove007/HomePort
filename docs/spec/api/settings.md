# API contracts: configuration, connection tests, Jellyfin SSO plugin

Conventions: [index.md](index.md). Config keys: [../settings.md](../settings.md).
All routes here require level **1** (Admin/Co-Admin or API key). None of them is form-key checked.

## GET /api/v2/config

* **200**; `data` = the complete effective configuration (file values merged over defaults, including
  plugin defaults) as a flat JSON object. `organizrHash` is replaced by the string `***Secure***`.
  Everything else is returned as stored: password-type values appear in their encrypted form
  (base64 text), API tokens/keys (`organizrAPI`, `plexToken`, OIDC client secrets, ...) in clear.
* HomePort: SHOULD mask every secret-classified key (see settings.md "Secret" column) with the same
  `***Secure***` marker. This is a deliberate divergence; document it for API users.
* HomePort write rule that goes with the masking: on `PUT /api/v2/config`, a secret-classified key
  whose value is exactly `***Secure***` means **leave the stored value unchanged** (so a client that
  reads the config and saves it back never overwrites a working credential). To clear a secret, send
  an empty string `""`.

## GET /api/v2/config/{item}

* Key present (and not null) -> **200** `"The value for <item>"`, `data` = value (masked for `organizrHash`).
* Missing -> **404** `"<item> is not defined or is blank"`.

## GET /api/v2/config/search/{term}

* **200** `"Search results for term: <term>"`; `data` = object of every key whose name contains
  `term` (case-insensitive) -> value (`organizrHash` masked). Empty object/array when nothing matches.

## PUT /api/v2/config

* Body (JSON object): `{ "<key>": <value>, ... }`. Any key is accepted, including unknown ones
  (they are persisted). A `formKey` member (any case) is ignored.
* Value normalisation per key, in order:
  1. `null` -> empty string; strings `"true"`/`"false"` -> booleans.
  2. If the key name contains `password` (case-insensitive), the value is non-empty and is **not**
     already decryptable with the current `organizrHash`, it is encrypted (see data-model.md
     "Secret value encryption"). Consequence: re-saving an already-encrypted value keeps it as-is.
  3. `logLocation` / `dbLocation`: back-slashes -> `/`, trailing `/` added, leading `/` added unless
     it looks like `X:` (Windows drive).
* Effects: the whole config file is rewritten (previous version kept as `config.bak.php`), keys
  sorted, `configVersion` refreshed.
* Empty object -> **409** `"No data submitted"`. Success -> **200** `"Config items updated"`.
* Used by automation (e.g. secret rotation scripts writing `oidcEntraClientSecret` and
  `oidcEntraClientSecretExpires` with the API key) – keep this route and its semantics.
* HomePort MUST ask a session to confirm it's them when it changes anything but what the portal and the homepage show:
  the caller's password as `current_password`, or their two-factor code as `code`. Missing or wrong -> **403**, nothing
  saved. Neither is stored as a config key. The API key and tokens work as before (deliberate divergence, security).
* When a session's change to single sign-on gives people Admin or Co-Admin, HomePort MUST refuse it with **409** and say
  who, unless `giveAdminRights` is `true` in the same body. It isn't stored as a config key either (deliberate divergence,
  security).

---

## Connection tests (MVP subset)

All use the **saved** configuration (request body ignored unless stated). Result is only the
envelope `result`/`message` (and sometimes `data`).

### POST /api/v2/test/ldap

* Needs `authBaseDN` and `authBackendHost`, else **422** `"authBaseDN and/or BackendHost not supplied"`.
* Binds with `ldapBindUsername`/`ldapBindPassword` (anonymous if empty), honouring `ldapSSL`,
  `ldapTLS`, `ldapType`, host list. Bind error -> **409** with the directory's error text. Success ->
  **200** `"LDAP connection successful"`. No connection -> **500** `"Could not connect"`.

### POST /api/v2/test/ldap/login

* Body: `username`, `password` (missing -> **422** `"Username and/or Password not supplied"`).
* Attempts a bind as `authBackendHostPrefix + username + authBackendHostSuffix`.
  Success **200** `"LDAP connection successful"`; wrong credentials **401**
  `"Username/Password Failed to authenticate"`; server/bind problems **500** (directory error text);
  empty username/password at directory level **422**.

### POST /api/v2/test/plex

* `plexURL` or `plexToken` empty -> **422** `"URL and/or Token not setup"`.
* Calls Plex Media Server `GET {plexURL}/servers?X-Plex-Token=...`. 2xx -> **200**
  `"API Connection succeeded"`, else **422** `"URL and/or Token not setup correctly"`; transport error **500**.

### POST /api/v2/test/unifi

* Gate: caller meets `homepageUnifiAuth`; `unifiURL`, `unifiUsername`, `unifiPassword` non-empty
  (**422** otherwise). Does not require the item to be enabled.
* Performs the same login + health call as the homepage item (see homepage.md). **200**
  `"API Connection succeeded"`; **409** `"Unifi response error - Check URL"`,
  `"... - Check Credentials"`, or a generic health-call error; transport **500**.

### POST /api/v2/test/unifi/site

* Same gate. Classic controller only: returns **200** with `data` = the controller's
  `GET /api/self/sites` JSON body (contains a `data` array of sites with `name`, `desc`, ...).
  UniFi OS -> **500** `"Unifi OS does not support Multi Site"`.

### POST /api/v2/test/qbittorrent

* `qBittorrentURL` empty -> **422** `"qBittorrent URL is not defined"`.
* Logs in and lists torrents as in homepage.md. No `SID` cookie -> **409**
  `"qBittorrent Connect Function - Error: Could not get session ID"`. JSON array returned -> **200**
  `"API Connection succeeded"`; otherwise **500** (text says check URL/credentials).

### OIDC test

Route: `GET /api/v2/oidc/{provider}/test` (level 1).

* Provider id unknown -> **404** `"Provider not found"`. Discovery URL not configured (and not
  derivable from an Entra tenant id) -> **422** `"Discovery URL not configured"`; client id empty ->
  **422** `"Client ID not configured"`. Discovery fetch fails -> **500** `"Failed to fetch discovery document"`;
  missing `authorization_endpoint`/`token_endpoint`/`issuer` -> **500** `"Discovery document missing: <field>"`.
* **200** `"OIDC connection successful - Issuer: <issuer>"`. Works even if the provider is disabled.

---

## Jellyfin SSO plugin management (fork)

Both routes need `jellyfinURL` and `jellyfinToken` (Jellyfin API key), else **422**
`"Set the Jellyfin API URL and API key first"`. Calls to Jellyfin use header
`Authorization: MediaBrowser Client="...", Device="...", DeviceId="...", Version="...", Token="<api key>"`
(the legacy `X-Emby-Authorization` header is not used because Jellyfin 10.11 rejects it by default).

Plugin identity (needed to detect it): name **`Organizr SSO`**, GUID
**`00f007bb-3e0e-4c7b-a3b1-b7f1dd19e0c0`**, repository manifest URL = config
`jellyfinPluginRepository` or by default
`https://raw.githubusercontent.com/joshlove007/jellyfin-plugin-organizr-sso/manifest/manifest.json`.

### GET /api/v2/sso/jellyfin/plugin

* Calls Jellyfin `GET /Plugins`. Non-2xx -> **500** `"Jellyfin did not accept the API key (<status>)"`.
  Transport error -> **500** `"Could not reach Jellyfin: <error>"`.
* Plugin found (GUID compared case-insensitively, dashes ignored) -> **200**, message
  `"Organizr SSO <version> is installed (<status>)"`, `data` = `{"installed": true, "version": "...", "status": "Active|..."}`.
* Not found -> **200**, `data` = `{"installed": false}`.

### POST /api/v2/sso/jellyfin/plugin

Sequence against the Jellyfin API:
1. `GET /Repositories`; if the manifest URL is not listed (case-insensitive), `POST /Repositories`
   with the full list plus `{"Name":"Organizr SSO","Url":"<manifest>","Enabled":true}`.
2. `POST /Packages/Installed/Organizr%20SSO?assemblyGuid=<guid>&repositoryUrl=<manifest>`.
3. Poll `GET /System/Info` once per second for up to 30 s until `HasPendingRestart` is true.
4. `GET /Sessions`; if any session has a `NowPlayingItem`, do not restart.
5. Otherwise `POST /System/Restart`.

Responses: any failing step -> **500** with a message naming the step and Jellyfin's status;
still installing after 30 s -> **500** (asks the admin to restart later); someone watching ->
**200** (restart deferred); restarted -> **200**.
