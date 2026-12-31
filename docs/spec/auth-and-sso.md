# Authentication, sessions and SSO

Behavioural specification. Wire contracts for the routes mentioned here are in
[api/auth.md](api/auth.md). Config keys are listed in [settings.md](settings.md).

## 1. Principals and privilege levels

Every caller resolves to a **group id** (a small integer; lower = more privileged). See the glossary
in [README.md](README.md#glossary). A check "level N" passes when `caller_group_id <= N`.

Resolution order per request (all routes, including forward-auth):

1. **API key** – header `Token` (case-insensitive name) or query `apikey`, value exactly 20 chars and
   equal to config `organizrAPI` -> level 0. The API key is a single shared secret generated at
   install (20 random alphanumerics). It is not tied to a user.
2. **Session cookie** – `organizr_token_<uuid>` (see §4). Valid -> that user's *current* DB group.
3. **Guest** – group 999.

If a session cookie is present but invalid, the response deletes it and the caller is a guest.
Locked users (lock screen, `users.locked = 1`) keep their level for API calls but are refused by
forward-auth. (HomePort: its `User.Locked` is an admin's block, not this lock screen: a blocked
account can't sign in and its sessions stop working. Organizr's idle lock-screen flag is not imported
into it; see §3 "Lock screen".)

Blacklist: if the client IP is listed in config `blacklisted` (comma list), **every** page and API
call is answered with a plain HTML page containing `blacklistedMessage` (no JSON envelope).

### Client IP and "local" detection

* Client IP = first present of headers `Client-IP`, `X-Forwarded-For` (first comma element),
  `X-Forwarded`, `Forwarded-For`, `Forwarded`, else the socket peer, else `127.0.0.1`. (Spoofable;
  HomePort should only trust these headers from configured proxies – deliberate hardening, keep the
  same precedence for trusted proxies.)
* "Local" = IPv4 within 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 127.0.0.1–127.255.255.255, or any
  entry of config `localIPList` (comma list of IPv4 or CIDR). "Local or server" additionally accepts
  the server's own address.

## 2. Sign-in methods

### 2.1 Password login (`POST /api/v2/login`)

`authType` decides which checks run:

| `authType` | Behaviour |
|---|---|
| `internal` | bcrypt check against the local `users` row matched by username **or** email (case-insensitive). |
| `external` | Only the backend named by `authBackend`. |
| `both` | Backend first; if it does not accept, fall back to the local bcrypt check. (The owner's setup: `authBackend = ldap`, `authType = both`.) |

`authBackend` values: `ldap` (MVP), `plex`, `jellyfin`, `emby_local`, `emby_connect`, `emby_all`,
`ftp` (all Later). The username is lower-cased before any check unless the backend is an Emby one.

**After a successful backend check:**
* Existing local user (matched by username or email): if the supplied password does not match the
  stored hash, the stored hash is replaced by a bcrypt of the supplied password. This is what makes
  `both` resilient when the directory is unreachable: the last directory password keeps working locally.
* No local user: one is **auto-created** – username = the login name (lower-cased), password = bcrypt of
  the supplied password, email = directory/Plex email if known else `<10 random>@placeholder.eml`,
  group = the group flagged `default` (normally "User", 4), image = Gravatar URL of the email,
  `auth_service = internal`. Directory group membership is **not** used for LDAP logins (only OIDC maps
  groups). The new session uses `rememberMeDays` regardless of the remember flag.

### 2.2 LDAP / Active Directory backend (MVP)

Config: `authBackendHost` (comma list of `ldap://host[:port]` or `ldaps://host[:port]`; scheme default
`ldap`; port default 389 for `ldap`, 636 otherwise; **only the first host's port is used** for all
hosts), `authBaseDN`, `authBackendHostPrefix`, `authBackendHostSuffix`, `ldapBindUsername`,
`ldapBindPassword` (encrypted), `ldapType` (`1` Active Directory, `2` OpenLDAP, `3` FreeIPA – selects
attribute schema), `ldapSSL` (LDAPS), `ldapTLS` (StartTLS). Protocol v3, 5 s timeout, referrals not
followed, server certificate **not** verified (HomePort verifies it, §9 item 13).

Login algorithm:
1. Connect and bind with the bind account (anonymous bind if none configured).
2. Bind as **`prefix + username + suffix`** with the user's password (e.g. prefix `LOCAL\` for
   `DOMAIN\user`, or suffix `@<ad-domain>` for UPN, or `uid=` / `,ou=people,dc=...` for
   OpenLDAP). Success = accepted.
3. (Fork) Look the user up to read attributes: if `prefix+username+suffix` contains `=`, read that DN;
   otherwise search under the base DN with
   `(|(sAMAccountName=v)(userPrincipalName=v)(mail=v)(uid=v))` where `v` is the login name with any
   `DOMAIN\` part removed, LDAP-filter-escaped. Read `mail` (used as email when creating the user) and
   `thumbnailPhoto` or `jpegPhoto` (profile picture, see §8).
4. Directory errors are logged and treated as "not accepted" (so `both` falls back to local).

### 2.3 Other password backends (Later)

* `plex`: plex.tv sign-in with username/password; accepted if the account is `plexAdmin` or on the
  server owner's friends list (strict mode: must share server `plexID`). Captures the user's Plex token
  (enables Plex SSO, §7.1).
* `jellyfin`: Jellyfin `POST /Users/AuthenticateByName` (accepted if the user has a password), then the
  session is logged out again.
* `emby_local` / `emby_connect` / `emby_all`: Emby local auth / Emby Connect / both.
* `ftp`: successful FTP(S) login to `authBackendHost`.

### 2.4 Plex OAuth (Later)

`POST /login` with `oAuth=<plex token>`, `oAuthType=plex`, when `plexoAuth` is on. Token validated with
plex.tv; same admin/friend rule; user auto-created if needed.

### 2.5 Auth proxy (header login) (Later, but must not be broken)

When `authProxyEnabled`, a header named `authProxyHeaderName` (username) or `authProxyHeaderNameEmail`
(email) is trusted **only** if the direct peer address is in `authProxyWhitelist` (IPv4 or CIDR). A guest
request carrying such a header gets a short-lived (20 s) non-HttpOnly cookie `organizrOAuth=true`,
which tells the UI to call `/login` automatically; the login then signs in that identity without a
password or 2FA, creating the user if needed.

### 2.6 Local bypass (Later)

`bypassLoginForLocal` + `localLoginUserId`: a POST to `/login` from a local IP with none of the
fields `username`, `oAuth`, `bypass` signs in as that user id. The UI triggers it automatically
unless the page URL has `?bypassDisable`.

### 2.7 Lockout

Failed-attempt counting is **client-side**: the UI sends `loginAttempts`; when it exceeds
`loginAttempts` (default 5) the server sets a `lockout` cookie lasting `loginLockout` ms (default 60 s)
and refuses logins (403) while it exists. HomePort SHOULD additionally rate-limit server-side
(per IP + username); keep the 403 contract.

### 2.8 Two-factor (TOTP) (Later)

Per-user, stored in `users.auth_service` as `google::<BASE32SECRET>`. RFC 6238 TOTP (SHA-1, 6 digits,
30 s step) accepted with a window of ±5 steps. Skipped for: auth-proxy logins; local clients when
`ignoreTFALocal`; Plex OAuth when `ignoreTFAIfPlexOAuth`; **all OIDC logins**. Any other value of
`auth_service` (e.g. `internal`, or legacy `oidc::<provider>`) means no 2FA. Enrolment routes:
`POST /2fa/google` (new secret + otpauth QR URL), `POST /2fa` (verify `{secret, code, type}`),
`PUT /2fa` (save), `DELETE /2fa` (remove).

### 2.9 Registration and recovery (Later)

* Registration form posts `username`, `email`, `password`, `registrationPassword` to
  `/users/register`; must match the configured registration password; user gets the default group and is
  signed in. `hideRegistration` hides the form. (Fork) `loginRegisterUrl`/`loginRegisterText` replace
  the built-in "sign up" link with an external link; `loginResetUrl`/`loginResetText` replace the
  built-in "forgot password" link; `loginLinksNewTab` opens them in a new tab. Only `http(s)://` URLs
  are honoured.
* Recovery (`/users/recover`, requires the mailer plugin) e-mails a new random password.

## 3. Session token (JWT)

Issued on every successful sign-in (password, OIDC, registration, wizard).

| Property | Value |
|---|---|
| Format | JWS compact, header `{"typ":"JWT","alg":"HS256"}`. |
| Key | HMAC-SHA256 with key = the UTF-8 bytes of config `organizrHash` (an admin-chosen 3–30 char string). |
| `iss` / `aud` | `Organizr` / `Organizr`. |
| `jti` | Constant `4f1g23a12aa` (not unique; do not rely on it). |
| `iat`, `nbf` | Issue time (unix seconds). |
| `exp` | `iat + days*86400`, days = 1 (no remember) or `rememberMeDays` (remember, OIDC, registration), capped at 365. |
| `name`, `email`, `image` | User fields at issue time. |
| `group`, `groupID` | Group name / id at issue time (informational – authorization uses the DB). |
| `userID` | `users.id`. |

A row is inserted into `tokens` (`token` = the full JWT string, `user_id`, `browser` = User-Agent,
`ip` = client IP, `created`, `expires` as `YYYY-MM-DD HH:MM:SS` UTC). If this is the first token for
that User-Agent among the user's last 100 tokens and the mailer plugin is on, a "new device" email is
sent.

**Validation (per request).** Organizr accepts the cookie when:
1. the JWT parses, `iss` and `aud` are `Organizr`, and `iat`/`nbf` are not in the future and `exp`
   not passed; **and**
2. a `tokens` row with exactly this token string exists for the claimed `userID` with
   `expires` > now; **and**
3. if `matchUserAgents` is on, the row's `browser` equals the current User-Agent; **and**
4. if `matchUserIP` is on, the row's `ip` equals the client IP unless the client is local/the server.

Organizr does **not** verify the HMAC signature (it relies on the DB lookup). HomePort MUST verify
the signature with the imported `organizrHash` **and** perform the DB lookup, so imported sessions
stay valid and forged tokens are rejected.

**Identity used** = the DB user row (username, group, email, image) – token claims are fallbacks only,
so group changes take effect immediately.

**Revocation:** logout deletes the current row; `DELETE /token/{id}` deletes one of the caller's
rows; deleting a user deletes all their rows; an admin "revoke all" for a user is not exposed as a
route in this version. Expired rows are ignored (not purged).

**Lock screen (Later):** `lockoutSystem` locks idle sessions in the UI after `lockoutTimeout` minutes
for groups between `lockoutMinAuth` and `lockoutMaxAuth`; locking sets `users.locked = 1`
(`POST /users/lock`), unlocking needs the password (`POST /users/unlock`). HomePort keeps these apart:
its `User.Locked` means an admin blocked the account, and a lock screen, if HomePort adds one, needs
its own state. The importer therefore never copies `users.locked` into `User.Locked`.

## 4. Cookies

### 4.1 Common attributes

Every cookie Organizr sets is emitted **twice** in the same response:
1. with `domain=<parent domain>` (computed as below), and
2. with `domain=<request host without port>`.

If the computed parent domain is empty (IP address host, single-label host) neither carries a domain
attribute. Other attributes: `path=/` (Tautulli cookies use the Tautulli URL path);
`expires=<now + days>` formatted `Wdy, DD-Mon-YYYY HH:MM:SS GMT` (deletion uses now − 1 h); when the
request is HTTPS (`X-Forwarded-Proto: https` or the server sees TLS) **`SameSite=None; Secure`** are
added; **`HttpOnly`** is added only when HTTPS **and** the cookie is not flagged script-readable.
Over plain HTTP no SameSite/Secure/HttpOnly attributes are sent at all. Names and values are
percent-encoded (RFC 3986 style).

**Parent-domain derivation** from the `Host` header (port stripped), by number of dots *d*:
* *d* = 0 -> no domain.
* *d* = 1 (`example.com`) -> `.example.com`.
* *d* = 2 (`a.example.com`) -> `.example.com`, except: first label `www` -> `.<last two>`; second
  label `co` (e.g. `example.co.uk`) -> keep all three; last two labels form a known dynamic-DNS suffix
  -> keep all three.
* *d* >= 3 -> if the host starts with a digit (IPv4) no domain; else drop the first label and keep the
  **next three** labels (`.b.c.d` for `a.b.c.d.e` – longer names are truncated, quirk), except when
  labels 3–4 form a known dynamic-DNS suffix -> keep the first four labels.
* Dynamic-DNS suffix list: `ddns.net, ddnsking.com, 3utilities.com, bounceme.net, freedynamicdns.net,
  freedynamicdns.org, gotdns.ch, hopto.org, myddns.me, myds.me, myftp.biz, myftp.org, myvnc.com,
  noip.com, onthewifi.com, redirectme.net, serveblog.net, servecounterstrike.com, serveftp.com,
  servegame.com, servehalflife.com, servehttp.com, serveirc.com, serveminecraft.net, servemp3.com,
  servepics.com, servequake.com, sytes.net, viewdns.net, webhop.me, zapto.org`.

The owner's case: portal at `homepage.<domain>` -> cookies on `.<domain>` and `homepage.<domain>`, so every
`*.<domain>` app (and the nginx gate) receives the session cookie. HomePort SHOULD make the cookie
domain an explicit setting with this derivation as the default.

### 4.2 Cookie catalogue

| Name | Set when | Value | Script-readable | Lifetime | Read by |
|---|---|---|---|---|---|
| `organizr_token_<uuid>` | Sign-in | JWT | no (HttpOnly on HTTPS) | token days | Organizr API, forward-auth (via proxy) |
| `organizr_user_uuid` | First visit; replaced at logout | random UUIDv4 | no (on HTTPS) | 7 days | Organizr logs, forward-auth response `uuid` |
| `lockout` | Too many failed logins | lockout ms value | no | `loginLockout` ms | Organizr |
| `organizrOAuth` | Guest + auth-proxy header seen | `true` | yes | 20 s | Organizr UI |
| `oAuth` | Plex OAuth login | `true` | no | `rememberMeDays` | Organizr UI |
| `mpt` | Plex SSO (§7.1) | Plex auth token | yes | `rememberMeDays` | Portal UI -> localStorage `myPlexAccessToken` |
| `jellyfin_credentials` | Jellyfin SSO (§7.2) | JSON (see below) | yes | `rememberMeDays` | Portal UI, Jellyfin SSO bridge/plugin |
| `user-<JellyfinUserId>-<ServerId>` | Jellyfin SSO | JSON of the Jellyfin `User` object | yes | `rememberMeDays` | Portal UI -> localStorage |
| `connect.sid` | Overseerr/Seerr SSO (§7.3) | Seerr session id (decoded) | yes | `rememberMeDays` | Overseerr/Seerr itself (parent domain) |
| `Auth` | Ombi SSO (Later) | Ombi JWT | yes | `rememberMeDays` | Portal UI -> localStorage `id_token` |
| `tautulli_token_<uuid>` | Tautulli SSO (Later) | Tautulli JWT | no | `rememberMeDays` | Tautulli (path = Tautulli path) |
| `petio_jwt` | Petio SSO (Later) | Petio JWT | yes | `rememberMeDays` | Petio |
| `komga_token` | Komga SSO (Later) | Komga session | yes | `rememberMeDays` | Portal UI, `{komga}` tab variable |
| `PHPSESSID` | OIDC authorize | session id | no | 600 s, SameSite=Lax | OIDC callback only |

`<uuid>` = config `uuid` (a UUID generated at install); before installation the name is
`organizr_token_temp`. **HomePort must use the same cookie name** (from the imported `uuid`) so the
existing nginx gate and open browser sessions keep working.

## 5. Forward-auth

Contract: [api/auth.md](api/auth.md#forward-auth). Semantics summary: allow-list IP -> allow; deny-list
IP -> deny; else allow iff caller level <= requested group and user not locked; on allow set
`X-Organizr-User`, `X-Organizr-Email`, `X-Organizr-Group`. The proxy forwards the browser's cookies;
any LAN bypass is the proxy's job. With Traefik mode the denial carries a `Location` to the portal with
`?return=<original URL>`.

## 6. OIDC single sign-on (fork-extended)

### 6.1 Providers and configuration

Global keys: `oidcEnabled`, `oidcAutoRedirect`, `oidcAutoRedirectProvider`, `oidcLoginLayout`
(`classic` | `sso_first` | `sso_only`), `oidcAutoCreateUsers` (default true), `oidcLinkExistingUsers`
(default true), `oidcDefaultGroupId` (default `"4"`), `oidcGroupClaimName` (default `groups`),
`oidcGroupMappings` (JSON object text, default `{}`), `oidcGroupMappingMode` (`first` |
`highest_privilege` | `lowest_privilege`), `oidcUpdateGroupsOnLogin` (default false),
`syncUserAvatars`, `syncUserAvatarsOverwrite`, `oidcAutoRedirectLogoutUrl` (configurable but **unused**
in this version).

Per provider `<P>` with prefix `oidcEntra`, `oidcSynology`, `oidcAuthentik`, `oidcKeycloak`,
`oidcPocketid`, `oidcZitadel`: `<P>Enabled`, `<P>Name`, `<P>ClientId`, `<P>ClientSecret` (stored in
**clear text** – the key name lacks "password"), `<P>DiscoveryUrl`, `<P>Scopes` (comma list),
`<P>GroupClaim` (override), `<P>GroupMappings` (JSON; empty or `{}` -> use global),
`<P>UpdateGroupsOnLogin` (`global` | `on` | `off`). Entra also has `oidcEntraTenantId` and
`oidcEntraClientSecretExpires` (`YYYY-MM-DD`). A provider is usable when `oidcEnabled` and
`<P>Enabled` are both true.

Provider specifics:

| Provider id | Default scopes | Default group claim | Notes |
|---|---|---|---|
| `entra` | `openid,profile,email,User.Read` | `groups` | Discovery `https://login.microsoftonline.com/<tenant>/v2.0/.well-known/openid-configuration` when no discovery URL is set. Claims are taken from the **ID token only** (Entra's userinfo lacks groups/roles/preferred_username). Group overage handled via Graph. Photo via Graph. |
| `synology` | `openid,email,groups` | `groups` | Synology SSO Server; username comes in claim `username`. No end-session. |
| `authentik` | `openid,profile,email,groups` | `groups` | |
| `keycloak` | `openid,profile,email` | `groups` | |
| `pocketid` | `openid,profile,email` | `groups` | No end-session. |
| `zitadel` | `openid,profile,email,urn:zitadel:iam:org:project:roles` | `urn:zitadel:iam:org:project:roles` | Claim is an object; its keys are the role names. |

**Redirect URI** to register at the IdP: `<portal base URL>api/v2/oidc/<provider>/callback`, base URL
= scheme (https if `X-Forwarded-Proto: https` or TLS) + `SERVER_NAME`/Host + path up to `/api`. The owner's
Entra registration therefore points at `https://homepage.<domain>/api/v2/oidc/entra/callback` –
HomePort must serve that exact path.

Discovery documents are cached per browser session for 1 h.

### 6.2 Flow

1. `GET /oidc/<p>/authorize`: generate PKCE verifier (32 random bytes, hex) + S256 challenge, `state`
   (16 random bytes hex, valid 10 min, single use, bound to provider), `nonce` (16 bytes hex); redirect
   to the IdP with `response_type=code` and scopes space-separated. Client authentication at the token
   endpoint is `client_secret_post` (secret in the form body) plus `code_verifier`.
2. `GET /oidc/<p>/callback`: validate state; exchange code (form-encoded POST to `token_endpoint`).
   Token errors are made readable: Entra error 7000222 -> "client secret expired"; 7000215 or
   `invalid_client` -> "client id or secret rejected".
3. **Claims**: Entra -> ID token payload. Others -> userinfo response merged over the ID token payload
   (userinfo wins). The ID token is **decoded without signature validation** (HomePort MUST validate
   signature, `iss`, `aud`, `exp` against the discovery JWKS – deliberate hardening). Nonce is compared
   only if the claims contain `nonce`.
4. **Group overage (Entra)**: if the group claim is empty and the claims contain `_claim_names` with that
   claim, read groups from Microsoft Graph `GET /v1.0/me/transitiveMemberOf/microsoft.graph.group?$select=id,displayName&$top=999`
   (follows `@odata.nextLink`, max 10 pages) using the access token (needs `GroupMember.Read.All`);
   both ids and display names are used as candidate group values.
5. **Identity**: username = first non-empty of `preferred_username`, `username`, `name`, `sub`. Email =
   `email`, or `preferred_username` if that is a valid email. Picture URL = `picture`. No username ->
   failure.
6. **Groups**: values of the group claim (string -> one-element list; Zitadel object -> keys).
   Mapping table = provider `<P>GroupMappings` if non-empty, else global `oidcGroupMappings`; keys
   compared case-insensitively. For each group value, try in order: the value; without a leading `/`;
   the last `/` segment; for each of those, the part after `DOMAIN\`; the part before `@`. First
   variant found in the table gives that group's Organizr group id. Mode `first` = first matched (in
   claim order); `highest_privilege` = smallest id; `lowest_privilege` = largest id. No match ->
   `oidcDefaultGroupId` if set, else the group flagged `default`.
7. **Link or create** (in this order):
   * a user whose **username** equals the derived username (case-insensitive) -> linked;
   * else, if `oidcLinkExistingUsers` and an email is known, a user with that **email** -> linked;
   * else, if `oidcAutoCreateUsers`, create: random password (never usable), email as derived (may be
     empty), mapped group, image = picture URL or Gravatar, `register_date` ISO-8601 UTC,
     `auth_service = internal`;
   * else failure.
   On link, if group update is on (`<P>UpdateGroupsOnLogin` = `on`, or `global` with
   `oidcUpdateGroupsOnLogin` true) the user's group is set to the mapped group; a legacy
   `auth_service` value starting with `oidc::` is reset to `internal`. Nothing else is changed (no
   username/email sync). There is no stored IdP subject (`sub`) – linking is purely by
   username/email. HomePort SHOULD additionally record (provider, sub) on first link and prefer it later.
8. Avatar sync (§8), then a session token with lifetime `rememberMeDays` and the cookie (§3–4). Locked
   flag and 2FA are **not** checked for OIDC logins.
9. Passwordless downstream SSO (§7.2, §7.3) via Jellyfin Quick Connect.
10. 302 to the portal root.

### 6.3 SSO-first login page

* `oidcLoginLayout` (effective only when at least one provider is enabled; otherwise `classic`):
  * `classic` – local username/password form first, an "SSO" panel with one button per provider below.
  * `sso_first` – provider buttons on top; the local form is collapsed behind a "sign in with a local
    account" toggle.
  * `sso_only` – provider buttons only; the toggle is hidden. Visiting the login page with URL fragment
    `#local` reveals the local form in both SSO layouts.
* Provider button -> navigates the browser to `api/v2/oidc/<p>/authorize`.
* `oidcAutoRedirect` + `oidcAutoRedirectProvider` (enabled provider): the login page immediately
  navigates to that provider's authorize URL, unless the URL fragment contains `noredirect` or `local`,
  or browser `sessionStorage` key `oidc_no_redirect` is set (HomePort should set an equivalent flag
  after an explicit logout to avoid instant re-login loops).
* Login-page extra links: see §2.9.
* Secret-expiry warning: admins see a warning when an enabled provider's `<P>ClientSecretExpires` is
  within 30 days (`/launch` -> `settings.misc.oidcSecretExpiry`).
* The owner's setup to reproduce: Entra enabled, layout `sso_first` (assumed), local LDAP form behind the
  toggle.

### 6.4 Logout

Local only (§ api/auth.md logout). No RP-initiated logout at the IdP in this version (the provider
registry knows which IdPs support `end_session_endpoint` but it is not wired to logout). With
auto-redirect on, the next visit signs straight back in unless the no-redirect flag is set.

## 7. SSO into downstream apps

SSO runs right after a successful sign-in (password login: all enabled targets; OIDC login: only the
Quick-Connect-capable targets). Each target gets `60 s / (number of enabled sso* flags)` as HTTP
timeout. Failures are logged and never fail the sign-in. All resulting cookies follow §4.1, so they
land on the parent domain and the portal host.

### 7.1 Plex (`ssoPlex`)

* Only possible when the sign-in produced a **Plex token** (Plex backend or Plex OAuth). Then cookie
  `mpt` = that token. `users.plex_token` is also updated.
* The portal page copies it into `localStorage.myPlexAccessToken` (via `/launch` -> `sso`), which is
  what Plex Web reads – so this only helps when Plex Web is served from the **same origin** as the
  portal (e.g. `homepage.<domain>/plex/` reverse-proxied) or when a bridge script reads the cookie.
* LDAP and OIDC sign-ins produce **no** Plex token, so no Plex SSO happens for them (open question
  for the owner – see README).

### 7.2 Jellyfin (`ssoJellyfin`, MVP)

Keys: `jellyfinURL` (API URL reachable from the server), `jellyfinSSOURL` (public browser URL),
`jellyfinToken` (API key, needed for OIDC Quick Connect), `jellyfinOIDCQuickConnect` (default true).
Jellyfin requests use header `Authorization: MediaBrowser Client="Organizr Jellyfin Tab",
Device="Organizr_PHP", DeviceId="<id>", Version="1.0"[, Token="<token>"]` and `X-Forwarded-For: <client IP>`. (Client/device names are only labels shown in Jellyfin's device list; HomePort may use its own, but should keep one stable DeviceId per user+browser so a new sign-in replaces rather than piles up sessions.)

* **Password sign-in:** `POST {jellyfinURL}/Users/AuthenticateByName` with `{"Username": <Organizr
  username>, "Pw": <password>}`, DeviceId `Organizr_SSO`.
* **OIDC sign-in (fork, Quick Connect):** candidate names = claims `preferred_username`, `username`,
  `upn`, `unique_name`, `email`, `name`, the Organizr username and email, plus (if `authBackend` is
  `ldap` and a bind account exists) the directory aliases of the person (`displayName`,
  `userPrincipalName`, `mail`, `sAMAccountName`, `cn`, `uid`). `GET {jellyfinURL}/Users` with the API
  key; the first candidate (full value first, then the part before `@`) that equals a non-disabled
  Jellyfin user's `Name` (case-insensitive) wins. Then: `POST /QuickConnect/Initiate` (fallback `GET`
  on 405 for Jellyfin <= 10.8) with DeviceId `Organizr_SSO_<first 16 hex of SHA-256(jellyfinUserId + "|" + User-Agent)>`;
  approve with the API key `POST /QuickConnect/Authorize?code=<code>&userId=<id>`; then
  `POST /Users/AuthenticateWithQuickConnect` `{"Secret": <secret>}`. Requires Quick Connect enabled in
  Jellyfin.
* **Cookies set** from the auth result (`User`, `ServerId`, `AccessToken`):
  * `user-<User.Id>-<ServerId>` = JSON of the `User` object;
  * `jellyfin_credentials` = JSON `{"Servers":[{"ManualAddress":"<server URL>","Id":"<ServerId>","UserId":"<User.Id>","AccessToken":"<token>"}]}`
    (slashes not escaped). Server URL = `jellyfinSSOURL` normalised (scheme added, trailing `/`
    removed); for Quick Connect it falls back to `jellyfinURL` when the SSO URL is empty, for password
    sign-ins an empty SSO URL yields the useless value `http://` (quirk).
  Both script-readable, `rememberMeDays`, parent domain + host.
* **Same-origin delivery:** the portal page writes them into its own localStorage (`/launch` `sso`).
* **Cross-subdomain delivery:** Jellyfin on `jellyfin.<domain>` reads the parent-domain cookie through
  the Organizr SSO Jellyfin plugin (or the fork's bridge script) – see compatibility.md §B.
* Logout deletes both cookies; the Jellyfin access token itself is not revoked.

### 7.3 Overseerr / Seerr (`ssoOverseerr`, MVP)

Keys: `overseerrURL`, `overseerrToken` (API key, homepage use), `overseerrAuthType` (`auto` | `local` |
`jellyfin`), `overseerrFallbackUser`, `overseerrFallbackPassword` (encrypted).

* `auto` detection: `GET {overseerrURL}/api/v1/settings/public`; `mediaServerType` 2 (Jellyfin) or 3
  (Emby) -> `jellyfin`, otherwise `local`. Cached per request.
* **local** (password or Plex sign-in): `POST /api/v1/auth/local` `{"email": <Organizr user email>,
  "password": <password>}`, or `POST /api/v1/auth/plex` `{"authToken": <plex token>}` when a Plex token
  exists. If that fails and fallback credentials are set, retry `auth/local` with them.
* **jellyfin** (password sign-in): `POST /api/v1/auth/jellyfin` `{"username": <Organizr username>,
  "password": <password>}`; on failure the fallback account via `auth/local`.
* **OIDC sign-in with Seerr backed by Jellyfin** (fork): `POST /api/v1/auth/jellyfin/quickconnect/initiate`
  `{}` -> `{code, secret}`; approve with Jellyfin's API key as in §7.2; `POST
  /api/v1/auth/jellyfin/quickconnect/authenticate` `{"secret": ...}` (needs Seerr >= 3.4, else 404).
  OIDC sign-ins with `local` Seerr get no SSO.
* Result: the `connect.sid` cookie returned by Seerr, URL-decoded, is re-issued by the portal as
  `connect.sid` on the parent domain + portal host. Seerr on `requests.<domain>` then sees it.
* All Seerr calls send `X-Forwarded-For: <client IP>`.

### 7.4 Later targets

Ombi (`Auth` cookie; `/api/v1/Token` or `/api/v1/Token/plextoken`), Tautulli (`/auth/signin`, one cookie
per configured URL, path-scoped), Petio (`/api/login` or `/api/login/plex_login`), Komga (digest-auth
`GET /api/v2/users/me` returning header `X-Auth-Token`; optional master password for token-only logins;
gated by `ssoKomgaAuth`), Tautulli gated by `ssoTautulliAuth`. Each supports fallback credentials
where listed in settings.md.

## 8. Profile pictures (fork)

* `syncUserAvatars` (default true) enables picture sync; `syncUserAvatarsOverwrite` (default false)
  lets synced pictures replace hand-picked ones.
* Without overwrite, a user's picture is replaced only if it is empty, a Gravatar URL, a group default
  image, a previously synced picture, the IdP's own `picture` URL, or a local path whose file no longer
  exists.
* Sources: LDAP `thumbnailPhoto`/`jpegPhoto` at LDAP login; Entra -> Graph `GET /v1.0/me/photos/240x240/$value`
  (needs `User.Read`); other IdPs -> download the `picture` claim; if the IdP gave nothing and
  `syncUserAvatarsFromDirectory` is on with an LDAP backend, the directory photo looked up by the user's
  names (the name their directory link holds; a link that is the account's own user name is looked up by that
  whole name, since a link keeps only its first 200 characters).
* Stored as JPEG/PNG/GIF/WebP (max 5 MiB, type sniffed) under
  `plugins/images/userAvatars/<sha256(organizrHash + "|" + userId)>.<ext>`, and `users.image` set to that
  relative path plus `?v=<first 8 hex of md5(bytes)>`.
* Scheduled refresh (`avatarSyncCronEnabled`, cron `avatarSyncCronSchedule`, default `30 3 * * *`)
  re-reads every user's directory photo with the bind account.

## 9. Deliberate divergences recommended for HomePort (security)

1. Verify JWT signatures (§3) and OIDC ID tokens (§6.2).
2. Never return password hashes, 2FA secrets, Plex tokens, or secrets via the API.
3. Trust forwarded-IP headers only from configured proxies.
4. Server-side login rate limiting in addition to the client counter.
5. Require homepage-item permission on the image proxy.
6. Reject empty `group_id` and non-admin promotion to Admin.
7. **OIDC account linking.** Record `(provider, issuer, sub)` (for Entra: tenant id + `oid`) on first
   link and match only on that afterwards. Linking an existing account by username or email happens
   only on the *first* SSO sign-in for that account, only when the email/username comes from the
   configured tenant or issuer, and **never automatically for admin accounts (group <= 1)**: an admin
   links SSO from their profile after signing in another way, or another admin approves it. A
   username or email change at the IdP must never move a link to a different HomePort user.
   Automatic linking also only targets accounts whose username and email are trusted
   (`IdentifiersTrusted`): set when the directory or an import created the account, or when a full
   Admin (group 0) changes someone else's username or email. It is cleared when a user actually
   changes their own username or email, or a Co-Admin changes anyone's, since those need no proof.
   This is separate from `AuthSource`, which records where the account came from and never changes
   with edits (so a directory account stays one, and keeps signing in through the directory, after
   its owner edits their email). Accounts without trusted identifiers link SSO explicitly from their
   profile after signing in.
8. **Imported sessions are not trusted by default.** The importer does not carry over Organizr's
   `tokens` unless the admin explicitly opts in (and the import report recommends against it when the
   old host may have been compromised). Opted-in sessions keep their original expiry, are never
   extended, and are revoked if the user's group changes.
9. OIDC sign-ins honour the locked flag and disabled accounts like every other sign-in.
10. **Parent-domain cookies are a compatibility trade-off.** Cookies on `.<domain>` reach every app
    under that domain, and the script-readable `jellyfin_credentials` cookie can be read by any page
    there. HomePort sets these only when the matching feature is enabled, always marks its own session
    cookie `HttpOnly` + `Secure` on HTTPS, makes the cookie domain an explicit setting, and (with the
    built-in gate) should offer a host-only mode where each gated host gets its own short-lived cookie
    through a redirect handshake instead of sharing the portal session.
11. **Directory sign-ins never touch admin passwords.** After a successful directory (LDAP) sign-in, the local
    password hash is updated as §2.1 describes only for accounts in groups above Co-Admin (group id > 1); Admin and
    Co-Admin hashes are never synced from a directory sign-in, so admins keep their own local password. A directory
    sign-in reaches an Admin or Co-Admin account only when that account is a directory account and its primary
    directory link matches: same directory and the account's own user name (`ExternalLogins`: provider `ldap`,
    issuer = servers and base DN, subject = the normalised login name). Links are only made from the user name or when
    the directory creates the account, never from an email match, and an email match never updates the local password
    hash either. A directory name linked to one account never signs in to another account that merely shares it as a
    user name or email.
12. **SSO cookies for other apps follow the HomePort session.** `connect.sid` is set `HttpOnly`, unlike Organizr's
    script-readable copy: Seerr only reads it on its server, so no page under the parent domain needs to see it.
    `jellyfin_credentials` stays script-readable because the Jellyfin plugin reads it with `document.cookie`
    (compatibility.md §B). Both expire with the HomePort session the sign-in started (one day unless "remember me")
    instead of after `rememberMeDays`. Each sign-in that handles an app first deletes that app's cookie if the browser
    sent one, so a previous person's session never survives a sign-in whose SSO is skipped or fails, and a browser that
    sends them without a valid HomePort session (it ended without a sign-out) or while the feature is off gets them
    deleted.
    **Known limit (Organizr has it too):** once the browser uses Seerr, Seerr's rolling session sets its own host-only
    `connect.sid` on Seerr's host, which HomePort can't see or delete. Signing out of HomePort (or its session ending)
    therefore only ends Seerr access where the forward-auth gate protects Seerr's host; elsewhere Seerr stays signed in
    until its own session expires, so set Seerr's session lifetime short. HomePort doesn't work around this.
13. **The directory's TLS certificate is verified.** With LDAPS or StartTLS, HomePort checks the server's certificate
    (Organizr doesn't, §2.2): it must chain to a trusted CA and name the server HomePort connects to. For a directory
    whose certificate comes from a private CA (usual for Active Directory), an Admin uploads that CA on the sign-in
    settings page (`<DataPath>/certs/ldap-ca.pem`); the directory's certificate must then chain to it and only to it.
    The "check the server certificate" switch can only turn the check off where the platform's LDAP library allows a
    certificate callback (Windows); on Linux, the container image included, the check always happens.
14. **Built-in groups stay.** Organizr only refuses to delete Admin (0) and Guest (999); HomePort also refuses
    Co-Admin, Super User, Power User and User (1-4), because its own checks rely on those levels existing. It answers
    with Organizr's "not allowed" message, but only after the "still has users" check, so a group with members gets
    Organizr's answer. The default group can't be deleted either until another group is the default.
15. **The speed test can't be used anonymously.** Organizr serves its speed test files (download, upload, ping) to
    anyone, so a stranger could use the server to burn bandwidth. HomePort serves them under `/api/plugins/speedtest/`
    and only while the SpeedTest plugin is on, to a signed-in user within `SPEEDTEST-Auth-include`; the download and
    upload endpoints also need the `X-HomePort-Speedtest: 1` header its own page sends (another site can't add that
    header without a CORS preflight, which HomePort never approves).
16. **Browser origin checks instead of the form key.** HomePort doesn't issue Organizr's form key; a cookie-signed
    POST to a form-key route is refused only when the browser says it comes from another site (`Sec-Fetch-Site`
    `cross-site` or `same-site`, or an `Origin` that isn't HomePort's own). A request with neither header (a script or
    curl) isn't a cross-site browser request and passes. Browsers send these headers on cross-site POSTs, which matters
    because the Organizr-compatible cookie is `SameSite=None` over HTTPS. The API key works in place of the form key,
    as in Organizr.
17. **SSO app addresses only go to the people they're for.** Organizr's `/api/v2/launch` tells every caller, guests
    included, the URL of each SSO app (Tautulli, Overseerr/Seerr, Petio, Ombi, Komga, Jellyfin) and whether its API
    token is stored, even with that SSO switched off. HomePort sends them only to a caller the SSO is on for (and
    within its group setting, where it has one); everyone else gets `false`, so internal addresses don't leak.
18. **Nobody can be the stale-cookie guest.** Forward auth reports a guest with an invalid session cookie as
    `guest@guest.com`, as Organizr does. HomePort refuses that address (in any case) when an account is created or its
    email changed, doesn't store it from a directory, single sign-on or an import, and clears it at startup from
    accounts that already had it (with an audit entry), so `X-Organizr-Email` never makes such a guest look like a real
    person.
19. **Sign-in names find one account, and the directory checks that account's own name.** Besides the user name,
    the password sign-in takes an account's principal name or any of its email addresses (HomePort's identity
    attributes, docs/development.md "Identity attributes"), but only when exactly one account has it; otherwise the
    sign-in fails like an unknown name. Once the typed name found an account, the directory bind uses that account's
    user name with the configured prefix and suffix, so a different directory person whose sign-in name happens to be
    the account's email no longer gets into it (Organizr signed them in, §2.1). `X-Organizr-User` and
    `X-Organizr-Email` keep meaning the user name and the primary email.
20. **An old directory password doesn't outlive its change.** Organizr's `both` falls back to the local hash whenever
    the directory doesn't accept a password, so a changed or revoked directory password keeps working in Organizr
    (§2.1). HomePort records whether the stored hash is the copy a directory sign-in saved or a password someone set on
    purpose (a reset by an Admin or with `admin set-password`, a password change or reset link, a password chosen at
    registration or account creation). When the directory is reachable and refuses the password, a directory copy
    doesn't sign the person in (audited `signin.stale-password-refused`); it only stands in while the directory can't
    be reached. A password set on purpose keeps working, and a directory sign-in never replaces it. A hash from before
    HomePort recorded this, or imported from Organizr, counts as a directory copy below Co-Admin, unless the audit log
    shows it was set on purpose since the last import, when the account is a directory account, has signed in through
    the directory, or was imported and the directory has its name (checked with the lookup account when the base DN is
    the domain root; otherwise every imported account counts). An earlier set isn't trusted for a directory or
    imported account with two-factor sign-in (or one turned off or reset since), where an abandoned directory sign-in
    could have saved a copy without a trace. What the audit log shows is recorded at startup, so it survives log retention, and a
    local account's own password is recorded as such before the account is first linked to the directory. For an
    account that should never use the directory, choose **Make local** on Admin > Users. The last active Admin is never
    locked out by this (`ldap.lastAdminKept`). A promotion to Co-Admin or Admin doesn't keep a copy either, linked or
    not: an account the directory signs in loses it, any other has to get a new password (or Link to directory) first,
    and a single sign-on mapping that promotes someone removes it.
Each divergence must be listed in HomePort's compatibility notes and covered by a parity test that
expects the *documented* difference.
