# API contracts: authentication, sessions, forward-auth, OIDC

Conventions (envelope, identity resolution, FK, error table) are in [index.md](index.md).
Background on tokens/cookies/backends/SSO is in [../auth-and-sso.md](../auth-and-sso.md); this
file only fixes the wire contracts.

---

## POST /api/v2/login

Signs a user in and issues the session cookie.

* **Auth:** none. **FK:** not checked (route never runs the form-key check).
* **Body:** form-encoded or JSON (see index). All fields optional at the HTTP level.

| Field | Type | Meaning |
|---|---|---|
| `username` | string | Username **or** email. Lower-cased before use unless config `authBackend` contains `emby`. |
| `password` | string | Plain password. |
| `remember` | any | If the field is **present** (any value), the session lasts `rememberMeDays` days (default 7); otherwise 1 day. The UI only sends it when the box is ticked. |
| `tfaCode` | string | TOTP code when 2FA is enabled for the account. |
| `loginAttempts` | int | Client-side failed-attempt counter (the server trusts it; see lockout). |
| `oAuth` | string | A plex.tv auth token (Plex OAuth sign-in). |
| `oAuthType` | string | `plex` is the only supported value. |
| `bypass` | any | Presence disables the local-network bypass for this request. |
| `formKey`, `output` | — | Ignored by this route. |

### Processing order (observable behaviour)

1. **Lockout gate.** If `loginAttempts` > config `loginAttempts` (default 5) **or** the request carries a
   `lockout` cookie: respond **403** `"User is locked out"` and (re)set cookie `lockout`
   (value = config `loginLockout`, lifetime `loginLockout` milliseconds, default 60000).
2. **Local bypass.** If config `bypassLoginForLocal` is true, `localLoginUserId` is set, the client IP is
   in a local range (see auth-and-sso.md), and the body contains none of `bypass`, `username`, `oAuth`:
   sign in as user id `localLoginUserId` with no credentials (skip to step 7).
3. **Auth proxy.** If `authProxyEnabled` and at least one of `authProxyHeaderName` /
   `authProxyHeaderNameEmail` is configured and `authProxyWhitelist` is non-empty, and the request
   carries one of those headers: the **direct peer address** (`REMOTE_ADDR`, not X-Forwarded-For) must
   fall in `authProxyWhitelist` (single IPv4 or CIDR). If it does, the username header value (or the
   email header value if no username header) becomes the identity, the password check is skipped,
   2FA is skipped, and the email header (if any) is used as email when auto-creating.
4. **Plex OAuth** (`oAuth` present): requires `plexoAuth` true, else **422** `"Plex oAuth is not setup"`.
   The token is checked against plex.tv (account endpoint). The Plex user is accepted if they are the
   configured `plexAdmin` (username or email, case-insensitive) or appear in the server owner's Plex
   friends list (and, when `plexStrictFriends`, share the server whose machine id is `plexID`). A
   non-script-readable cookie `oAuth=true` (HttpOnly on HTTPS) is set for `rememberMeDays`. Any other `oAuthType` returns the
   default envelope (200, success, no cookie) without signing in (quirk).
5. **Password check** by `authType` (see auth-and-sso.md "Backends"): `internal` = bcrypt check of the
   DB row found by username-or-email (case-insensitive); `external` = backend only; `both` = backend
   first, then the internal bcrypt check if the backend said no.
6. **Failure:** if `loginAttempts` >= config `loginAttempts`: **403** `"User is locked out"` and set the
   `lockout` cookie as in step 1; else **401** `"User credentials incorrect"`.
