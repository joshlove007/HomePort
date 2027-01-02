# Admin API

HomePort's own API for setting it up and running it, at `/api/admin/v1`: for scripts, and for AI agents doing the setup
for you. It's separate from the Organizr-compatible API under `/api/v2` ([api-tokens.md](api-tokens.md)), which stays
as it is for Organizr's scripts and apps.

- Plain JSON (camelCase, times in UTC ISO 8601), real status codes, [problem details](#errors) for every error.
- An [API token](#authentication) acting only within its [scopes](#scopes), or an Admin's session.
- [ETags](#etags) so an agent never overwrites a change it didn't see, [`Idempotency-Key`](#idempotency) for retries.
- An [OpenAPI document](#openapi) at `/openapi/v1.json`.
- A [setup token](#setup-token) so a fresh install can be set up without a browser.

This page covers the foundation (authentication, scopes, errors, concurrency, the setup token, tokens, the overview and
diagnostics), [tabs, categories and groups](#tabs-categories-and-groups), [people](#people-and-groups), the
[homepage](#homepage), [announcements](#announcements), [settings by area](#settings), the [gate](#gate), and [plans](#plans), which an Admin
[approves](#approving-an-agents-plan). [Items by your own id, and Rigging's status
token](#items-by-your-own-id-and-riggings-status-token) are agreed but not built yet.
More are listed in the OpenAPI document as they're added.

## Agents

Telling an AI agent "set up HomePort for me" is the point of this API. What keeps it safe:

- **An agent gets its own token**, named after it and you ("Claude Code on my-pc for alex"), for 7 days by default
  and at most 30, with only the scopes the job needs. Make it on *Admin > API tokens > For an AI agent*, with
  [`admin create-token`](#on-the-server-admin-create-token) on the server, or with the [setup call](#setup-token).
- **A token never makes a token.** There is no API route for it, and the code that makes tokens refuses any call made
  with one. A token can revoke itself, nothing more.
- **A service integration** such as Rigging (the suite's wiring service) gets the same kind of token, "Rigging on nas
  for alex", limited to its own items: it may only change the tabs and gated apps it owns ([Owners](#owners)).
- **Changes can wait for you.** An agent can [make a plan](#plans) instead of changing things: it applies only when
  you approve it on `/admin/plans/{id}`, seeing every change, and a High-risk plan (anything that shows a tab to more
  people or lets more people through the gate, for example) asks you to
  [confirm it's you](sso.md#confirming-sensitive-actions). Without a plan, High-risk
  changes need the interim [`admin:high`](#adminhigh) scope, which only you can put on a token, confirming it's you,
  for at most 24 hours.
- **Secrets are write-only.** No response, error, diagnostics bundle or log line contains a secret's value.
- **Everything is audited** with the token that did it ([Audit](#audit)).

## Authentication

Send an API token in the `Authorization` header:

```bash
printf 'header = "Authorization: Bearer %s"\n' "$(cat ~/.homeport/token)" |
  curl --config - https://homeport.example.com/api/admin/v1/overview
```

(`printf` is a shell builtin, so the token reaches curl on standard input instead of its command line, where other
users of the machine could read it. The examples below write this as `hp_curl`:
`hp_curl() { printf 'header = "Authorization: Bearer %s"\n' "$(cat ~/.homeport/token)" | curl --config - "$@"; }`.)

- Only `Authorization: Bearer hp_...` works here. Organizr's `Token` header, `?apikey=` and the install-wide Organizr
  API key don't: they can't be scoped or named.
- A request that says `Authorization: Bearer` is judged by the token alone, even if it also carries a session cookie;
  without a token after it, it's refused.
- A token works while it hasn't ended or been revoked, its Admin can still sign in (an Admin, not locked or disabled),
  and the request comes from one of its networks, if it has any. It acts with its Admin's rights, never more, and only
  within its scopes.
- 10 refused tokens from one address in 15 minutes and every token from that address is refused for a while (shared
  with `/api/v2`).
- An **Admin's or Co-Admin's session** (the browser cookie) works too, at its level. Writes with a session also need the
  antiforgery token in the `RequestVerificationToken` header; scripts and agents use a token instead.

## Scopes

| Scope | Allows |
| --- | --- |
| `read` | Every read: the overview, diagnostics, tabs, categories, groups, settings and the other resources, the OpenAPI document. Never a secret's value. |
| `audit:read` | The audit log (names, addresses, actions). |
| `config:plan` | Make and read config plans, never apply them. A plan made by a token without `config:apply` always waits for a person's approval, even when every step is Normal risk. |
| `config:apply` | Normal-risk changes: tabs, categories, homepage widgets, portal, announcements, plugins. |
| `users` | People and groups: create, edit, lock, sessions, links. |
| `gate:read`, `gate:write` | The built-in gate: its apps, health, settings and import ([below](#gate)). Changing who gets in is High risk. |
| `secrets:write` | Set secret values directly. They can never be read back. |
| `backups` | Backups and exports. |
| `certificates:read` | HomePort's [certificates](#certificates): names, dates, issuer and state, never a private key. `read` doesn't include it. |
| `certificates:write` | Get certificates for HomePort and remove its own. Only for Rigging's service token, and only an Admin on the API tokens page gives it, confirming it's them. |
| `signin:write` | Change [how people sign in](#how-people-sign-in): the sign-in page, the directory, single sign-on, recovery. Only for a script's token, and only its Admin gives it, on the API tokens page with a second step. No token has it unless somebody ticked it. |
| `address:write` | Change [HomePort's address and network settings](#address-and-network) directly. Only for a script's token that has `read` and `admin:high` too, and only its Admin gives it, on the API tokens page with a second step. |
| `logbook:write` | Sending [Logbook events](logbook-events.md): only Rigging's or SHIP's service token, on its own, and only on the Logbook routes (a year at most). |
| `admin:high` | High-risk changes without a plan approval. See [below](#adminhigh). |

The "For an AI agent" form, `admin create-token --agent` and the setup call all start an agent token with `read` and
`config:plan` when no scopes are named: the agent proposes, and you approve every change in Admin > Access > **Agent
plans**. `config:apply` ("Make everyday changes without asking") has to be asked for: one more tick on the form, or
named in `--scopes` or the setup call's `scopes`. An agent token only gets the scopes above,
never `/api/v2`'s (`admin`, `config:write`, ...). A script token may have both kinds.

No scope lets a token make or change tokens (except revoking itself), read a secret's value or the Organizr API key, or
approve anything: plans are approved by an Admin in HomePort (or `admin` on the server), never by a token, whatever its
scopes (`admin:high` included).

### Plans and approval

A config plan is a proposed set of changes that applies as a whole. It needs a person's approval before it applies
when either is true, decided when it's made:

- it was made by a **plan-only token**, one with `config:plan` but not `config:apply` (Rigging's, for example): then
  every step waits for approval, Normal-risk ones such as tabs too;
- any step is **High risk**, whoever made it.

The plan records who made it (`createdByTokenId`, through what) and whether it was plan-only. In this version an
Admin approves every plan, whatever its risk; [Plans](#plans) has the routes.

### Owners

Tabs and gated apps have an **owner**: `homeport` (people in HomePort, the default), `rigging`, `ship` or `external`, and an
`ownerRef`, the owner's own id for it (a Rigging app id). A token can be limited to one owner (`ownerScope`); a
**service token** always is:

- it may only change, delete, reorder or plan changes to items of that owner (tabs, categories, gated apps). Anything
  else, HomePort's own items included, is `403` `owner.not-yours`;
- what it creates belongs to that owner; `owner` itself is never something a request sets;
- it may set `ownerRef`, its own id for an item (a Rigging app id), on what it creates and on its own items: tabs,
  categories and gated apps (`PATCH /gate/apps/{id}`, and per app in an import). At most 100 printable characters,
  trimmed; `""` or `null` clears it. Any other caller sending `ownerRef` (a token without an owner, a person) gets `422`
  `owner.ref-needs-owner`;
- it never gets `admin:high`. Rigging's can be allowed to [apply without approval](#apply-without-approval).

Categories have an owner and `ownerRef` too, so Rigging can add a category of its own and put its tabs in it.

Make one on *Admin > API tokens > For an AI agent*, choosing *A service integration* and its owner, or with
`admin create-token --for <you> --service "Rigging on nas" --owns rigging` (default scopes `read,config:plan`, 90
days).

Every endpoint names the scope it needs (OpenAPI: `x-homeport-scope`) and its risk (`x-homeport-risk`, `Normal` or
`High`). A token without the scope gets `403` with code `auth.scope`; a High endpoint without `admin:high`, `403`
`auth.high-risk`. Each refusal is in the audit log (`api.refused`).

### Apply without approval

One-click wiring for Rigging: an Admin can turn on **Apply without approval** for Rigging's service token (kind
service, owner `rigging`, with `config:plan` or `config:apply`) on its *Admin > API tokens* page,
[confirming it's them](sso.md#confirming-sensitive-actions). Not for a token that never expires. Never through the API, `admin` or the setup call. Only the Admin the token acts for turns it on; any Admin turns it
off. The token's resource shows `trustedSince` (`GET /tokens/{id}`).

While it's on, these work for the token on **its own** items, High-risk changes included:

- `POST`, `PATCH`, `DELETE /tabs` and `PUT /tabs/by-name/{name}`, and `POST`, `PATCH`, `DELETE /categories`, without
  `config:apply`;
- `PATCH`, `DELETE /gate/apps/{id}` and `POST /gate/import`, which still need `gate:write`: new apps, who gets in
  (making an app public included), the upstream and identity headers.

Still refused for High-risk changes, so use a plan:

- the gate-wide settings: `PUT /gate/settings` and an import's `lanNetworks` (`auth.high-risk`);
- an app, before or after the change, that gets HomePort's cookie (only an Admin turns that on) or uses a local
  backend, or whose host is on the Forward auth page's list, is Jellyfin's sign-on host, has a Dock pairing, or a tab
  address with variables could open it (`auth.high-risk`);
- a new host name, or a changed one, unless it's under the app domain, the cookie domain or `PublicUrl`'s own host, and
  isn't one of HomePort's `AdditionalHosts` or a host someone else's tab could open (`auth.high-risk`);
- bringing back a tab's Dock pairing, or showing a tab with an active pairing to more people (`auth.high-risk`); and
  for a token without `config:apply`, setting a tab address with [variables](spec/api/tabs.md#url-variables) or showing
  such a tab to more people, switching off (turning the tab off included) or deleting a tab's Dock pairing
  (`auth.high-risk`), or deleting a category that holds tabs that aren't Rigging's (`owner.not-yours`);
- anything else that isn't Rigging's (`owner.not-yours`);
- tab and category order, homepage, announcements, and every other area, which keep needing their scopes.

Trust only waives approval. What `gate:write` already allows without it (turning an app off or deleting it, TLS
verification, maintenance) works as before. Turning trust off also stops requests already on their way.

Each change is audited as usual, plus `apitoken.trusted-apply`, which raises the "Change without approval" security
alert. A restore turns it off.

One thing to weigh before turning it on: apps the token adds under your cookie domain get what every app there gets,
including the sign-in cookies HomePort shares for single sign-on (the Plex token `mpt`, Seerr's `connect.sid`). So a
stolen token could put a site there that collects them. It also chooses each app's upstream, so it could publish a
service on your network under a new name without the sign-in another app puts in front of it.

One thing HomePort can't check: if another proxy protects a name under your domain with forward auth that isn't listed
on the Forward auth page and has no app here, a trusted token can add one, and `app=auto` then follows that app's rules.
List such names there (or don't turn this on).

Rigging can simply try the direct call and fall back to a plan when it's refused (`auth.scope` or `auth.high-risk`).

### admin:high

The interim scope for High-risk changes, until plans with approval replace it:

- Only made on *Admin > API tokens*, by the Admin it's for, who
  [confirms it's them](sso.md#confirming-sensitive-actions).
- Never by a token, the setup call or `admin create-token`.
- Ends 24 hours after it's made, at the latest.
- Audited as `apitoken.create-high` ("HIGH RISK ...") and raised as a "protection off" security alert, so nobody makes
  one quietly. **Extend** on the same page gives it another 24 hours, again only to its Admin and confirmed again
  (`apitoken.extend-high`, with the same alert).

## Errors

Every error is [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details, `application/problem+json`:

```json
{
  "type": "https://github.com/joshlove007/HomePort/blob/main/docs/admin-api.md#errors",
  "title": "This token doesn't have the read scope.",
  "status": 403,
  "code": "auth.scope",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

- `code` is stable; match on it. `title` is for people and may change. So is `detail`, which only the codes that mention it have.
- `422` answers may carry `errors`, messages per field (`{"days": ["..."]}`).
- Values you sent are never repeated back.

| Code | Status | Meaning |
| --- | --- | --- |
| `auth.required` | 401 | No token and no session. |
| `auth.token-revoked` | 401 | The token is genuine, but was revoked (also when it has expired since). |
| `auth.token-expired` | 401 | The token is genuine, but has expired. |
| `auth.token-refused` | 401 | Any other refused token: unknown, not allowed from this address, its Admin can't sign in, or too many refused tokens from this address. The [Logbook routes](logbook-events.md) answer this for the two above as well. |
| `auth.scope` | 403 | The token lacks the endpoint's scope. |
| `auth.high-risk` | 403 | A High-risk endpoint or change needs `admin:high`. |
| `auth.level` | 403 | The session's group is too low (some endpoints are Admins only). |
| `auth.antiforgery` | 403 | A write with a session cookie but no antiforgery header. |
| `owner.not-yours` | 403 | A token limited to one owner reached for someone else's item ([Owners](#owners)). |
| `request.invalid` | 400 | The body or a query value couldn't be read (not JSON, or a value of the wrong kind). |
| `not-found`, `*.not-found` | 404 | No such route or resource. |
| `request.timeout` | 408 | The body took longer than 30 seconds to arrive. Nothing was changed: send the request again. |
| `conflict` | 409 | The change clashes with what's there (a name already taken, say). |
| `precondition-failed` | 412 | [`If-Match`](#etags) doesn't match: read again. |
| `precondition-required` | 428 | The change needs [`If-Match`](#etags), and it was missing or `*`. |
| `request.too-large` | 413 | The body is too large. |
| `request.media-type` | 415 | The body isn't marked as JSON: send `Content-Type: application/json`. |
| `validation`, `*.invalid-<field>` | 422 | A value isn't valid. |
| `rate-limited` | 429 | Too many requests: wait `Retry-After` seconds. |
| `server-error` | 500 | Something failed in HomePort. Nothing about it is in the answer; an Admin can read the [diagnostics](#overview-and-diagnostics). |

A change is made for its caller as they are when it's saved. HomePort checks the token (or the session) when the request
arrives and again in the same write that makes the change, so any `401`, `auth.scope` or `auth.level` above can also be the
answer to a request that was already under way. Nothing was changed then, and an [idempotency key](#idempotency) doesn't
keep that answer.

## ETags

Every single resource answers with an `ETag`. Send it back in `If-Match` with `PUT`, `PATCH` or `DELETE`; if the
resource changed meanwhile, the answer is `412` with code `precondition-failed`, and the current ETag in the `ETag`
header and the body's `etag`. Read it again, check your change still makes sense, and retry with the new ETag.
`If-Match` is optional (a missing or empty one means "no check"), but agents should always send it. Where it's required
([settings](#settings), for example), the answer without it is `428`.

```bash
# A GET that prints only the headers (the API answers GET, not HEAD).
etag=$(hp_curl -s -D - -o /dev/null https://homeport.example.com/api/admin/v1/tokens/12 | sed -n 's/^etag: //Ip' | tr -d '\r')
hp_curl -X DELETE -H "If-Match: $etag" https://homeport.example.com/api/admin/v1/tokens/12
```

## Idempotency

`POST`s that create something or start an action take an `Idempotency-Key` header (1 to 100 printable characters; a
UUID is ideal). HomePort keeps the key, the request and the answer for 24 hours, per token:

- the same key with the same request gets the first answer again, marked `Idempotency-Replayed: true`, and nothing
  runs twice;
- the same key with a different request is `422` `idempotency.key-reused`;
- while the first request is still running, `409` `idempotency.in-progress`;
- the answer is stored before it's sent, and the change's own commit marks the key used, so a dropped connection or a
  failure after the change never makes it twice: if the change was made but its answer was lost (HomePort failed
  right after it), the retry gets `409` `idempotency.answer-lost`, and should read what it changed;
- answers of `5xx` aren't kept, so a retry of a request that changed nothing runs again.

Answers that carry a secret (a new token, for example) are never stored, so those endpoints don't take the header.
Writes by natural key (`PUT .../by-name/...`) are idempotent anyway.

## Rate limits

Per token (or per person for a session):

| | Limit |
| --- | --- |
| Reads (`GET`) | 300 per minute |
| Writes | 60 per minute |
| The setup call | 5 per 15 minutes per address |
| Refused tokens | 10 per 15 minutes per address, then every token from it is refused for a while |

Over the limit: `429` with `Retry-After` and code `rate-limited`. Calls refused for a scope or level count too, so a
token can't probe the API faster than it could use it. The [Logbook routes](logbook-events.md) have their own limit
per token instead: a burst of 300, refilled at 5 a second.

## Setup token

A fresh install has no Admin. To let an agent (or a script) set it up without a browser, HomePort makes a **setup
token** at startup while no Admin exists:

```text
HomePort has no Admin yet. Setup token (single use, valid until 06:30 UTC): hps_Q2xh... It's also in /config/setup-token.
Use it with POST /api/admin/v1/setup (see docs/admin-api.md), or run: docker exec -it 0123456789ab dotnet HomePort.Web.dll admin create-admin <user>
```

- It works **once**: the first successful setup ends it for good. A refused setup (a weak password, say) leaves it for
  the next try.
- It works for **60 minutes**. A restart while there's still no Admin makes a new one (and replaces the file).
- It only works on `POST /api/admin/v1/setup` and on the first-run card of a fresh install's sign-in page (which makes
  the first Admin with it and signs them in; same checks, and wrong tokens there count towards the sign-in lockout for
  that address), and only **while no Admin exists**: once there is one, however it was made (`admin create-admin`, an
  import), setup is closed.
- Only from **loopback and private addresses** (10/8, 172.16/12, 192.168/16, fc00::/7, link-local) by default, so an
  install reachable from the internet can't be claimed from outside. `HomePort__Setup__AllowFrom__0=100.64.0.0/10`
  adds a network. Through a reverse proxy, HomePort judges the client's address, so the proxy must be in
  `HomePort__TrustedProxyNetworks` ([development.md](development.md#bootstrap-settings)) and **must** send
  `X-Forwarded-For`. A request forwarded by a proxy HomePort doesn't trust, or by one that shows it's a proxy
  (`Forwarded`, `Via`, `X-Real-IP`, `X-Forwarded-Proto`/`-Host`) without naming its client, is refused
  (`setup.address`), since its address is only the proxy's. A call with no proxy header at all is taken as coming from
  the address it arrives from (on a Docker host, a call to `localhost` arrives from the container network's gateway),
  so a proxy that sends none of them would pass as that address. The same goes for a token's *Only from* networks.
- At most 5 setup calls per address in 15 minutes.
- Only its hash is kept, in memory. The file (mode 600) is deleted once there's an Admin (setup, `admin create-admin`,
  or the next start).

| Setting | Default | |
| --- | --- | --- |
| `HomePort__Setup__Enabled` | `true` | `false`: no setup token and no first-run card (a fresh install shows the plain sign-in form); the first Admin comes from `admin create-admin` or an import. |
| `HomePort__Setup__TokenInLog` | `true` | `false` keeps it out of the log (then it's only in the file). |
| `HomePort__Setup__TokenFile` | `true` | Write `<data folder>/setup-token`. |
| `HomePort__Setup__AllowFrom__0..n` | none | More networks the setup call is accepted from. |
| `HomePort__Setup__PasswordFileFolder` | `/run/secrets` | Where `passwordFile` may point. |

One call makes the first Admin and, if you like, an agent token. The request carries the setup token and the answer
the new agent token, so send it over HTTPS (through your reverse proxy), or plain HTTP only from the server itself
(`http://localhost:8080` on the Docker host), never across the network in clear:

```bash
printf 'header = "Authorization: Bearer %s"\n' "$SETUP_TOKEN" |
  curl --config - -X POST https://homeport.example.com/api/admin/v1/setup \
    -H "Content-Type: application/json" \
    --data '{
      "admin": { "username": "alex", "email": "alex@example.com", "passwordFile": "/run/secrets/homeport_admin_pw" },
      "agentToken": { "agentName": "Claude Code on my-pc", "scopes": ["read", "config:plan"], "days": 1 },
      "portalMode": "full"
    }'
```

```json
{
  "admin": { "id": 1, "username": "alex" },
  "signIn": "https://homeport.example.com/signin?local=1",
  "agentToken": { "id": 1, "name": "Claude Code on my-pc for alex", "token": "hp_...", "expires": "2026-12-23T06:00:00Z", "scopes": ["read", "config:plan"] },
  "next": ["Sign in and turn on two-factor sign-in at /account/security ...", "..."]
}
```

- `username` is 2 to 50 letters (a to z), digits, dots, dashes or underscores, starting with a letter or digit, and not
  `guest` (`setup.invalid-username`).
- The password comes from `passwordFile` (a file in `/run/secrets`, a [Docker secret](deploy.md#6-secrets)), or from
  `password` in the body over HTTPS or from a loopback or private address. From a file only the first line counts. It's
  checked like any password (at least 8 characters) and never repeated, logged or audited. The body is at most 16 KB.
- `agentToken` is optional; `scopes`, when left out, defaults to `read` and `config:plan` (an empty list is refused) (add `config:apply` for changes without approval), `days` to 7 (at most 30). `admin:high` is refused.
- `portalMode` is optional: `full` (the default, the whole portal) or `front-door` ([front door only](deploy.md#front-door-only):
  sign-in, the gate and docked apps, without a homepage). Rigging's install wizard sends it. Anything else is refused
  with `setup.invalid-portalmode` (422). A change is audited as `config.update`; Admins switch it later on
  *Admin > Portal > Portal settings* or with [`PUT /portal/mode`](#portal-mode).
- `agentToken.kind` `service` makes a service integration's token instead (Rigging, say): it must name whose items it
  may change in `ownerScope` (`rigging`, `ship` or `external`, see [Owners](#owners)); `scopes` defaults to `read` and
  `config:plan`, `days` to 90.
- The answer is `201`, `Cache-Control: no-store`. The agent token is in it once and nowhere else.
- Audited as `user.create` and `setup.complete`, through `setup`.

Errors: `setup.address` (403, not from an allowed address), `setup.closed` (403, an Admin exists or the token ended:
restart HomePort for a new one while there's no Admin), `setup.token-refused` (401), `setup.invalid-*` and
`setup.name-taken` (422, 409).

With `HomePort__Setup__TokenInLog=false`, read the token on the server with
`docker exec homeport dotnet HomePort.Web.dll admin setup-token` (the image has no `cat`): it prints the token alone on
standard output while there's no Admin and the token hasn't run out.

### On the server: `admin create-token`

With a shell on the server, an agent token can be made without the API:

```bash
(umask 077; set -o noclobber; docker exec homeport dotnet HomePort.Web.dll admin create-token --for alex \
  --agent "Claude Code on nas" --scopes read,config:plan --days 1 > ~/.homeport/token)
```

The subshell makes the file readable by you alone (`umask 077`) and refuses to overwrite one already there
(`noclobber`). Standard output gets only the token (the description and any refusal go to standard error), or `--out <file>` writes it to a file
only its owner can read (mode 600). `--name <name>` makes a script token instead; `--from 192.168.1.0/24` limits where
it may be used. `--never-expires` makes a `--service` token limited with `--from` that has no end date. `admin:high` is refused. Audited as `apitoken.create` through `cli`. See [admin-cli.md](admin-cli.md).

## Portal mode

- `GET /portal/mode` (`read`): `{ "mode": "full" }` or `{ "mode": "front-door" }`, with an ETag.
- `PUT /portal/mode` (`config:apply` plus `admin:high` from a token; Admin sessions only): send `{ "mode": "full" }`
  or `{ "mode": "front-door" }`. It keeps the other portal settings, audits a change as `config.update`, and returns
  the current mode and ETag. Send `If-Match` to refuse a concurrent change with `412`. Owner-limited tokens cannot
  change this HomePort-wide setting.

## Address and network

The settings on [Address and network](deploy.md#address-and-network).

- `GET /address` (`read`): `publicUrl`, `trustedProxyNetworks`, `frameAncestors`, `cookieDomain` and `additionalHosts`,
  each with `value`, `source` (`compose` or `saved`) and `compose`, plus `pending` (`until`, `by`) while a change waits to
  be confirmed. With an ETag. Reading these settings by API needs the same rights as the page.
- `PATCH /address` (`address:write` with `read` and `admin:high`, tokens only): send the settings to change, with the ETag
  you read as `If-Match` (without it `428` `precondition-required`, an old one is `412`). It answers like `GET`, plus
  `notes`: what else needs a look, such as the redirect addresses at your single sign-on provider.

  | Field | |
  | --- | --- |
  | The five settings | The new value. An empty one (`""` or `[]`) means none; `null` is `422`. |
  | `useCompose` | The names of settings to give back to Compose. |
  | `keepOldHost` | Keep the old public name as an additional one. Default `true`. |

```bash
etag=$(hp_curl -s -D - -o /dev/null https://homeport.example.com/api/admin/v1/address | sed -n 's/^etag: //Ip' | tr -d '\r')
hp_curl -s https://homeport.example.com/api/admin/v1/address -X PATCH -H "Content-Type: application/json" -H "If-Match: $etag" \
  --data '{ "frameAncestors": ["https://dashboard.example.com"] }'
```

Saved settings that can't be read are `409` `settings.unreadable`, for both and for a plan. An Admin sets them up again on the
page first, or restores a backup.

**A change is tried, not kept.** It works at once and is undone after two minutes (five once the new address is reached)
unless an Admin keeps it on the page and confirms it's them. A token can't keep or undo one. That also goes for a change that
only saves today's Compose values. Rights that go by the address, such as the names a trusted token may use or ask a
certificate for, go by the settled values, not by a change that's on trial.

- While a change waits, a token's next one is `409` `address.pending`. An Admin can undo it on the page, or save their own
  instead: that undoes the token's first.
- After a token's change that nobody kept, all tokens wait 10 minutes before the next one: `429` `address.token-pause`, with
  `Retry-After`.
- **Only an Admin accepts warnings**, such as a trusted network of more than one address. Moving the public address to
  another host or port is one too, as links in emails lead there at once. So is a cookie domain that reaches
  more names than today's, or that HomePort has no public address to check against. A direct change with one is `422`
  `address.warnings`, with the `warnings`, and sending `acceptWarnings` is `422` too. Send the same fields as a
  [plan](#plans) with the step `address.update`.

### An address change in a plan

```bash
hp_curl -s https://homeport.example.com/api/admin/v1/plans -X POST -H "Content-Type: application/json" --data '{
  "note": "The new proxy",
  "steps": [ { "op": "address.update", "body": { "trustedProxyNetworks": ["192.0.2.0/28"] } } ] }'
```

- The token needs `config:plan` and `read`, and no owner; an agent's token will do.
- It's the plan's only step (else `422` `plan.address-alone`) and always High risk. The step's `warnings` say what HomePort
  warns about.
- An Admin approves it on the plan's page, never with `admin approve-plan`, and confirms it's them as for the same change on
  the page. That accepts the warnings and starts the two minutes; HomePort then opens the page where they keep or undo it.
- It's checked again for the Admin who looks and approves: the values it started from, the warnings, and whether a network
  covers the device they're using. Without a public address, a cookie domain has to cover the name they have HomePort open at. If anything differs, it isn't applied.
- It doesn't count for the tokens' 10 minutes, as an Admin started it.

## Settings

The settings of some admin pages, one area each. A change is checked, saved and audited by the same code as on the page.

| Route | Who changes it | Fields |
| --- | --- | --- |
| `/settings/portal` | Co-Admins | `navigationStyle` (`sidebar`, `launcher`), `unsortedTabs` (`top`, `bottom`), `expandCategoriesByDefault`, `autoCollapseCategories`, `iconBackgrounds` (`none`, `subtle`), `sectionIcons`, and `frameSources` (`any`, `tabs`) with `frameSourcesList` (a list of origins) |
| `/settings/bookmarks` | Co-Admins | `enabled`, `header` (empty for "Bookmarks", at most 100 characters), `showHeader` |
| `/settings/speedtest` | Co-Admins | `enabled`, `menuGroupId` (the lowest group that may run it) |
| `/settings/chat` | Co-Admins; `groupId` Admins only | `enabled`, `groupId` (the lowest group that may chat, signed in only), `messageLoadLimit` (1 to 500), `retentionDays` (0 to 3650, 0 keeps messages) |
| `/settings/profile-pictures` | Admins | `sync`, `overwrite`, `fromDirectory`, `cronEnabled`, `cronSchedule` (five fields, the server's time), `gravatar` (show pictures from gravatar.com) |
| `/settings/mail` | Admins, who alone read it too | `host`, `port`, `security` (`starttls`, `tls`, `none`), `username`, `passwordFile` (`file:/run/secrets/name`), `fromAddress`, `fromName`, `useCustomCertificate`, `portalUrl`; read-only `passwordSet`; write-only `password` |
| `/settings/security-alerts` | Admins, who alone read it too | what to alert about: `newAdmin`, `failedSignIns` (`failedSignInCount` in `failedSignInMinutes`), `newDevice`, `protectionOff`, `importRun`, `backupRestore`, `agentPlan`, `trustedChange`, `certificate`, `appPublic`, `credentialDue`, `alertsFromRigging`, `alertsFromShip`; `emailEnabled`, `emailUserIds` (Admins); `webhookEnabled`, `webhookAllowLan`; `ntfyEnabled`, `ntfyServer`, `ntfyAllowLan`; read-only `webhookHost`, `webhookUrlSet`, `webhookSecretSet`, `ntfyTopicSet`, `ntfyTokenSet`; write-only `webhookUrl`, `webhookSecret`, `ntfyTopic`, `ntfyToken` |
| `/settings/backups` | Admins, who alone read it too | `schedule` (`off`, `daily`, `weekly`), `keepLast` (0 to 1000, 0 keeps them all) |

- `GET` (`read`) answers every field, with an `ETag`.
- `PATCH` (`config:apply`) changes only the fields you send, and answers all of them with the new `ETag`.
  - **`If-Match` is required:** without it, or with `*`, it's `428` `precondition-required`. An old one is `412`.
  - It's all or nothing: an unknown field or one wrong value is `422`, and nothing is saved. `errors` names the field when
    a value isn't allowed.
  - Sending what's already there changes nothing and isn't audited. A secret you send always counts as a change. The audit entry names the fields that changed.
  - A token without `read` gets back only the fields it sent, and no `ETag`, also not with a `412`.
- **Secrets** (the write-only fields) are never read back, not even masked: a `…Set` field says whether one is stored. To
  set one, a token needs `secrets:write` too (`403` `auth.scope`). Empty text removes it, `null` is `422`. A new secret
  changes the `ETag`.
- `passwordFile` can be set by a signed-in person only. A token can empty it (`403` `auth.not-for-tokens` otherwise).
- An alert channel that's off keeps what was saved for it: turn it on in the same change to set its fields.
- **High risk:** changing `frameSources` or `frameSourcesList` needs `admin:high` from a token (`403` `auth.high-risk`). A
  signed-in person confirms it's them when more may be shown than before (a new site, or `any` instead of `tabs`), as on
  the page: `currentPassword` or `code` in the body, with the same answers as for
  [people](#people-and-groups) (`403` `stepup.confirm` says what to send). The other fields don't ask. It's the same for
  - `mail`: everything except `fromName`;
  - `security-alerts`: when somebody who gets alerts now wouldn't get all of them any more, a channel is turned on, gets
    another address or recipient or another `…AllowLan`, or one of its secrets is sent.
- **High risk for a token only:** `backups` made less often, fewer kept, or going back less far (a daily one instead of a
  weekly one with the same `keepLast`, say). A person isn't asked, as on the page.
- A token limited to one [owner](#owners) can read these but not change them (`403` `owner.not-yours`).
- Settings that can't be read are never overwritten: `409` `settings.unreadable`. Restoring a backup from when they could
  brings them back.
- Not here: the portal's mode ([`PUT /portal/mode`](#portal-mode)). [Plans](#plans) have no step for settings.
- [How people sign in](#how-people-sign-in) has a scope and a few rules of its own.

```bash
url=https://homeport.example.com/api/admin/v1/settings/chat
etag=$(hp_curl -s -D - -o /dev/null "$url" | sed -n 's/^etag: //Ip' | tr -d '\r')
hp_curl -X PATCH -H "If-Match: $etag" -H 'Content-Type: application/json' -d '{"retentionDays": 30}' "$url"
```

### How people sign in

The same `GET` and `PATCH`, with everything above, for the pages about signing in. Only Admins read and change them, and a
token needs **`signin:write`** instead of `config:apply`.

| Route | Fields |
| --- | --- |
| `/settings/sign-in` | `layout` (`classic`, `sso_first`, `sso_only`), `title`, `text`, `resetText`, `forgotUsernameText`, `registerText`, `newTab`; `resetUrl`, `forgotUsernameUrl`, `registerUrl`; `rememberMeDays` (1 to 365), `rememberMeDefault`, `maxLoginAttempts` (1 to 100), `lockoutMs`, `matchUserAgent`, `matchUserIp`, `returnHosts` (`app.example.com`, `*.example.com`); `organizrCookieForwardAuthOnly` (`null` is automatic), `organizrCookieHostOnly`, `retireLegacySessionCookie` |
| `/settings/directory` | `enabled`, `mode` (`internal`, `external`, `both`), `hosts`, `useSsl`, `useStartTls`, `verifyCertificate`, `directoryType` (`activeDirectory`, `openLdap`, `freeIpa`), `baseDn`, `userPrefix`, `userSuffix`, `bindUsername`; read-only `bindPasswordSet`; write-only `bindPassword` |
| `/settings/directory-groups` | `enabled`, `mappings` (directory group to HomePort group id), `nestedGroups`, `defaultGroupId`, `denyWhenNoMatch` |
| `/settings/single-sign-on` | `enabled`, `autoRedirect`, `autoRedirectProvider`, `autoCreateUsers`, `linkExistingUsers`, `defaultGroupId`, `groupClaim`, `groupMappings`, `groupMappingMode` (`first`, `highest_privilege`, `lowest_privilege`), `updateGroupsOnLogin` |
| `/settings/single-sign-on/{provider}` | one provider (`ship`, `entra`, `synology`, `authentik`, `keycloak`, `pocketid`, `zitadel`, `google`, `generic`): `enabled`, `name`, `discoveryUrl`, `tenantId`, `clientId`, `clientAuth` (`secret`, `none`, `certificate`), `clientSecretFile`, `clientSecretExpires`, `scopes`, `groupClaim`, `groupMappings`, `updateGroupsOnLogin` (`global`, `on`, `off`), `trustUsernames`, `linkAdmins`, `pinnedKeys`, `idTokenOnly`, `twoFactor` (`none`, `admins`, `everyone`), `trustProviderTwoFactor`, `twoFactorAcr`, `signOutAtProvider`, `backChannelLogout`, `frontChannelLogout`, `recheckHours`; read-only `clientSecretSet`; write-only `clientSecret` |
| `/settings/recovery` | `recoveryEnabled`, `recoveryForAdmins`, `recoveryText`, `registration` (`off`, `open`, `password`), `registrationGroupId`, `registrationVerifyEmail`, `passwordPortalUrl`, `passwordPortalName`, `passwordPortalForgot`, `passwordPortalChange`, `passwordPortalRegister`, `passwordExpiryNoticeDays`; read-only `registrationPasswordSet`; write-only `registrationPassword` |

- **The scope** is only for a script's token. Its Admin ticks it on the API tokens page and confirms with a second step.
  An agent's or a service's token never has it, and neither the `admin` command, the setup call nor another token can give
  it. Each request checks that the token's Admin is still an active Admin; each change, that they still have a second step
  (`403` `auth.owner-second-step`). When that's their single sign-on and HomePort can't reach it to check, it's `503`
  `auth.owner-second-step-unknown`: nothing changed, try again later.
- **High risk:** everything the page confirms with you needs `admin:high` from a token, so it lasts 24 hours at most.
  That's how HomePort's owner chose it for now, instead of a plan that waits for approval. `signin:write` alone is enough
  for what the sign-in page says, the automatic redirect, a directory group mapping that makes nobody an Admin, lets
  nobody new in and takes no Admin's rights or anybody's sign-in, and recovery changes that let nobody do more. A signed-in
  person confirms with `currentPassword` or `code`, when [Confirm it's you](sso.md#confirming-sensitive-actions) asks for
  **Sign-in settings**. That setting changes nothing for a token, and what a token sends there doesn't count.
- **Admin rights:** a change that may give people admin rights is `409` `signin.gives-admin-rights` and says who gets them,
  where the page asks "Give admin rights?". Send `"giveAdminRights": true` if it's meant. A token needs `admin:high` for it
  too. For single sign-on that's every change to the mappings, to which one counts, to the claim, address, client, scopes or
  pinned keys, or to how accounts are found, made and updated, while a mapping, the default group or `linkAdmins` gives admin
  rights. It doesn't ask for the few that can't raise anyone: a lower group for a mapping or the default, one more mapping to an
  ordinary group, one to Admin less, a pinned key less, `linkAdmins` off, or no more new accounts or group updates. While
  `linkAdmins` stays on, a change to the mappings, the default group, new accounts or group updates always asks. A token is asked
  the same while HomePort follows SHIP, although the mappings don't count until that stops.
- **One spelling:** a single sign-on group is mapped once, whatever its capitals. Two from an import may stay, in the order they
  were: the first one counts.
- **Who signs in:** a new provider, turning one on, or another address, tenant or client for it is `409`
  `signin.changes-who-signs-in`. So is a directory that starts to check passwords, or one in use that gets other servers, another
  port, `baseDn`, `userPrefix` or `userSuffix`. Send `"changesWhoSignsIn": true` if it's meant. Every change to a directory in use,
  a new `bindPassword` too, needs `giveAdminRights` as well: it decides whose password counts for Admins too. So does one that
  only reads groups, while a mapping or the default group gives admin rights.
- **Trust stays with the old address:** when a provider's address, tenant or client changes, `trustProviderTwoFactor`,
  `linkAdmins` and `trustUsernames` go off and `twoFactorAcr` is emptied. `pinnedKeys` stay. `trustProviderTwoFactor` is also off
  after a token sets up a provider or turns one on, and for every provider that's on when a token turns on single sign-on as a
  whole (the audit log names them). A person turns it on again.
- **Signing out at SHIP:** for a provider that is SHIP, `signOutAtProvider` and `backChannelLogout` read `true` until somebody
  sets them. Sending one sets it, also with the value it has: then it stays like that.
- **A way in stays:** `409` `signin.no-admin-left` when no Admin could sign in any more, `signin.redirect-depends` when the
  sign-in page goes straight to a provider nobody could use then (its client secret removed, say; `autoRedirect` in
  `single-sign-on`), `signin.ship-depends` when HomePort takes its people from SHIP and they couldn't sign in with it, and
  `signin.only-sso-depends` when `layout` in `sign-in` is `sso_only` and no provider would work any more. The admin pages and
  `/api/v2/config` refuse the same.
- **Secrets again:** with other directory servers, or another provider address or tenant, send the password or client secret
  in the same change (or an empty one to remove it).
- **Only for a person** (`403` `auth.not-for-tokens`), with `admin:high` or without, and whatever flags come with it:
  - `clientSecretFile` (or another address for a provider that uses one), `trustProviderTwoFactor` and `twoFactorAcr`;
  - a weaker `twoFactor`: `everyone`, then `admins`, then `none`;
  - `pinnedKeys`, except taking some away while at least one stays;
  - `clientAuth` to `none`;
  - `recheckHours` to 0, which is never;
  - a shorter `lockoutMs` than it is when that's under a minute (60000), 0 included;
  - `recoveryForAdmins` on, or `recoveryEnabled` on while it is;
  - less safe TLS for the directory.

  Stricter is fine from a token.
- **Enough with `admin:high`**, and in the audit log like the rest: any other number of hours for `recheckHours`,
  `signOutAtProvider`, `backChannelLogout` and `frontChannelLogout` off, `updateGroupsOnLogin` off, fewer group mappings,
  `maxLoginAttempts` and `rememberMeDays` up to their highest, `matchUserAgent` and `matchUserIp` off, `returnHosts` (only where
  people go on to: nothing about their sign-in goes along), the three cookie switches, open `registration` and
  `registrationVerifyEmail` off.
- **Other ways:** `PUT /api/v2/config` refuses all sign-in settings from the API key and from tokens, except the sign-in page's layout and
  words, the automatic redirect, a new client secret for Microsoft Entra or Synology and when Entra's expires. No token imports settings or restores a backup.
- Not here at all: how HomePort confirms it's you, the Local account, following SHIP, the Organizr API key, uploaded
  certificates and the background picture.
- Every change by a token is in the audit log as `signin.by-token`, with the token and the names of the fields (which may be weaker now, and for a number how far it went), and raises a
  [security alert](gate.md#security-alerts) whatever is switched off there. The first
  change alerts at once and says what it was. So does each change of something that hasn't alerted yet, and
  one that makes a setting weaker than what alerted last, such as more attempts before a lockout. Another secret, and any real change of which group people get
  (mappings, the default group, whether groups follow at sign-in), may be weaker, so they count as that; the same mappings in another order do the same, so the audit log says `(same effect)` and nothing alerts. Also at once comes
  every change after which the directory or single sign-on, while it's in use, decides who signs in by anything else than at the last alert about it, whichever token
  changed it and also when that was while it was off: the alert names all of it.
- One token's other repeated changes share one alert: more of the same within ten minutes, a setting put back and forth too, come as one
  summary that names the fields, those that may be weaker first, and whose token it was. Each new value of a secret counts as another change; one sent back masked is none. After seven alerts in that time only one more comes at once for each kind of setting (the directory, its groups,
  single sign-on providers, guessing passwords, secrets and so on) that may be weaker or changes who signs in, whatever the token changed before. The alert says so, and the rest waits for the summary.
  A restart or a crash keeps the count: what alerted already may alert once more after it, still within those places. Only a crash while HomePort is sending alerts can repeat those it was sending. Changes of words and the like (the sign-in page's texts, a
  provider's name, when its client secret expires) are counted apart, with seven places of their own, and share one alert except
  while the directory or single sign-on is in use: then one of them can also bring out a change of who signs in that hasn't alerted yet. So one token brings at most 33 alerts and two summaries in ten minutes.

```bash
url=https://homeport.example.com/api/admin/v1/settings/sign-in
etag=$(hp_curl -s -D - -o /dev/null "$url" | sed -n 's/^etag: //Ip' | tr -d '\r')
hp_curl -X PATCH -H "If-Match: $etag" -H 'Content-Type: application/json' -d '{"title": "Welcome home"}' "$url"
```

## Tokens

| Route | Scope | |
| --- | --- | --- |
| `GET /tokens?limit=&after=` | `read` (Admins) | Tokens, newest first: `{ "items": [...], "next": "<cursor>" }`. Never the token or its hash, only its first characters. |
| `GET /tokens/{id}` | `read` (Admins) | One token, with its `ETag`: as listed, without `lastUsed`, `lastUsedFrom` and `status`. |
| `GET /tokens/{id}/use` | `read` (Admins) | When and from where it was last used, and its `status` (`active`, `expired`, `revoked`). No `ETag`: using a token never makes its ETag stale. |
| `DELETE /tokens/{id}` | any token, for itself | Revoke. A token may revoke itself; revoking another needs an Admin's session. Takes `If-Match`. |
| `DELETE /tokens?ended=true` | Admin session | Delete every revoked or expired token. |

There is no `POST /tokens`: tokens are made by a person. `expires` is `null` for a service token that
[never expires](api-tokens.md#tokens-that-never-expire).

A token as listed:

```json
{
  "id": 12, "name": "Claude Code on my-pc for alex", "kind": "agent", "agentName": "Claude Code on my-pc",
  "prefix": "hp_WfR…", "scopes": ["read", "config:plan"], "owner": "alex",
  "created": "2026-12-22T06:00:00Z", "expires": "2026-12-29T06:00:00Z",
  "lastUsed": "2026-12-22T06:05:00Z", "lastUsedFrom": "192.168.1.20", "revoked": null, "allowedNetworks": null, "status": "active"
}
```

## Gate

The built-in gate's apps, health, settings and import; details and examples in
[gate.md](gate.md#automating-the-gate).

| Route | Scope | |
| --- | --- | --- |
| `GET /gate/apps` | `gate:read` (Admins) | Every app: its settings in the import file's words, `whoGetsIn`, `health` and `owner`/`ownerRef`. |
| `GET /gate/apps/{id}` | `gate:read` (Admins) | One app, with its `ETag`. |
| `PATCH /gate/apps/{id}` | `gate:write` (Admins) | Change the fields the body gives. Takes `If-Match`. Changing who gets in needs `admin:high`, and so does turning `identityHeaders` on (sending the app who's signed in; turning it off is Normal) or changing [`headerRules`](gate.md#header-rules). A secret header's value also needs `secrets:write`; it can't go in a plan or an import. Making an app public (`"mode": "open"`, or `"paths"` without `/`; here, in an import or through a plan) raises the "An app was made public" security alert; opening only some paths (a public path rule, say) raises "A path on … was made public" ([Security alerts](gate.md#security-alerts)). LAN networks are checked as on the gate page ([LAN networks](gate.md#lan-networks)). |
| `DELETE /gate/apps/{id}` | `gate:write` (Admins) | Delete an app, as the gate page does: one made for a tab gives that tab its own address back, opening in a new window. Takes `If-Match`. `204`. A token limited to an owner deletes only that owner's apps (and the tab must be its too). Path-mode apps are the tab editor's. |
| `GET /gate/health` | `gate:read` (Admins) | Each app's backend: `up`, `down` or `unknown`, and the status code. |
| `GET /gate/settings` | `gate:read` (Admins) | On or off, LAN networks, and the read-only environment settings, with an `ETag`. |
| `PUT /gate/settings` | `gate:write`, High (Admins) | Turn the gate on or off, set the LAN networks (only your own networks: see [LAN networks](gate.md#lan-networks)). A signed-in person sends `currentPassword` or `code` along to add one. Takes `If-Match`. |
| `POST /gate/import?preview=` | `gate:write` (Admins) | The import, previewed by default. Takes `Idempotency-Key`. Applying new apps, access changes, `identityHeaders` turned on or changed `headerRules` needs `admin:high`. |

## Tabs, categories and groups

The portal's menu, with the same rules as *Admin > Tabs* and the Organizr-compatible `/api/v2/tabs` routes. Sessions
need Co-Admin, like those.

| Route | Scope | |
| --- | --- | --- |
| `GET /tabs` | `read` | Every tab in menu order: `{ "items": [...] }`. |
| `GET /tabs/{id}` | `read` | One tab, with its `ETag`. |
| `POST /tabs` | `config:apply` | Add a tab (enabled unless the body says otherwise, last in order). `201` with `Location` and `ETag`. Takes `Idempotency-Key`. |
| `PATCH /tabs/{id}` | `config:apply` | Change the fields the body gives. Takes `If-Match`. Answers `{ "message": "Updated: ...", "tab": {...} }`. |
| `DELETE /tabs/{id}` | `config:apply` | Delete a tab. Takes `If-Match`. `204`. |
| `GET /tabs/order` | `read` | `{ "ids": [...] }`: every tab's id in menu order, with an `ETag`. |
| `PUT /tabs/order` | `config:apply` | The same shape: every tab's id once, in the new order. Takes `If-Match`. |
| `PUT /tabs/by-name/{name}` | `config:apply` | For applying a config file: the tab with that name (ignoring case) gets the fields the body gives, as `PATCH`; without one, a new tab is made from the body, as `POST` (`201`). Sending it again changes nothing. The body's `name`, if any, must be the one in the address: rename with `PATCH /tabs/{id}`. Takes `If-Match` (`412` when the tab is gone). |
| `POST /tabs/{id}/frame-check` | `config:apply` | The tab editor's "Can it show inside HomePort?" for the tab's address, as a portal on `PublicUrl` would frame it: `{ "verdict": "allowed"/"blocked"/"unknown", "message", "suggestNewWindow" }`. The portal remembers a clear answer. Counts against the token owner's 6 checks a minute (`429` past them) and is audited. |
| `GET /tabs/{id}/reachable` | `config:apply` | Whether the tab's app answers HomePort: `{ "state": "up"/"down"/"unknown" }`, as the portal asks; kept for 30 seconds unless `?fresh=true`. An address with variables, or that isn't http(s), is `unknown` without contacting anything. |
| `GET /categories`, `GET /categories/{id}` | `read` | Categories in menu order; one with its `ETag`. `{id}` is the row id. |
| `POST /categories` | `config:apply` | `{ "name", "image", "default", "ownerRef" }`. Takes `Idempotency-Key`. |
| `PATCH`, `DELETE /categories/{id}` | `config:apply` | Take `If-Match`. A deleted category's tabs stay and show as Unsorted. |
| `GET`, `PUT /categories/order` | `read`, `config:apply` | As for tabs, with category ids. |
| `GET /groups`, `GET /groups/{id}` | `read` | Groups by level (`id`: 0 Admin, 1 Co-Admin ... 999 Guest), most privileged first. Changing them: [People and groups](#people-and-groups). |

A tab as read (and, without `id`, `order`, `owner`, `gatedAppId` and `docked`, as written):

```json
{
  "id": 12, "name": "Plex", "url": "https://plex.example.com/", "localUrl": null, "image": "plugins/images/tabs/plex.png",
  "categoryId": 2, "opens": "portal", "group": 4, "groupMax": 0, "addToAdmin": false, "enabled": true, "default": false,
  "order": 3, "ping": true, "pingUrl": "http://192.168.1.10:32400/identity", "preload": false, "timeout": "none", "timeoutMs": 0,
  "frameSecurity": "recommended", "sandbox": null, "allow": null, "referrerPolicy": null,
  "owner": "rigging", "ownerRef": "app-42", "gatedAppId": null, "docked": false
}
```

- `ping`: show an up/down dot in the menu, from the gate's own check of the app; a tab the gate doesn't check shows none. While
  the app is in maintenance it shows as off, whatever `ping` says.
  `pingUrl` is kept for Organizr-compatible clients, and nothing contacts it.
- `opens`: `portal` (inside HomePort), `new-window`, `this-window` (with a HomePort bar) or `homeport-page`.
- `categoryId` is the category's `categoryId` (what tabs point at), not its row `id`; `0` is none (Unsorted).
- `group` is the least privileged group that sees the tab and `groupMax` the most privileged one, each a level or a
  group's name (`"User"`). `addToAdmin` also shows it to Admins and Co-Admins outside that range.
- `frameSecurity`: `recommended`, `strict`, `compatible` or `custom`; `sandbox`, `allow` and `referrerPolicy` are
  Custom's.
- A field left out stays as it is. `null` or `""` clears a text field (`localUrl`, `pingUrl`, `ownerRef`, ...); the
  rules then say whether it may be empty. A field the API doesn't know is refused.
- `ownerRef` is set only by a token limited to an owner ([Owners](#owners)). A tab such a token makes belongs to that
  owner.
- The `ETag` leaves out `order`, so a reorder doesn't make your next `PATCH` stale.

What the API checks, with the tab editor's own code:

- **The tab rules**: a name (unique, ignoring case, at most 50 characters), an address, an icon, a sensible group
  range, one default tab. The refusals read as the compat routes' (`409` for a name already taken).
- **High risk** (`admin:high` from a token, `403` `auth.high-risk` without it): a change that shows an existing tab to
  people who couldn't see it before (a wider group range, `addToAdmin`, turning it on), and a frame that lets the app do
  more than before (a sandbox token or feature it didn't have, a `referrerPolicy` that tells it more about where
  it's shown, counting a missing one as the page's `strict-origin-when-cross-origin`, or on a new tab or one that starts
  opening in the portal, more than Recommended), and a change that makes a kept Dock pairing apply again (the tab opens in the portal
  again, or its address is the app's again). Narrowing who sees a tab, hiding it and tightening its frame are Normal.
- **A tab with an app address on the gate** (`gatedAppId`, made by "This window, with a HomePort bar" in the tab
  editor): its address stays the app's, and only an Admin's session may change how it opens or who sees it, or delete
  it (`403` for a token, whatever its scopes). Its app follows, and the gate reloads.
- **A docked tab** (`docked`): its `url` and frame security belong to Dock; changing them is `409` `tab.docked`. Undock
  it in the tab editor first.
- **Owners**: a token limited to one owner changes, deletes and reorders only that owner's tabs and categories (the
  others keep their order among themselves) and can't take the default from someone else's. What it adds is that
  owner's; a category takes an `ownerRef` as a tab does.

```bash
hp_curl -s https://homeport.example.com/api/admin/v1/tabs -X POST -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  --data '{ "name": "Sonarr", "url": "https://sonarr.example.com/", "image": "plugins/images/tabs/sonarr.png", "group": "Power User" }'
```

Every change is audited (`tab.create`, `tab.update`, `tab.delete`, `tab.reorder`, `category.*`; *Admin > Tabs* also writes `tab.dots` for the dots of all tabs at once) with the token in `Via`.
The tab editor, the compatibility routes and this API share `TabsAdmin` for tab persistence; their validation and caller limits stay specific to each entry point.

## People and groups

Accounts and groups, with the code and rules of *Admin > Users* and *Admin > Groups*. Everything here needs the
`users` scope (reading too: it shows names and addresses). Sessions need Co-Admin, and only an Admin changes an Admin.

| Route | Scope | |
| --- | --- | --- |
| `GET /users` | `users` | Every account, by id: `{ "items": [...] }`. |
| `GET /users/{id}`, `GET /users/by-name/{name}` | `users` | One account (the name ignores case), with its `ETag`. |
| `POST /users` | `users`, High | Add an account with a HomePort password: `{ "username", "password", "email", "displayName", "principalName", "otherEmails", "group", "locked", "disabled" }`. Starts in the default group unless `group` says otherwise. A new user name, here and in `PATCH`, is 2 to 50 letters (a to z), digits, dots, dashes or underscores, starting with a letter or digit, and not `guest` (`user.invalid-username`, 422); a name an account already has stays valid. `201` with `Location` and `ETag`. No `Idempotency-Key`, since the body holds a password; on a lost answer, read `GET /users/by-name/{name}`. |
| `PATCH /users/{id}` | `users` | Change the fields the body gives (not the password). Takes `If-Match`. |
| `DELETE /users/{id}` | `users`, High | Delete the account, its sessions, sign-in links and two-factor secret. Takes `If-Match`. `204`. |
| `PUT /users/{id}/password` | `users`, High | `{ "password" }`: a new HomePort password; every session of the account ends. `204`. |
| `DELETE /users/{id}/sessions` | `users` (High for an Admin or Co-Admin) | Sign the account out everywhere. `204`. |
| `POST /users/{id}/reset-2fa` | `users`, High (Admins) | Turn off two-factor sign-in, for a lost phone. `204`. The body is optional. Takes `Idempotency-Key`; a refusal isn't kept under it. |
| `POST /groups` | `users`, High | `{ "name", "image", "default" }`: a group at the next free level. Takes `Idempotency-Key`. |
| `PATCH /groups/{id}` | `users` (High to rename) | Rename it, change its image, or `"default": true` to make it the group new accounts start in. Takes `If-Match`. |
| `DELETE /groups/{id}` | `users` | Delete a custom group nobody is in. Takes `If-Match`. `204`. |

An account as read: `{ "id", "username", "displayName", "email", "principalName", "otherEmails": [...], "group",
"locked", "disabled", "authSource", "hasPassword", "twoFactor", "created", "lastLogin" }`. `hasPassword` says whether a
HomePort password is stored. Never a password, a hash or a two-factor secret. `group` may be written as a level or a
name (`"Power User"`). The `ETag` leaves out `lastLogin`.

- **The Users page's rules**: unique user names and primary addresses (also against everyone's principal names; other
  addresses may be shared), the reserved guest address, fields a directory or single sign-on provider manages stay
  read-only, nobody changes their own group, locks or deletes themselves, and the last Admin stays.
- **Disabling an account** signs it out everywhere and revokes its API tokens, so enabling it again brings neither back.
  Enabling revokes any token that is still there, unless it was SHIP that had disabled the account: that only pauses them.
  **Locking** signs it out everywhere too; its tokens only rest until it's unlocked.
- **High risk** (`admin:high` from a token, `403` `auth.high-risk` without it): anything about an Admin's or Co-Admin's
  account, making someone an Admin or Co-Admin, letting a locked or disabled account sign in again, adding, renaming or
  deleting an account or changing its email address or other addresses (directory sign-in and the apps behind HomePort
  go by the name and address, password recovery sends to all the addresses, and deleting frees the name and address for
  someone else to claim), setting a password, resetting two-factor sign-in, adding or renaming a group (forward auth
  sends the group's name), and making Co-Admin the group new accounts start in. Locking, disabling, changing someone's
  group below Co-Admin, display names, group images and signing out someone who isn't an Admin or Co-Admin are Normal.
- **Passwords and two-factor sign-in**: a token can't set the password or reset the two-factor sign-in of its own owner,
  or of any Admin or Co-Admin, whatever its scopes (`403`, `auth.not-for-tokens`): whoever holds it could sign in as
  them. A signed-in person can't do either to their own account here (`409`): Account > Security asks for the current
  password or a code first.
- **Confirming it's you** ([what asks for it](sso.md#what-else-asks-for-it)): a session sends `currentPassword`, or `code`
  from the authenticator app for someone who has one, in the body of `PATCH /users/{id}` when it changes an Admin's or
  Co-Admin's user name, email addresses or principal name, lowers their level, or locks, disables or lets them back in, of
  `PUT /users/{id}/password`, `POST /users/{id}/reset-2fa`, `DELETE /users/{id}` and `DELETE /users/{id}/sessions` for
  another Admin's or Co-Admin's, and of `POST` or `PATCH` when it makes one (while **A password isn't enough for what can
  do most** is on, that's done on the Users page: `403` `auth.confirm-on-page`). It isn't asked again within the hours set
  in [Confirm it's you](sso.md#confirming-sensitive-actions), and not where that says **Don't ask**. The same goes for `PATCH /groups/{id}` when it makes Co-Admin the default group, `PATCH /gate/apps/{id}`
  when the app gets another host or address, or [more than before](sso.md#what-else-asks-for-it), and
  `POST /gate/import?preview=false` when the import does one of those (there the two go in the file's own JSON object).
  `POST /tabs`, `PATCH /tabs/{id}` and `PUT /tabs/by-name/{name}` ask when the tab leads to a
  [new site](sso.md#what-else-asks-for-it).
  Without it: `403` `stepup.confirm`, with what to send, or
  the address where someone who only uses single sign-on signs in again first. Not right: `403` `stepup.password` or
  `stepup.code`; too many wrong ones: `429` `stepup.limit`. A token never sends these.
- Every change is audited as on the pages (`user.create`, `user.update`, `user.password-reset`, `user.signout-all`,
  `user.2fa.reset`, `user.delete`, `group.*`) with the token in `Via`, so the security alerts for new Admins follow it.

## Homepage

Widgets as *Admin > Homepage* shows them, in homepage order. Sessions need Co-Admin. Reads need `read`; writes need
`config:apply`.

| Route | |
| --- | --- |
| `GET /homepage/widgets` | Every installed widget, plus items whose widget isn't in this version, as `{ "items": [...] }`. |
| `GET /homepage/widgets/{type}` | One installed widget by type (`welcome`, `plex`, ...), with its `ETag`. `404` if it isn't installed. |
| `PUT /homepage/widgets/{type}` | Change `enabled`, `group` and/or `refreshSeconds`; fields left out stay as they are. Takes `If-Match`. |
| `PUT /homepage/order` | `{ "types": ["welcome", "bookmarks"] }`: place these widget types first in this order, with the rest after them in their existing order. Duplicates are ignored. The answer is the updated list. |

A widget: `{ "type": "welcome", "title": "Welcome", "installed": true, "enabled": false, "group": 4, "order": 1,
"refreshSeconds": null, "status": "off" }`. `group` is who sees it and anyone more privileged; a group may be a level
or name (`"User"`), `998`/`"anyone signed in"`, or `999`/`"everyone"`. A stored group with one of those names wins
over the alias; use its level to avoid ambiguity. `refreshSeconds` is a number from 5 to 86,400, `0` to load once, or
`null` to use the widget's default. `status` is `off`, `needs-setup`, `problem`, `ok` (its app answered the
last time) or `not-checked` (set up, but its app hasn't been asked anything with the settings it has now, or since
HomePort started).
`not-checked` is new: earlier versions said `ok` for it. More values may follow, so treat a `status` you don't know as not OK.
Widgets with a saved place come before those still at their default position; `order` is their one-based place in the list.

Switching a widget on or widening who sees an enabled widget is High risk for a token: it needs `admin:high`. Narrowing
access, switching off and changing refresh are Normal. The `ETag` covers enabled state, group and refresh, not order or
status. Changes are audited as `homepage.update` or `homepage.reorder`, with the token in `Via`.

## Announcements

The portal banners and sign-in notices, with the rules of *Admin > Announcements*. Reads need `read`; writes need
`config:apply` and an Admin's session (a Co-Admin can't write). A public announcement shows on the sign-in page to
anyone, so creating one or editing it while it stays public is High risk for a token: it needs `admin:high`.
Taking it off the sign-in page and deleting it are Normal.

| Route | |
| --- | --- |
| `GET /announcements` | Every announcement, newest first, as `{ "items": [...] }`. |
| `GET /announcements/{id}` | One announcement, with its `ETag`. |
| `POST /announcements` | Add an announcement. `201` with `Location` and `ETag`. Takes `Idempotency-Key`. |
| `PATCH /announcements/{id}` | Change only the fields in the body. Takes `If-Match`. |
| `DELETE /announcements/{id}` | Delete an announcement. Takes `If-Match`. `204`. |

An announcement: `{ "id": 12, "title": "Maintenance", "text": "Back soon", "severity": "warning", "starts": null,
"ends": null, "groups": [], "public": false, "dismissible": true, "created": "2026-12-22T12:00:00Z",
"updated": "2026-12-22T12:00:00Z", "dismissed": 0 }`. `severity` is `info`, `warning` or `critical`; `starts` and
`ends` are ISO 8601 times with an explicit offset (`Z` for UTC, or `+hh:mm`/`-hh:mm`; `null` removes a limit); responses use UTC. `groups` is a list of levels or names (`["User"]`), empty for
everyone signed in. Only an announcement for everyone can also be public. `dismissible` starts `true`; `dismissed` is
the number of people who closed it and isn't part of the `ETag`. `PATCH` also accepts `"showAgain": true` to show it
again to people who closed it. Title is required (120 characters maximum), and text is at most 2,000 characters.

Every change is audited as `announcement.create`, `announcement.update` or `announcement.delete`, with the token in `Via`.

## Plans
A plan is a list of changes an agent (or a service like Rigging) asks for, which an Admin approves before anything
happens. Each step is one of the writes above, run by the same code, with the same rules, owners and risk:

| `op` | Needs | Like |
| --- | --- | --- |
| `tab.create` | `body` | `POST /tabs` |
| `tab.update`, `tab.delete` | `id` (and `body` to update) | `PATCH`, `DELETE /tabs/{id}` |
| `tab.order` | `body`: `{ "ids": [...] }` | `PUT /tabs/order` |
| `category.create` | `body` | `POST /categories` |
| `category.update`, `category.delete` | `id` (and `body` to update) | `PATCH`, `DELETE /categories/{id}` |
| `category.order` | `body`: `{ "ids": [...] }` | `PUT /categories/order` |
| `gate.app.update` | `id`, `body` (and `gate:write`) | `PATCH /gate/apps/{id}` |
| `gate.app.delete` | `id` (and `gate:write`); no `body` | `DELETE /gate/apps/{id}`: Normal risk. A tab the app was made for opens its own address again, which the approval page shows as that tab's change |
| `gate.import` | `body`: the import file (and `gate:write`) | `POST /gate/import?preview=false` |
| `address.update` | `body` (and `read`); the plan's only step | `PATCH /address`, [with warnings too](#an-address-change-in-a-plan) |

| Route | Scope | |
| --- | --- | --- |
| `POST /plans` | `config:plan` (Admins) | Make a plan. `201` with the plan. Takes `Idempotency-Key`. |
| `GET /plans?clientRef=` | `config:plan` | Your plans ([whose](#whose-plans)), newest first (a session sees everyone's), at most 50; with `clientRef`, yours with that `clientRef`, however old. |
| `GET /plans/{id}` | `config:plan` | One of your plans and its `status`. |
| `POST /plans/{id}/cancel` | `config:plan` | Withdraw a pending plan of yours ([whose](#whose-plans)). |

### Whose plans

A token reads, finds by `clientRef` and cancels its own plans, and its `clientRef`s are unique among them. Rigging's
tokens (owner `rigging`, any kind but `agent`) share theirs: any of them sees every plan another made, revoked,
expired and cleared tokens' included, so a replacement token finds what its predecessor asked for, a `clientRef` is unique across
them all, and any of them may cancel a pending one. `external` tokens don't share: several unrelated tools may use that
owner. Agent tokens and tokens without an owner keep their own. A session sees everyone's.

There's no route that approves or applies a plan: that's an Admin on the [approval page](#approving-an-agents-plan),
or `admin approve-plan <id>` on the server (not for [an address change](#an-address-change-in-a-plan)), never a token,
whatever its scopes.

```bash
hp_curl -s https://homeport.example.com/api/admin/v1/plans -X POST -H "Content-Type: application/json" --data '{
  "clientRef": "wire-sonarr-7",
  "note": "Add Sonarr under Media",
  "steps": [
    { "op": "category.create", "body": { "name": "Media", "image": "plugins/images/categories/media.png" } },
    { "op": "tab.create", "category": "Media", "body": { "name": "Sonarr", "url": "https://sonarr.example.com/", "image": "plugins/images/tabs/sonarr.png" } },
    { "op": "tab.update", "id": 12, "ifMatch": "\"k3J...\"", "body": { "group": "User" } }
  ] }'
```

- **Checked when it's made.** HomePort runs the steps, in order, in a transaction it throws away, so a step the direct
  write would refuse is refused now: `422`, `403` or `409` with `step` (its number) in the problem. A step may send
  `ifMatch`, the ETag it read; if the item changed since, that's `412` too.
- **Preconditions.** Each step keeps what it depends on: the item as it was (its ETag, less ids HomePort gives out
  again, such as the key of a category an earlier step adds), or "must not exist" for a create (by name), or the
  order's ETag. It also keeps a fingerprint of every record it touched, before and after: its target, the tab or
  category it takes the default from, a tab's app address on the gate, the people an allow list names. When an Admin
  approves, all of it is checked again inside the transaction that applies the plan. If anything differs (someone
  edited the tab meanwhile, the default group changed, a name went to another account), nothing is applied and the
  plan becomes `stale`: make it again from what's there now.
- **Risk.** HomePort works out each step's risk with the direct writes' own rules (`Normal` or `High`, with its
  reasons) and the plan's risk is the highest. Nothing in the request can set it.
- **Owners come from the token, never from a step.** A step's body can't set `owner` (anywhere in it, an import's apps
  included): the plan is refused with `422` `plan.owner-not-settable`. What a plan adds belongs to the owner of the
  token that made it (`rigging` for Rigging's token, `homeport` for an unlimited token or a person). Changes and
  deletes are checked against the token's owner when the plan is made, and again inside the transaction that applies
  it.
- **`ownerRef`, the owner's own id for an item,** may be set in a step's body (a tab, a category, a gated app or an
  import's app) by a token limited to one owner, on what it adds and on its own items, as on the direct writes. From
  any other token the plan is refused with `422` `plan.owner-ref-needs-owner`. The approval page shows it as data.
- **Applied within the token's limits.** The steps run as the approving Admin (the audit log names them), but with the
  limits of the token that asked, as when the plan was made: its owner, and the rules that let only a person do
  something (changing how a tab with an app address opens, for example) still refuse. The Admin's own rights never
  widen a token's plan.
- **`category`** (tab steps): the tab's category by name, so a plan can add a category and its tabs together.
- **The hash.** `hash` is HomePort's SHA-256 of the stored steps. An approval is for exactly those; there's no field
  to send one (an unknown field such as `hash` is `422`).
- **`clientRef`** (optional): your own id for the plan, so you find it again with `GET /plans?clientRef=` after a
  restart or a lost answer. 1 to 100 printable characters once trimmed (nothing invisible or that turns text around);
  else `422`. It's unique per maker ([below](#whose-plans)): making a second plan with one you already used is `409`
  `plan.client-ref-exists`, with that plan's id in the problem's `planId`. It's saved with the plan, in the same
  transaction, and shown to the Admin as data.
- **Settings that can't be read.** A step that needs them, or would write over them, is refused when the plan is made
  (`409` `settings.unreadable`, with its `step`), and again when it's applied. An Admin sets them up again on their page first.
- **Limits.** At most 50 steps. A plan waits 24 hours, then it's `expired`. Plans aren't pruned: applied, rejected,
  stale, cancelled and expired plans keep their status and `clientRef` (restoring a backup clears them).
- **Status:** `pending`, `applied`, `stale`, `rejected` (with the Admin's `reason`), `cancelled` or `expired`. Poll
  `GET /plans/{id}` and tell the person its `approvalUrl`.
- **`createdByToken`**: `{ "id": 31, "name": "Rigging on nas" }`, the token that made it; `null` for a person, or
  once that token has been cleared.
- **The note** is shown to the Admin folded away, as "the agent's own words, not checked by HomePort". Describe the
  plan there if you like; the Admin decides by the changes HomePort shows.
- Steps can't refer to an id an earlier step creates (except a category by name), and an order step lists ids that
  exist when it's made.

A plan made by a token raises the "An AI agent or service asked for a change" security alert (Admin > Security
alerts).

## Approving an agent's plan

For Admins. When an agent made a plan, it tells you its link (`/admin/plans/pl_...`). Plans waiting for you are
also counted beside *API tokens* in the admin menu and on the Overview, and listed on *Admin > API tokens > Agent
plans*.

1. Open the link. The page only opens as a page of its own, never inside another page (it sends
   `frame-ancestors 'none'` and `X-Frame-Options: DENY`).
2. Check **who asked**: the token's name, its kind and scopes, the Admin it acts for, when the plan was made and when
   it expires. You can revoke the token from there; a revoked token's plan can't be approved.
3. Check **each step**. HomePort works out the real change now, from your data, with the field names the admin pages
   use: each item, each field before and after. Names and values come from the agent or other people, so they're
   shown in dashed boxes, as data. High-risk steps come first, in red, with why they're High. The agent's own note is
   folded away at the end and isn't checked by HomePort: decide by the changes, never by the note.
4. A step marked **Changed since the plan was made** (or one HomePort would refuse now) blocks the whole plan. Reject
   it; the agent makes it again.
5. **Approve**: tick "I checked these changes" for a Normal plan. A High one also asks you to
   [confirm it's you](sso.md#confirming-sensitive-actions), and that question says what the plan opens, worked out at that
   moment: the first three apps by name and how many more. *Apply N changes now* applies every step at once,
   in your name but within the token's limits, or none of them if anything changed meanwhile. It applies once: a second click, or another Admin at the
   same time, changes nothing and says so. There's no automatic undo, except for
   [an address change](#an-address-change-in-a-plan); the audit log has each change with `Via plan:<id>`.
6. **Reject** with an optional reason (say what to change, or ask it to split the plan). The agent reads it in the
   plan's `reason`.

## Items by your own id, and Rigging's status token

> **Agreed, not built yet.** None of the calls, fields, scopes and codes in this section work in this version. It's the
> contract Rigging builds against, from [#276](https://github.com/joshlove007/HomePort/issues/276) section 8.
> Only [`GET /gate/capabilities`](#what-this-homeport-can-do) works already, with just the `certificates` family.
> Everything else on this page stays as it is, except where
> [What changes for today's calls](#what-changes-for-todays-calls) says so.

For tools that manage their own items, such as Rigging: create or change an item by your own `ownerRef` in one call that's
safe to repeat, see whether it works, and find out what this HomePort can do.

### Your own ids

- Only a token limited to one owner can use the `by-ref` calls and `GET /gate/apps/status`, and it only sees that
  owner's items there. Any other caller gets `422` `owner.ref-needs-owner`.
- An `ownerRef` is **unique per owner and kind** (gated app, tab, category). One wiring may use the same ref once in each
  kind.
- In these calls it's 1 to 100 characters of `A-Z a-z 0-9 . _ : -`, and not `.` or `..`, which an address can't hold.
  Upper and lower case count as different. Anything else is `422` `owner.invalid-ref`.
- An app with several routes gives each its own ref, `<ref>:<route>`: `wire-ab12:web`. With one route it's just
  `wire-ab12`.
- Items without an `ownerRef` never block one, and are never changed to make one fit.
- All `external` tokens share one owner, so start your refs with your tool's name: `mytool-sonarr`.

**Finding them:** `GET /gate/apps`, `GET /tabs` and `GET /categories` take `?ownerRef=wire-ab12`, which returns only the
item with exactly that ref. `?ownerRef=wire-ab12&routes=true` also returns every `wire-ab12:...`, and never
`wire-ab123`. For a token limited to one owner the filter only finds that owner's items. Each item in the three lists
carries its `etag`.

### Create or change by your own id

| Route | Scope | |
| --- | --- | --- |
| `GET /gate/apps/by-ref/{ownerRef}` | `gate:read` | Your app with that ref, as `GET /gate/apps/{id}` answers it, with its `ETag`. `404` when there's none. |
| `PUT /gate/apps/by-ref/{ownerRef}` | `gate:write` | Create or change it. The body is what `PATCH /gate/apps/{id}` takes. |
| `PUT /gate/apps/by-ref/{ownerRef}?preview=true` | `gate:write` | What that `PUT` would do. Saves nothing. |
| `DELETE /gate/apps/by-ref/{ownerRef}` | `gate:write` | As `DELETE /gate/apps/{id}`. Takes `If-Match`. `204`. |
| `GET`, `PUT`, `DELETE /tabs/by-ref/{ownerRef}`, `/categories/by-ref/{ownerRef}` | `read`, `config:apply` | The same for tabs and categories, preview included, with the bodies `PATCH /tabs/{id}` and `PATCH /categories/{id}` take. |

How `PUT` works:

- **Create:** send `If-None-Match: *`. `201` with the item, `Location` and `ETag`. The check and the save happen
  together, so two callers can't both create it.
- **Change:** send the `ETag` you read in `If-Match`. `200` with `message` and the item, as `PATCH` answers. A field you
  leave out keeps its value, so a timeout an Admin set in HomePort isn't lost.
- **No change:** a body that changes nothing is `200` with the message "No change", also without `If-Match`.
- `If-Match: *` counts as not sent. There's no "last one wins".
- An `ownerRef` in the body must be the one in the address.
- `PUT` takes no `Idempotency-Key`. After a lost answer, `GET` the ref and compare.

| Answer | When |
| --- | --- |
| `409` `conflict` | The host is taken, whoever has it, or a tab or category name is. Nothing changed. |
| `412` `precondition-failed` | `If-None-Match: *` and the ref exists, or `If-Match` is out of date or names an item that's gone. When there is an item, the answer has its `etag` and `fields`. |
| `428` `precondition-required` | Your body would change the item, or there is no item yet, and you sent neither header. |

**`fields` in a `412`** lists the names of the fields in your body whose value differs from what HomePort has saved: names
only, never a value, secrets included. HomePort doesn't know which version you read, so your own new values are in the list
too. It can be empty: an app's `ETag` also covers its `whoGetsIn` sentence, which changes when a group is renamed or the
gate's LAN networks change. Read the item again and plan again; never overwrite.

**Everything else is as in `PATCH`, `POST` and `DELETE`:** owners, checks, codes, risk, [Apply without
approval](#apply-without-approval), audit entries and rate limits. So a new gated app is High risk, path-mode apps are
`403` `gate.path-mode`, and a High-risk change without approval is `403` `auth.high-risk`.

**Preview** takes the same headers and body, runs the same checks in a transaction it throws away, and refuses what the
`PUT` would refuse, except for risk: instead of `403` `auth.high-risk` it tells you the risk. It's the risk a
[plan](#plans) with that step would show, worked out by the same code:

```json
{ "action": "update", "message": "Updated: ...", "risk": "High", "reasons": ["Changing who gets into an app"] }
```

`action` is `create`, `update` or `none`. `risk` is `Normal` or `High`. A plan by a token without `config:apply` waits for
approval either way.

**In plans:** the steps `gate.app.put` (needs `gate:write`), `tab.put` and `category.put` take `ownerRef`, `body`, and
`ifMatch` or `"ifNoneMatch": "*"`, with the rules above. The ref goes in the step's own `ownerRef` field. Approval,
preconditions and limits are as for the other steps.

### Status

`GET /gate/apps/by-ref/{ownerRef}/status` for one app, and `GET /gate/apps/status` for all of yours in one call
(`{ "items": [...] }`). Scope `gate:read`. You can ask every minute.

```json
{
  "id": 7, "ownerRef": "wire-ab12:web",
  "accepted": { "code": "saved", "message": "HomePort saved these settings.", "etag": "\"k3J...\"" },
  "live": { "code": "maintenance", "message": "The app is in maintenance." },
  "up": { "code": "down", "message": "The app didn't answer.", "checked": "2026-12-31T06:05:00Z" }
}
```

- **`accepted`**: the version HomePort has saved. Compare `etag` with the one your last change got.
- **`live`**: whether the gate routes that version now: `live`, `pending` (saved, not loaded yet), `gate-off`, `app-off`,
  `maintenance` or `unusable` (a setting the gate can't use; `message` says which).
- **`up`**: `up`, `down` or `unknown`, from the same check as `GET /gate/health`, and when it was `checked` (`null` before
  the first).

Match on `code`; `message` is for people. Status answers have no `ETag`. `GET /gate/health` stays as it is.

### What this HomePort can do

`GET /gate/capabilities`, scope `gate:read`, `certificates:read` or `certificates:write`. Shortened:

```json
{
  "families": {
    "gate": { "features": ["by-ref", "preview", "status"], "modes": ["gate", "open"], "limits": { "ownerRef": 100 } },
    "tabs": { "features": ["by-ref"] },
    "categories": { "features": ["by-ref"] },
    "integrations": { "features": ["rigging-credential"] }
  }
}
```

The families are `gate`, `tabs`, `categories`, `certificates` and `integrations`. One this version doesn't have is left
out, and so is a feature it doesn't have. `gate` names the access modes, path prefixes, framing choices, identity
headers, custom headers, health checks and limits; [`certificates`](#what-this-homeport-can-do-with-certificates) the kinds
of certificate. Ignore names you don't know, and never compare version numbers.

### Rigging's status token

Rigging hands HomePort a token so HomePort can read the status of Rigging's apps (Rigging's contract C18,
`GET /api/v1/status/apps`).

| Route | |
| --- | --- |
| `GET /integrations/rigging/credential` | What's stored, never the token. Always `200` with an `ETag`, also when nothing is. |
| `PUT /integrations/rigging/credential` | Check a token with Rigging, then store it in place of the old one. Needs `If-Match`, the first time too: `428` without it, `412` when it's out of date. |
| `DELETE /integrations/rigging/credential` | Delete it. For unpairing. Takes `If-Match`. `204`. |

**Who may call it:** only a service token of the owner `rigging` with the scope `integrations:credential`, which an Admin
grants in HomePort. The scope covers these three calls and nothing else, and no other scope covers them
(`secrets:write` and `admin:high` included). Anyone else gets `403` `auth.scope`.

The body of `PUT` is the token and nothing else, so no value in it can be wrong or made up. Another field is refused.

```json
{ "token": "..." }
```

`GET`, and the `200` of `PUT`:

```json
{
  "state": "ok", "tokenId": "tok_7f3k", "scopes": ["status:read"], "expires": "2027-04-30T00:00:00Z",
  "stored": "2026-12-31T00:00:00Z", "lastUsed": null, "lastProblem": null,
  "removedByAdmin": false, "removedAt": null, "connectedAt": "2026-12-31T00:00:00Z"
}
```

- **`state`**: `none`, `ok`, `refused` (Rigging answered `401` or `403`) or `expired`.
- **`tokenId`, `scopes` and `expires`** are what Rigging says about the token, never what the caller says.
- **`lastProblem`** is a short code, never anything Rigging sent.
- **`removedAt`**: when an Admin last removed the token. **`connectedAt`**: when an Admin last connected the two in
  HomePort, or gave a service token of Rigging's the `integrations:credential` scope again. Both by HomePort's clock.
- The `ETag` covers `tokenId`, `removedByAdmin`, `removedAt` and `connectedAt`. It doesn't cover `state`, `lastUsed` or
  `lastProblem`, so using the token never makes your `If-Match` out of date.

**The check before storing.** HomePort calls Rigging's status endpoint once with the new token and stores what the
answer's `caller` says. After any refusal the old token stays.

| Answer | When |
| --- | --- |
| `409` `integrations.no-address` | No Admin has confirmed Rigging's address in HomePort yet. |
| `422` `integrations.token-refused` | Rigging refused the token. |
| `422` `integrations.token-too-broad` | Its scopes are anything other than exactly `status:read`. |
| `422` `integrations.token-expiry` | It has no expiry, or one more than 180 days ahead. |
| `422` `integrations.token-unverified` | The answer has no `caller` (an older Rigging). HomePort never stores a token it couldn't check. |
| `503` `integrations.unreachable` | Rigging couldn't be reached, or didn't answer in time. Try again later. |

**Where the token goes**

- Only an Admin sets the Rigging address, in HomePort. No token can change it, and no change to a tab or a gated app
  does, whoever makes it.
- HomePort follows no redirects, waits 5 seconds at most and reads 1 MiB at most.
- Over https, certificates are checked as usual, plus the CAs an Admin added in HomePort.
- Plain http works only for an address on a private network or a container name. HomePort checks the address it actually
  connects to, each time it connects, and uses that same checked address for the connection. So a name that later points
  to a public address never gets the token over plain http.
- **When an Admin changes the address,** HomePort first asks the new address for its `instanceId` with
  `GET /api/v1/instance`, which needs no token, before any token goes there. If it isn't the one HomePort saw when the
  two were connected, HomePort refuses the new address and says so, with no way around it: disconnect and connect
  again instead. If that Rigging doesn't have the call yet, HomePort says it couldn't check the address and saves it only
  after the Admin confirms that. Once the address has changed, the stored token is deleted, so it never goes to the new
  place, and Rigging hands over a new one. `removedByAdmin` stays false.
- That check **catches typing mistakes. It doesn't prove who is answering:** anyone can read and copy an `instanceId`.
  Over https, the certificate does that.

**Rotation.** Rigging makes the new token, sends the `PUT`, and revokes the old one only once `tokenId` names the new
one. It revokes an unused new one after a `409`, `422` or `503`. If the `PUT` got no answer at all, it reads `GET` first.

**After a `412`,** `GET` again:

- `none` with `"removedByAdmin": true`: stop, and don't send it again, unless an Admin connected the two again since,
  in HomePort (`connectedAt` is later than `removedAt`) or with **Reconnect** in Rigging. After a **Reconnect**, keep
  trying while `removedAt` is the one that Admin chose to override, and stop when it's newer;
- `tokenId` already names the new token: the lost answer was a `200`, so it's done;
- anything else: try once more with the fresh `ETag`. If that fails too, revoke the new token.

**When an Admin ends it.** The connection's page in HomePort shows the state, when the token was last used and when it
expires, with a **Remove** button. **Remove** deletes the token and sets `removedByAdmin` and `removedAt`. HomePort does
the same, in the same step as the change itself, when an Admin:

- disconnects Rigging in HomePort: always;
- revokes one of Rigging's service tokens, or takes the `integrations:credential` scope away from it: only when that
  connection then has no other working token. A working token isn't revoked, hasn't expired and has the scope. So
  revoking the old service token after replacing it changes nothing here. The check and the change are one transaction,
  so two revokes at the same moment can't both leave the status token behind.

When the last working service token just **expires**, nothing is deleted: no Admin decided anything, and the status token
expires by itself within 180 days.

Rigging's own `DELETE` leaves `removedByAdmin` false. Each time the status token is deleted, the audit log says who did
it, the token or the Admin, and why: removed, disconnected, service token revoked, scope taken away, address changed or
unpaired by Rigging. Storing a token sets `removedByAdmin` back to false.

**Rigging remembers a removal itself,** so restoring HomePort can't bring the token back without an Admin:

- When Rigging sees `"removedByAdmin": true`, it keeps its own record of that, with `removedAt`. While the record stands
  it never sends a token by itself, not even after a restore.
- A `GET` whose `connectedAt` is later than the recorded `removedAt` clears it: an Admin connected the two again in
  HomePort.
- An Admin's **Reconnect** in Rigging clears it too, and allows one handover although HomePort still says
  `"removedByAdmin": true`. Rigging keeps trying until HomePort has stored a token, unless `removedAt` is newer than the one
  that Admin chose to override: then an Admin removed it again.
- Saving a new HomePort token in Rigging counts as **Reconnect** there.
- A `GET` with `none` and no `removedByAdmin` never clears it, because a restore looks exactly like that.

**Being refused can count as a removal too.** Once an Admin has revoked Rigging's service token or taken its scope away,
Rigging can't read `removedByAdmin` any more, so the refusal tells it.

**Only the connection's own service token counts:** the one with `integrations:credential` that Rigging makes the
credential calls with now. Refusals of any other token never record a removal: its Logbook token, a separate read token,
or a service token it has already replaced.

Rigging goes by the problem's `code`, never by the status alone, since a proxy in between can answer `401` or `403` as
well:

| Answer | On calls with that token | What Rigging does |
| --- | --- | --- |
| `401` `auth.token-revoked` | any HomePort call | Records a removal, unless Rigging revoked the token itself when unpairing. |
| `403` `auth.scope` | the three credential calls only | Records a removal. |
| `401` `auth.token-expired` | any HomePort call | Shows that a reconnect is needed. Records nothing and keeps the status token. |
| Anything else: `401` `auth.token-refused`, `429`, `5xx`, no answer | any HomePort call | Records nothing. |

Such a record has no `removedAt`, so it holds the last `connectedAt` Rigging saw. Only a later `connectedAt` or
**Reconnect** in Rigging clears it. If Rigging never saw one, only **Reconnect** does.

**After a restore of HomePort** the state is `none`: the token itself never comes back. `connectedAt`, `removedAt` and
`removedByAdmin` go back to what they were in the backup. They have to be part of every backup, because the rule above
needs an older `connectedAt` to come back with an older backup. If Rigging has no record of a removal, it may hand over a
new token by itself. The restore page says so.

**What a restore does to API tokens** ([backup.md](backup.md#api-tokens-after-a-restore)). Over an existing install, a
token from the backup works only if it still worked just before, and it gets back no scope it had lost. Every other token
comes back revoked, also when its Admin had lost access or HomePort's database was damaged, and Rigging gets
`auth.token-revoked` if its own is one of them. On a new server HomePort can't know what was revoked, so there tokens come
back as they were in the backup. Either way a restore turns [Apply without approval](#apply-without-approval) off on every token, deletes tokens with `admin:high`, and
gives a token that never expires an end, 90 days after the restore. Rigging's High-risk changes are then refused until an
Admin turns **Apply without approval** on again. That isn't a removal.

**So one window stays open.** If an Admin revokes Rigging's service token, or takes `integrations:credential` away from it,
while Rigging is down, and an older backup then goes onto a new server before Rigging calls again, Rigging never sees the
refusal and may hand over a token without an Admin. The same goes for undoing a restore by copying the old database
back by hand. After either, revoke the token or take the scope away again.

A token whose row was deleted before Rigging called gets `auth.token-refused` (see below), which records nothing. Its
Admin may have revoked it first, but Rigging can't tell. It can't hand anything over with that token either.

**In HomePort** the token is stored encrypted, left out of exports, and never shown, logged or audited.

### What changes for today's calls

- **Two new codes for a refused token,** on every call of this API except the [Logbook routes](logbook-events.md), which
  keep answering `auth.token-refused` for all of these. HomePort answers them now.
  When several reasons apply, the first in this order wins:
  1. `401` `auth.token-revoked`: a genuine token that was revoked, also when it has expired since. Disconnecting Rigging
     revokes its tokens, so that counts.
  2. `401` `auth.token-expired`: a genuine token that has expired.
  3. `401` `auth.token-refused`: everything else. An unknown or wrong token, an address the token isn't allowed from, an
     Admin who can't sign in, or too many refused tokens from one address (then HomePort doesn't look at the token).

  Only someone holding the full token ever sees the first two. Clearing ended tokens deletes their rows, and so does
  deleting the person they act for, so after that HomePort answers `auth.token-refused`. An older HomePort answers it for
  everything, so don't depend on the new codes being there.
- `ownerRef` becomes unique per owner and kind for `POST`, `PATCH`, imports and plans too: a ref that's already used is
  `409` `owner.ref-taken`. Before that rule starts, HomePort looks for refs used twice. It never deletes or changes an
  item to make it fit.
- `GET /gate/apps`, `GET /tabs` and `GET /categories` get the two filters, and an `etag` on each item.
- `ownerRef` in those calls keeps taking any 100 printable characters. An item whose ref has others than the ones above
  can't be reached `by-ref` until its owner changes it.

Later, not settled in detail: `PUT /gate/apps/owned`, your whole list of apps in one call, previewed by default.

## Certificates

This is contract C26, which Rigging builds against ([#261](https://github.com/joshlove007/HomePort/issues/261)). They're
for [HomePort's own HTTPS](https.md), which is off by default.

For a tool that gets certificates for HomePort, such as Rigging. **HomePort makes the private key and never gives it out.**
The tool asks for a signing request (CSR), has it signed, and sends back the certificate with its chain. All of that is
public.

| Route | Scope | |
| --- | --- | --- |
| `POST /certificates/requests` | `certificates:write` | [Make a key and its signing request](#ask-for-a-signing-request). Takes `Idempotency-Key`. |
| `PUT /certificates/requests/{requestId}/chain` | `certificates:write` | [Send the signed certificate](#send-the-chain) with its chain. |
| `GET /certificates` | `certificates:read` | [All certificates](#read-certificates). |
| `GET /certificates/{id}` | `certificates:read` | One, with its `ETag`. |
| `DELETE /certificates/{id}/previous` | `certificates:write` | [Destroy the key](#delete-a-key) of the one before. Needs `If-Match`. |
| `DELETE /certificates/{id}` | `certificates:write` | Destroy the certificate and all its keys. Needs `If-Match`. |

- **`certificates:write`** is only for a service token of the owner `rigging`. Only an Admin grants it, in HomePort,
  [confirming it's them](sso.md#confirming-sensitive-actions). Never the setup call, the command line or a token.
- **`certificates:read`** is for any token an Admin gives it to. The general `read` scope doesn't include it.
- A token sees all certificates but changes only its owner's. It never turns HTTPS on or off, chooses which certificate an
  address uses, or uploads a key.
- **HomePort never requests, renews, replaces or re-keys an id Rigging owns by itself.** That includes the Let's Encrypt
  client planned for HomePort.
- **Changes run one at a time,** for all ids together, and an Admin on the page goes through the same queue. Each one
  reads what's there after the one before it has finished. So a `PUT` for a request whose key a `newKey` call just
  replaced finds no request and changes nothing.
- A refused token gets the codes in [What changes for today's calls](#what-changes-for-todays-calls), such as
  `auth.token-revoked` and `auth.token-expired`.

### Ask for a signing request

`POST /certificates/requests`

```json
{ "id": "wildcard", "names": ["*.example.com", "example.com"], "newKey": false }
```

`201` for a new request, `200` when the same one is waiting already:

```json
{
  "requestId": "cr_7f3k...", "id": "wildcard", "names": ["*.example.com", "example.com"],
  "csr": "-----BEGIN CERTIFICATE REQUEST-----\n...", "expires": "2027-01-06T12:00:00Z"
}
```

- **`id`** is your name for the certificate: `[a-z0-9][a-z0-9-]{0,62}`.
- **`names`**: 1 to 100 DNS names, international ones in `xn--` form, with `*` only as the whole first label. Each must
  equal, or be under, HomePort's app domain, its cookie domain or the host of its public address.
- **While a request waits,** the same `id` and `names` get that request again. Other `names` are `409`
  `certificates.request-pending`. `"newKey": true` always makes a new key and deletes the waiting one.
- **A request whose key is gone isn't waiting any more,** for example after a restore on a new server, because keys aren't
  in backups. A `POST` for its `id` makes a new one (`201`), also with `"newKey": false` and with other `names`. The old
  one's `PUT` is `404` `certificates.request-not-found`. So you never get a CSR signed that HomePort can't use.
- A request expires after 7 days, and its key is deleted.
- **At most 10 pending requests per token at a time.** One is freed when it completes or expires, and one whose key is gone
  doesn't count. The refusal says "This
  token already has 10 pending requests in HomePort", so nobody takes it for Let's Encrypt's limit.
- **[`Idempotency-Key`](#idempotency)** works as on every other `POST`. After `409` `idempotency.answer-lost`, send the
  request again with `"newKey": false` and a new `Idempotency-Key`: you get the pending request with its CSR. A restore
  forgets all keys sent before it, so it never brings back an old answer with a CSR that no longer works.

### Send the chain

`PUT /certificates/requests/{requestId}/chain`

```json
{ "chain": "-----BEGIN CERTIFICATE-----\n..." }
```

PEM, the certificate first and each one signed by the next, 64 KiB at most. HomePort checks that the certificate has the
request's key and exactly its names, that it's valid now, that each certificate really signed the one before it, that
nothing in the chain is unrelated or there twice, and that it leads to an authority HomePort trusts. If a check fails,
nothing changes.

"Exactly its names" covers everything the certificate is for: with an IP or email address in it as well, it's
`certificates.names-mismatch`. A root at the end of the chain is fine, but HomePort leaves it out of what it stores and
compares, because devices use their own copy.

`200`, with the certificate's `ETag` in the header:

```json
{ "applied": true, "routine": true, "certificate": { } }
```

`certificate` is one item as [below](#read-certificates), read after the change: the certificate it replaced is already in
`previous`, and the `ETag` is the one after that move. `routine` is `true` for a renewal of the same `id` and names.

**A request is closed after its first success.** What the same `PUT` answers after that:

| Sent again | Answer |
| --- | --- |
| Exactly the stored chain | `200`, and nothing changes. No checks run again, so a late retry also gets `200` after the certificate has expired. |
| The same certificate with another chain, while it's the current one | Every check of the first `PUT`. Passed: `200`, stored as sent (without a root at the end), longer or shorter, and the `ETag` changes. Failed: its `422`, and nothing changes. |
| The same certificate with another chain, once it's the previous one | `409` `certificates.request-used` |
| Another certificate, also for the same CSR | `409` `certificates.request-used` |

- "The same certificate" means the same DER, so the same `fingerprint`.
- The key, the certificate and `previous` never change here, and there's no install or renewal alert. The change is in
  the audit log.
- `404` `certificates.request-not-found` is for a request that never existed, expired or was replaced, for a waiting one
  whose key is gone, and for a closed one whose certificate is gone.

### Read certificates

```json
{ "certificates": [ {
  "id": "wildcard", "owner": "rigging", "names": ["*.example.com", "example.com"],
  "issuer": "Example CA R1", "notBefore": "2026-12-30T00:00:00Z", "notAfter": "2027-03-30T00:00:00Z",
  "fingerprint": "64 lowercase hex digits", "state": "ok", "inUse": true,
  "usedFor": ["homepage.example.com"],
  "previous": { "names": [], "issuer": "", "notBefore": "", "notAfter": "", "fingerprint": "" },
  "pending": { "requestId": "cr_...", "names": [], "created": "", "expires": "" },
  "lastRefusal": { "code": "certificates.names-mismatch", "message": "...", "time": "" }
} ] }
```

- `fingerprint` is the SHA-256 of the certificate's DER.
- `previous`, `pending` and `lastRefusal` are `null` when there is none. When there is a `previous`, all its fields are
  there, its `fingerprint` always.
- `lastRefusal` is about the request in `pending`: why its latest chain was refused. It's `null` again once that request
  is answered, replaced or gone.
- `inUse` means HTTPS is listening and at least one address uses it: HomePort's own names and those of the gate's apps alike.
  While HTTPS is off, it's `false`.

**`state`.** An id that has had a certificate is in the first of these that applies, with `pending` filled in under any of
them:

1. `needs-certificate`: HomePort no longer has a usable key for the current certificate, for example after a restore on a
   new server.
2. `expired`: the current certificate has expired.
3. `ok`.

An id that never had one is in the first of these that applies:

1. `needs-certificate`: HomePort lost the key of its request, for example after a restore. Ask for a new one.
2. `refused`: its request is still open, and the last chain sent for it was refused.
3. `pending`: its request is waiting for a chain.

For such an id `names`, `issuer`, `notBefore`, `notAfter`, `fingerprint` and `previous` are `null`, and `usedFor` is empty.
The names you asked for are in `pending`. `pending` is `null` for any id whose request lost its key, since nothing is
waiting then.

The state is about the **current** certificate. If the previous one is standing in for a current one that can't be used,
the state is still `needs-certificate` or `expired`, because it has to be replaced.

**After a restore,** the certificate fields are those of the last known certificate, if the backup had them. Otherwise
they're `null`.

**The `ETag` covers** the certificate, its chain, `previous` and `pending`. It changes when another chain is stored for
the same certificate. It doesn't change with `state`, `inUse`, `usedFor` or `lastRefusal`, so the one from the `PUT` stays
good for a `DELETE` until one of the first four changes.

### Delete a key

`204`, and the key is destroyed.

- **`If-Match` is required** here: without it, or with `*`, it's `428` `precondition-required`. An old one is `412`
  `precondition-failed`, with the current `ETag`.
- **For a compromised key:** ask with `"newKey": true`, send the chain, then delete `previous` with the `ETag` from that
  `PUT`. After a `412`, read it again and delete only if `previous.fingerprint` is still the compromised one.
- **While HomePort's HTTPS is on, the last valid certificate for HomePort's own public name can't be deleted**: `409`
  `certificates.last-one`, and `detail` names that address.
  - `name`: the address the rule protects, as a plain DNS name. While HomePort is being moved to another name it can be the
    old or the new one. If both would lose their last certificate, it's the old one, and the next answer names the other.
    `detail` names both then.
  - It covers the name with an exact DNS name, or with a wildcard for exactly one left-most label. The common name (CN) never
    counts.
  - It's valid when it's within its dates now, its chain still passes HomePort's rules, and HomePort has its key. HomePort
    checks that in the same step as the delete, so two deletes at once can't both pass.
  - When none is valid, the last one HomePort has the key of for that name stays, so a renewal can still replace it.
  - It goes for `previous` too. A chain that would push out such a `previous`, because the current certificate and the
    new one are both for other names, gets the same `409`, and its request stays open. What to do then: keep or install a
    certificate that covers HomePort's own name under another `id`, then send the same chain again. `detail` says so too.
  - One whose key is gone can always be deleted, and so can one that's only for other names. While HTTPS is off or only
    tested, any can.
  - While an Admin is trying to turn HTTPS off or to move HomePort to another name, the rule still counts for how it was,
    because that may be undone.

### Codes for certificates

These come on top of the [common ones](#errors).

| Code | Status | Meaning |
| --- | --- | --- |
| `owner.not-yours` | 403 | Someone else's certificate. Never retry. |
| `certificates.not-found` | 404 | No certificate with that id. |
| `certificates.no-previous` | 404 | There's no previous certificate to delete, for example because an Admin did it first. |
| `certificates.request-not-found` | 404 | See [Send the chain](#send-the-chain). |
| `certificates.request-pending` | 409 | A request with other names is waiting for that id. |
| `certificates.request-used` | 409 | The request is closed, and this isn't what closed it. |
| `certificates.too-many-requests` | 409 | The token has 10 pending requests. |
| `certificates.too-many` | 409 | HomePort has 100 certificates, the most it keeps, and this `id` would be one more. |
| `certificates.last-one` | 409 | The last valid certificate for HomePort's own public name, while HTTPS is on. `name`: the address the rule protects. For a `PUT`: keep or install one that covers that name under another `id`, then send the chain again. See [Delete a key](#delete-a-key). |
| `request.too-large` | 413 | The chain is over 64 KiB. |
| `certificates.invalid-id`, `certificates.invalid-names` | 422 | Not an id or name as described above. |
| `certificates.name-not-allowed` | 422 | A name outside HomePort's own domains. |
| `certificates.invalid-chain` | 422 | Not readable, out of order, a signature that doesn't fit, or something unrelated or twice in it. |
| `certificates.key-mismatch` | 422 | Not made from this request's CSR. |
| `certificates.names-mismatch` | 422 | Its names aren't exactly the request's. |
| `certificates.not-valid-now` | 422 | Expired, or not valid yet. |
| `certificates.not-trusted` | 422 | It doesn't lead to an authority HomePort trusts. |
| `precondition-required` | 428 | A `DELETE` without `If-Match`. |

### Which certificate an address uses

A valid certificate goes before an expired one, even one an Admin chose. The alert then names both certificates. The
Admin's choice stays stored, so it wins again by itself once its certificate is valid.

### Alerts for certificates

They come from the audit log: `certificate.install` (a new id or new names, always an alert) and `certificate.renew` (a
routine renewal, which an Admin can switch off on *Security alerts*). While HTTPS is on also, always and once each:
`certificate.unusable` (a certificate that should be used can't be, whoever's it is, or a name has none) and
`certificate.expiring` (30, 14, 7 and 1 days before the end, not for Rigging's).

### What this HomePort can do with certificates

In [`GET /gate/capabilities`](#what-this-homeport-can-do), which a token with `gate:read`, `certificates:read` or
`certificates:write` may read:

```json
{ "families": { "certificates": { "features": ["requests"], "kinds": ["public"] } } }
```

- `requests`: the calls in this section.
- `kinds`: which certificates HomePort accepts through them. `public` is one from an authority that the system HomePort
  runs on trusts. Others may follow, such as one from your own authority.
- The family is left out when HomePort can't keep certificates, for example because it can't write to its key folder.

## HTTPS

[HomePort's own HTTPS](https.md) is changed on its page only. The API reads it:

| Call | Scope | Answer |
| --- | --- | --- |
| `GET /https` | `read` | `state` (`off`, `testing`, `on`), `port`, `redirectPort`, `address`, `localUrl`, `tunnels` (addresses an Admin named as tunnels; `null` when the question isn't answered), `listening`, `redirectListening`, `problem`, and `you`: who HomePort takes this call to be from |
| `GET /https/visitors` | `audit:read` | `visitors`: the latest 30 addresses HomePort saw, and why one is unknown (`why`: `TrustedProxy`, `ThisServer`, `Gateway`, `ContainerNetwork`, `UnlistedProxy`, `Tunnel`, `CannotTell` or `None`). Kept in memory only, and empty while HTTPS is off. |

## Overview and diagnostics

- `GET /overview` (`read`): what's set up and what's left, the Overview page's checklist (`setup`: title, hint, the page
  that does it, done, optional) and its health card. Read this first.
- `GET /diagnostics` (`read`, Admins): version and runtime, database size and migration, whether the data folder is
  writable and the key ring present, the trust settings (public URL, cookie domain, how many trusted proxy networks and
  frame ancestors), the sign-in backend, the checklist and health card, each Admin and Co-Admin (where the account
  comes from, password, two-factor sign-in, locked, disabled), the last 50 warnings and errors HomePort logged (message
  templates, event ids and exception types only, never their values) and the refusals of the last day by kind.
  `?format=text` gives the same as plain text, to paste into a chat or an issue.

Both are built from HomePort's own data, never by asking other apps, and from typed facts, so they can't contain a
secret.

## OpenAPI

`GET /openapi/v1.json` (`read`, or an Admin's or Co-Admin's session) is the OpenAPI document of `/api/admin/v1`, and
only of it: no `/api/v2`, page or internal routes. Each operation has `x-homeport-scope` and `x-homeport-risk`. The
setup call names its own security scheme, `setupToken` (a bearer `hps_...` token); every other operation uses `bearer`.

```bash
hp_curl -s https://homeport.example.com/openapi/v1.json | jq '.paths | keys'
```

`GET /openapi/compat.json` (same callers) lists the Organizr-compatible `/api/v2` routes with their parameters and, in
`x-homeport-group`, the group level they need. Their handlers read forms or JSON themselves, so it has no body or answer
schemas.

## Audit

The audit CSV includes a `Via` column: `ui`, `api` (a session), `api:<token id>`, `plan:<id>`, `cli` or `setup`.

Every change is an audit entry with **who** (the token's Admin) and **through what** (`Via` on the entry): `ui` (an
admin page), `api:12` (API token 12; `api` for a session), `cli` (the admin command), `setup` (the setup token),
`plan:<id>` (a plan an Admin approved: the entry names that Admin, and its detail ends with the token that asked for
it), later `mcp:12`. Plans add `plan.create`, `plan.apply`, `plan.reject` and `plan.cancel`. Reads aren't one entry each: once an hour each token that read something gets one
`api.reads` entry ("214 read(s) of overview, tokens"). Refusals are `api.refused` (a scope or level a token lacked) and
`apitoken.refused` (a token that stopped working).

## One code path

For HomePort developers adding an area to this API: every change happens in one `<Area>Admin` class, which the admin
page, `/api/admin/v1`, `/api/v2`, the CLI and (later) MCP and plans all call. Each caller hands it an `AdminCall`:

```csharp
// Admin/AdminCall.cs
internal sealed record AdminCall(IServiceProvider Services, CurrentUser Caller, AdminVia Via, IReadOnlySet<string>? Scopes = null)
{
    public HomePortDb Db { get; }          // the scope's database (and SettingsStore, SecretStore through Services)
    public bool IsToken { get; }           // made with an API token
    public bool Allows(string scope);      // a token's scope; true for pages, sessions and the CLI
}

internal sealed record AdminVia(string Kind, int? TokenId = null, string? TokenName = null, string? PlanId = null);
```

- **Pages:** `AdminCall.ForPage(services, caller)` inside `ChangeInScopeAsync` (the caller re-read, one transaction).
- **The admin API:** take `AdminCall call` as a handler parameter; it's bound from the request
  (`AdminCall.BindAsync`) once `RequireAdminApi` has authorized it. Wrap writes in `AdminWrite.RunAsync(call.Db, ...)`.
- **The CLI:** `AdminCall.ForCommandLine(services)`.
- **Audit:** `AdminAudit.Add(call, "tab.update", detail)` stamps who and `Via`.
- **Refusals:** return an `AdminError` with a `Code`; the API answers `error.ToProblem()`, compat routes
  `error.ToCompatResult()`.
- **With a token**, `call.Caller` is the token's Admin, with the Admin group and marked `IsScopedToken`. Level
  checks such as `CurrentUser.Meets` look only at the group, so they pass for it: refuse `call.IsToken` explicitly for
  anything only a person may do, and check `call.Allows(...)` for anything beyond the endpoint's scope (a literal
  secret needs `secrets:write`).
- **Owned items** (tabs, gated apps): before changing, deleting or planning a change to one, return
  `call.MayChange(item.Owner)` when it isn't null; give new ones `Owner = call.OwnerForNew`.
- **High risk:** return `call.HighRisk("Showing a tab to more people", refusal)` when it isn't null: it refuses a token
  without `admin:high`, and while a plan is being made it notes the risk instead, so the plan says why it's High.
- **Plans:** a write that should be a plan step takes the call and runs inside the caller's transaction (no
  `AdminWrite.RunAsync` of its own, no gate reload), like `TabsApiEndpoints.UpdateTabAsync`; `PlanRunner` runs it to
  make, preview and apply plans. `PlanRules.New(call, ...)` records the creator and whether it's plan-only
  (`call.IsPlanOnly`); approval checks `call.MayApprove` (people only).

An endpoint:

```csharp
api.MapPut("/tabs/by-name/{name}", async (AdminCall call, string name, TabInput input,
        [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken ct) =>
    {
        var (tab, error) = await TabsAdmin.SaveAsync(call, name, input, ifMatch, ct);
        return error?.ToProblem() ?? ETags.With(TypedResults.Ok(tab), ETags.For(tab));
    })
    .RequireAdminApi(AgentScopes.ConfigApply)               // scope, level (Co-Admin by default), risk
    .WithName("tabs.put").WithTags("Tabs").WithSummary("Create or replace a tab by name");
```

`RequireAdminApi(scope, level, risk)` is required on every route under `/api/admin/v1` (a test checks it): it sets the
authorization, the rate limits, the antiforgery check for sessions and the OpenAPI extensions. A `POST` that's safe to
replay adds `.WithIdempotency()`. In an `*Admin` method, `ETags.Mismatch(ETags.For(view), ifMatch)` returns the `412`
refusal.