7. **Success, user exists** (matched by username or email, case-insensitive):
   * if a password was supplied and does not match the stored hash, the stored hash is replaced with
     a bcrypt hash of the supplied password (keeps the local copy in sync with LDAP etc.);
   * if a Plex token came back and differs from `users.plex_token`, it is stored;
   * **2FA:** if the user has 2FA (`auth_service` = `google::<secret>`), unless skipped (config
     `ignoreTFALocal` and client is local; `ignoreTFAIfPlexOAuth` and Plex OAuth was used; auth proxy):
     no `tfaCode` → **422**, `result: "warning"`, `message: "2FA Code Needed"`; wrong code → **422**
     `"Wrong 2FA"`;
   * profile picture sync from the backend (LDAP photo) if allowed (fork, see auth-and-sso.md);
   * a token is created and the session cookie set (see auth-and-sso.md "Session token");
   * SSO cookies for downstream apps are set (Plex/Ombi/Tautulli/Jellyfin/Overseerr/Petio/Komga as
     enabled);
   * **200**, `result: success`, `message: null`, `data: null`.
8. **Success, user unknown** (backend accepted, no local row): a local user is created with the
   default group (group row with `default = 1`), password = bcrypt of the supplied password (or a random
   string for token-only logins), email from the backend (LDAP `mail`, Plex email, auth-proxy email
   header) or a random `<10 chars>@placeholder.eml`; a welcome email is sent if the mailer plugin is
   enabled; token + cookie are issued with lifetime `rememberMeDays` (regardless of `remember`).
   Response **200** success. Creation errors come from user validation (**409**, see users-groups.md).
9. Token creation failure: **500** `"Token creation error"`.

The UI reacts to: 401/403 (shows message, lockout UI on 403) and 422 (shows the 2FA field).

---

## GET /api/v2/logout

* **Auth:** none. **Body:** none.
* **Effects:** deletes the current token row (if a session cookie identified one); sends deletion
  `Set-Cookie` headers (each twice: parent-domain and exact-host variants, see cookie rules) for:
  `organizr_token_<uuid>`, `mpt`, `Auth`, `oAuth`, `connect.sid`, `petio_jwt`, every request cookie whose
  name contains `tautulli`, every request cookie whose name contains `user-`, `jellyfin_credentials`,
  `komga_token` (and calls Komga's logout API first if that cookie exists); issues a fresh
  `organizr_user_uuid` cookie.
* Does **not** sign the user out of the OIDC provider and does not revoke Jellyfin/Seerr sessions
  server-side.
* **Response:** 200, success, `data: null`.

---

## Forward-auth

Routes under `/api/v2/auth/...`.

Used by reverse proxies (nginx `auth_request`, Traefik ForwardAuth, Caddy forward_auth) to decide
whether the browser behind a request may reach a protected app.

### Routes (all HTTP methods accepted)

| Pattern | Notes |
|---|---|
| `/api/v2/auth` | group defaults to **0**. |
| `/api/v2/auth/{group}` | Main form. Trailing slash optional. |
| `/api/v2/auth/{group}/{type}` | `type` = list mode (below); `ips` defaults to `192.0.0.0`. |
| `/api/v2/auth/{group}/{type}/{ips}` | `ips` = comma-separated IPv4 list (or hostnames). |
| `/api/v2/organizr-auth[...]` | Identical alias of the above. |
| `/api/v2/auth-{group}` | Legacy alias; also what `?group=` requests are rewritten to. |

When `type` is omitted it defaults to `deny` with `ips` = `192.0.0.0` (i.e. an effectively inert
blacklist). Query parameters `whitelist=<ips>` and `blacklist=<ips>` are also honoured on every form.

### Inputs

| Input | Meaning |
|---|---|
| `{group}` | Numeric = maximum group id allowed (0 Admin ... 999 Guest). Non-numeric = a **tab name**: the `group_id` of the first tab whose name matches (SQL `LIKE '%name%'`, case-insensitive) is used, or 0 if none matches. |
| `{type}` | `whitelist`, `white`, `w`, `wl`, `allow` -> `ips` is an allow-list. `blacklist`, `black`, `b`, `bl`, `deny` -> `ips` is a deny-list. Anything else -> **401** `"<type> is not a valid type"` (data null). |
| `{ips}` | Comma-separated. Entries not starting with a digit are resolved via DNS (A record). Exact string match only (no CIDR). |
| Session cookie | `organizr_token_<uuid>` forwarded by the proxy. |
| API key | `Token` header / `apikey` query (level 0). |
| Client IP | First present of `Client-IP`, `X-Forwarded-For` (first element), `X-Forwarded`, `Forwarded-For`, `Forwarded`, then the peer address. |
| `X-Forwarded-Server`, `X-Forwarded-Host`, `X-Forwarded-Uri`, `X-Forwarded-Proto` | Traefik redirect mode only (below). |

### Decision (in this order)

1. Organizr not installed (no config file): **401** `"Organizr is not setup or an error occurred"`.
2. Allow-list contains client IP -> **200** `"User is whitelisted"` (no identity headers set).
3. Deny-list contains client IP -> **401** `"User is blacklisted"`.
4. If caller level <= `{group}` **and** the user is not locked (`users.locked` != 1) -> **200**
   `"User is authorized"` with headers:
   * `X-Organizr-User: <username>` (`Guest` for guests, `Organizr API` for API-key callers)
   * `X-Organizr-Email: <email>` (empty for guests/API)
   * `X-Organizr-Group: <group id number>`
5. Otherwise -> **401** `"User is not Authorized or User is locked"`.
   *Traefik mode:* if request header `X-Forwarded-Server` equals `traefik` or config `traefikAuthEnable`
   is true, the denial is instead an **empty-body 401** with `Location: <base>?return=<proto>://<host><uri>`
   (base = `traefikDomainOverride` or Organizr's own URL; `?return=` only when the three
   `X-Forwarded-*` headers are present).

Body for steps 2-5 (JSON envelope):

```json
{"response":{"result":"success","message":"User is authorized",
 "data":{"user":"alice","group":4,"email":"alice@example.com","user_ip":"10.0.0.5",
         "requested_group":4,"uuid":"<organizr_user_uuid cookie or n/a>"}}}
```

`group` is the caller's group id; `requested_group` the resolved threshold. For guests `user` is
`Guest`, `group` 999. A stale/invalid cookie is ignored (caller treated as Guest) and the response
also deletes it; in that case Organizr reports the email as `guest@guest.com` (in `data.email`;
identity headers are only sent on success).

Examples: `/api/v2/auth/1` admits Admin and Co-Admin; `/api/v2/auth/4` admits groups 0-4;
`/api/v2/auth/999` admits everyone (still returns identity headers when signed in);
`/api/v2/auth/0/whitelist/10.0.0.2,10.0.0.3` admits those IPs or an Admin.

### Legacy forms

* `GET /api/?v1/auth&group=N` -> 302 to `v2/auth?group=N`.
* Any `/api/v2/...?...group=X...` request is internally rewritten to `auth-<everything after "group=">`.
  With `?group=N` as the only parameter this behaves like `/auth/N`. With further parameters after
  it the behaviour is **unverified** (the extra text becomes part of the group value). HomePort
  should treat `?group=N` (first `group` query value) as `{group}`.

---

## GET /api/v2/token/me

* **Auth:** none. Returns `data` = the resolved **user object** for the caller (guest object if not
  signed in). 200 success.

### User object (also used in `/launch` and token validation)

| Field | Type | Notes |
|---|---|---|
| `token` | string/null | The caller's JWT. |
| `tokenDate` | object/null | Issued-at. Organizr serialises a date object: `{"date":"YYYY-MM-DD HH:MM:SS.uuuuuu","timezone_type":1,"timezone":"+00:00"}` (unverified exact shape). |
| `tokenExpire` | object/null | Expiry, same shape. |
| `username` | string | `Guest` / `Organizr API` for non-users. |
| `uid` | string | Random 5-char value per request (meaningless). |
| `group` | string | Group name (from DB, falls back to token claim). |
| `groupID` | int | Group id (from DB). |
| `email` | string/null | |
| `image` | string | Avatar URL/path. |
| `userID` | int/null | `users.id`. |
| `loggedin` | bool | |
| `locked` | int/bool | 1 when lock screen engaged. |
| `tokenList` | array/null | Caller's unexpired sessions: `{token, ip, id, expires, created}`. |
| `authService` | string | `internal`, or `google` when TOTP 2FA is enabled. |

Guest object: `token/tokenDate/tokenExpire/email/userID/tokenList/authService` null,
`username` `Guest`, `group`/`groupID` from the group row with id 999, `image` that group's image,
`loggedin` false, `locked` false. API-key caller without cookie: same but `username`
`Organizr API`, `group` `Admin`, `groupID` 0.

## POST /api/v2/token/validate

* **Auth:** 999 (anyone). **Input:** request parameter `Token` (query string or form field; JSON
  body not read).
* Valid and present in the session table -> **200** `"Token is valid"`, `data` = user object for
  that token. Not parseable/expired -> **403** `"Token was invalid"`, `data: false`. Parseable but
  revoked/unknown -> **403** `"Token was not in approved list"`. If user-agent/IP matching is enabled
  and fails -> 200 with `data: false` (quirk).

## DELETE /api/v2/token/{id}

* **Auth:** 998. Deletes the session row with that `tokens.id` **only if it belongs to the caller**.
* Always **204** `"Token revoked"` (also when nothing matched). Missing id -> 422.

---

## OIDC (fork-extended)

State between `authorize` and `callback` is kept server-side in a PHP session (cookie `PHPSESSID`,
lifetime 600 s, path `/`, HttpOnly, SameSite=Lax, Secure only when the PHP server itself sees HTTPS).
HomePort may use any state store but must survive the cross-site top-level redirect from the IdP
(SameSite=Lax is sufficient).

### GET /api/v2/oidc/providers

* **Auth:** none. **200**; `data` = object keyed by provider id (`entra`, `authentik`, `keycloak`,
  `pocketid`, `zitadel`, `synology`) for each **enabled** provider: `{"name": "<display name>",
  "enabled": true}`. When none are enabled (or `oidcEnabled` is false) `data` is an empty JSON array `[]`.

### GET /api/v2/oidc/{provider}/authorize

* **Auth:** none.
* Errors (JSON envelope): `oidcEnabled` false -> **403** `"OIDC is not enabled"`; provider not enabled
  -> **404** `"Provider not enabled: <p>"`; discovery/authorization endpoint unavailable -> **500**
  `"Failed to generate authorization URL"`, or the HTML error page (HTTP 200) when the caller accepts `text/html`.
* Success: **302** to the IdP `authorization_endpoint` with query: `response_type=code`, `client_id`,
  `redirect_uri` (= `<organizr base URL>api/v2/oidc/<provider>/callback`), `scope` (config scopes with
  commas turned into spaces), `state` (32 hex chars), `nonce` (32 hex chars), `code_challenge`
  (S256 of a 64-hex-char verifier, base64url, no padding), `code_challenge_method=S256`.

### GET /api/v2/oidc/{provider}/callback

* **Auth:** none. **Query:** `code`, `state`, or `error` + `error_description`.
* Success: session cookie (and SSO cookies) set, **302** `Location: <organizr base URL>` (scheme
  from `X-Forwarded-Proto`/HTTPS, host, path up to `/api`).
* Failure: an HTML error page (HTTP **200**) with the message and a link back to the base URL.
  Messages: IdP error -> HomePort's own words for each standard code, with the provider's name and a line for Admins
  (the error and its `error_description` come from the address, so they only go to the log); missing code/state ->
  `Missing code or state parameter`; state missing/reused -> "already used or session ended";
  state older than 10 min -> "took longer than 10 minutes"; state/provider mismatch -> `Invalid or
  expired state parameter`; token exchange failure -> descriptive text (expired client secret,
  rejected client id/secret, or HomePort's own words for the code; the provider's text is in the log); no user
  info -> `Failed to get user information`; nonce mismatch -> `Invalid nonce`; user not linkable and
  auto-create off, or DB error -> `Failed to create or link user`.
* Full flow semantics (claims, linking, groups, avatars, Jellyfin/Seerr SSO): auth-and-sso.md.

### GET /api/v2/oidc/{provider}/test

Documented in [settings.md](settings.md#oidc-test).
