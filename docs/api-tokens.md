# API tokens

Scoped tokens for scripts that call HomePort's Organizr-compatible API (`/api/v2/...`), and for scripts and AI agents
that call HomePort's own [admin API](admin-api.md) (`/api/admin/v1/...`). They're a HomePort extra:
Organizr only has one install-wide API key, which can do everything an admin can. That key still works, with
[some limits](#what-configwrite-may-change) (Admin > Sign-in > Sign-in, "Organizr compatibility"), but **for scripts, use a token**: each one does only
what its scopes allow, ends on a date you choose (a service token can be set to [never expire](#tokens-that-never-expire)), names itself in the audit log and can be revoked on its own.

## Making a token

Admin > Access > **API tokens** (Admins only), **New token**:

- **Name**: what uses it ("NAS secret rotation"). The audit log names the caller `API token: <name>`.
- **Works for**: 1 to 365 days, 90 by default. A token ends then; extend it or make a new one before it does.
- **Scopes**: one or more of the table below, and of the [admin API's](admin-api.md#scopes) (`read`, `config:apply`, ...)
  for HomePort's own API under `/api/admin/v1`.
- **Only from** (optional): networks it may be used from, like `192.168.1.0/24`.

**For an AI agent** is the same form preset for an agent: say what runs it ("Claude Code on my-pc") and the token is
named "Claude Code on my-pc for <you>"; it gets only admin API scopes, 7 days by default and at most 30. It starts
with `read` and `config:plan` ticked, so it reads and proposes, and every change waits for your approval on Admin > Access > **Agent plans**
(`admin create-token --agent` and the setup call start from the same two); tick
`config:apply` ("Make everyday changes without asking") to let it make Normal-risk changes itself. Those three come
first, and the rest are under **More permissions**. The page names each scope in plain words ("Propose changes for you
to approve"), with the scope's own name small next to it. Ticking `admin:high` asks you to
[confirm it's you](sso.md#confirming-sensitive-actions) and makes it end after 24
hours (unticking it gives *Works for* back what it had). See [admin-api.md](admin-api.md#agents) for what an agent token can and can never do. The same preset makes a
token for a **service integration** such as Rigging: choose *A service integration* and whose items it may change
(Rigging's, or another service's); it's named "Rigging on nas for <you>", may only touch tabs and gated apps that
owner has, and lasts 90 days by default ([admin-api.md](admin-api.md#owners)).

Making a token, of any kind, asks you to [confirm it's you](sso.md#what-else-asks-for-it): it keeps working when your
session ends or your password changes.

HomePort shows the token **once**, right after it's made (`hp_` and 43 more characters). Copy it then: HomePort keeps
only a SHA-256 fingerprint of it and its first 6 characters (`hp_` and three of the random ones, far too few to
matter), and can't show it again. **In use** lists every token that still works (never cut off). Each compact row
shows its name and first characters (`hp_WfR…`, to tell tokens apart), permissions, last use (the address is on hover),
and status and end date. Open a row to see its summary: name, kind, owner scope, who made it, when it was made, its
last use and address, and when it ends. **Ended and revoked** lists the rest, newest first, 50 at a time;
**Clear these** deletes them all. An ended token's page is read-only; it can't be used again. The form warns when a
token in use already has the name you type.

On a token's page, only the Admin it acts for can edit it. **Permissions** uses the same scopes and rules as making
it: agent and service tokens get only admin API scopes; service tokens never get `admin:high`; `logbook:write` goes
alone on Rigging's or SHIP's service token; `certificates:write` only goes on Rigging's, and only on these pages.
`signin:write` ([how people sign in](admin-api.md#how-people-sign-in)) only goes on a script's token, only here, and takes a
second step: your HomePort code or single sign-on with one. So does `address:write`
([HomePort's address](admin-api.md#address-and-network)), which also needs `read` and `admin:high`. You need to have one, also while HomePort doesn't ask for a second
factor elsewhere. `admin:high` can't be added here: make a new token. Any added permission
asks you to [confirm it's you](sso.md#confirming-sensitive-actions); removing permissions doesn't. **Allowed
networks** accepts up to 10 CIDRs, or single addresses; removing or widening the restriction also asks you to confirm.
Narrowing to fewer addresses doesn't.
Widening raises a security alert, and narrowing away from `config:plan` and `config:apply` turns off
**Apply without approval** on Rigging's service token. The audit log keeps old and new scopes and networks
(`apitoken.update`), as well as creation, extension, revocation and clearing (`apitoken.create`, `apitoken.extend`,
`apitoken.revoke`, `apitoken.clear`), without the token.

**Expiry** (on your own tokens) pushes a token's end date out to up to its kind's longest life from today (30 days
for an agent's, a year otherwise), so whatever uses it needs no new token; an `admin:high` one gets another 24 hours.
It asks you to confirm it's you. **Revoke** stops it at once and asks for confirmation; any Admin can revoke it.

## Tokens that never expire

A service that runs for good, like Rigging, can have a token without an end date, so it never needs rotating. Tick
**Never expires** when making a service integration's token, or open one and use **Never expire** under *Expiry*. Both ask
you to [confirm it's you](sso.md#confirming-sensitive-actions). A stolen token like this would work for good, so:

- only a **service token** can have it (not a script's or an AI agent's, and not one with `logbook:write`, which always
  ends within a year);
- it must be limited to **Only from** networks. You can change them later but not remove them. Private networks can be any
  size (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, IPv6 `fc00::/7`, link-local and loopback). Public ones can be at
  most a `/24` for IPv4 or a `/48` for IPv6, so that even ten of them cover only a few places. Anything else counts as
  public, `100.64.0.0/10` (carrier NAT, Tailscale) included: list the device's own address there. IPv4 addresses
  written as IPv6 (`::ffff:203.0.113.0/120`) follow the IPv4 limit, and Teredo addresses (`2001::/32`) can't be
  used at all. List the service's **single address** (`172.20.0.5/32`), not the whole Docker network or loopback range:
  behind a proxy that doesn't send the client's address, or a published port that hides it, callers from the internet
  can look like the Docker gateway or loopback, and a wide range would let them all in. If the service runs on the
  Docker host itself, its single address *is* the gateway or loopback, the same as those hidden callers. The proxy must
  then send the client's address, and HomePort must [trust the proxy](deploy.md#4-trusted-proxy-network) for it;
- it can't have [Apply without approval](#apply-without-approval) or `admin:high`. While one is on, the other is refused,
  whichever comes second.

HomePort checks the network rule again each time such a token is used. The list and the token's page show it as never
expiring, and there's no reminder for it. Making one is audited (`apitoken.never-expires`, next to `apitoken.create` or
`apitoken.extend`) and raises a security alert.

**Revoke** on its page works at once, without asking again. To give it an end date instead, use **Set end date** under
*Expiry*; that doesn't ask either. After a [backup restore](backup.md#api-tokens-after-a-restore) it ends in 90 days, in case it was revoked after the backup was made; turn
**Never expire** on again if you still want it.

On the server, `admin create-token --service ... --owns ... --from <networks> --never-expires` makes one
([admin-cli.md](admin-cli.md)).

## Apply without approval

For one-click wiring, an Admin can let **Rigging's service token** change Rigging's own tabs, categories and gated apps
directly. On *Admin > API tokens*, open Rigging's service token, turn on **Apply without approval** and
[confirm it's you](sso.md#confirming-sensitive-actions) (your single sign-on's two-step verification, or a code from
your authenticator app). Only the Admin the token acts for can turn it on; any Admin can turn it off. It's off by
default, each change is audited and raises the "Change without approval" [security alert](development.md#security-alerts),
and a backup restore turns it off again. What it covers and what still needs you:
[admin-api.md](admin-api.md#apply-without-approval).

## Scopes

| Scope | What it allows |
| --- | --- |
| `config:read` | `GET /api/v2/config`, `/api/v2/config/{key}` and `/api/v2/config/search/{term}`. Secrets read `***Secure***`, as for everyone. |
| `config:write` | `PUT /api/v2/config`, for the keys listed under [What `config:write` may change](#what-configwrite-may-change). Doesn't include reading; add `config:read` when the script reads too. |
| `homepage:read` | `GET` on the homepage widget routes, `/api/v2/homepage/...`, except the donation routes (they start a payment). |
| `forward-auth` | The Organizr-compatible forward-auth check, `/api/v2/auth/{group}` and its aliases, passes as an admin. |
| `admin` | Everything the Organizr API key can do, on every `/api/v2` route. Neither can add, change or delete an Admin or Co-Admin, or move anyone into or out of those groups (403): use *Admin > Users*, or the [admin API](admin-api.md#adminhigh) with an `admin:high` token. Neither can change the sign-in, directory, email and other settings an Admin [confirms](sso.md#what-else-asks-for-it), nor make Co-Admin the default group (403, see [below](#what-configwrite-may-change)). That differs from Organizr on purpose. |
| `metrics:read` | `GET /metrics`, HomePort's own Prometheus metrics (counts only, see [deploy.md](deploy.md#12-monitoring-and-reminders)). Nothing on `/api/v2` or the admin API, and `admin` doesn't include it. Listed under *HomePort itself* on the token form. |

Where a scope applies, the token is level 0 with no account of its own, like the API key without a session.
On any other route it counts for nothing: the answer is the one a caller without a token gets (Organizr's 401
"Not Authorized" envelope on routes that need a level). A token without `admin` is still not an admin for what a
route decides by level: `config:read` sees the config as a Co-Admin does (every secret `***Secure***`, the API key
included, and the HealthChecks plugin's check ids masked), and `config:write` may only change the keys below.

## What `config:write` may change

It rotates credentials; it never decides who can sign in, who sees what, where HomePort connects or what it trusts.
Only the keys listed here are accepted. Any other key, in the same request or alone, refuses the whole request with
`422` "`<key>` can't be changed with this token" and nothing is saved.

- The identity providers' client secrets and Entra's expiry: `oidcEntraClientSecret`, `oidcEntraClientSecretExpires`,
  `oidcSynologyClientSecret`.
- The app sign-on keys: `jellyfinToken`, `overseerrToken`, `overseerrFallbackPassword`.
- The homepage widgets' passwords and API keys: `plexToken`, `unifiPassword`, `qBittorrentPassword`, `ombiToken`,
  `embyToken`, `sonarrToken`, `radarrToken`, `lidarrToken`, `sabnzbdToken`, `nzbgetPassword`, `transmissionPassword`,
  `delugePassword`, `rTorrentPassword`, `uTorrentPassword`, `jdownloaderPassword`, `tautulliApikey`, `piholeToken`,
  `adGuardPassword`, `promPageToken`, `youtubeAPI`, `jackettToken`, `prowlarrToken`, `octoprintToken`,
  `uptimeKumaToken`, `healthChecksToken`, `couchpotatoToken`, `sickrageToken`, `traktClientSecret`, `jellyStatApikey`.
- Look and wording: `title`, `unsortedTabs`, `expandCategoriesByDefault`, `autoCollapseCategories`,
  `autoExpandNavBar`; the sign-in page's `oidcLoginLayout`, `loginResetText`, `loginForgotUsernameText`,
  `loginRegisterText`, `loginLinksNewTab`;
  the card headers and refresh times `homepageBookmarksHeader`, `homepageBookmarksHeaderToggle`,
  `homepageBookmarksRefresh`, `speedtestHeader`, `speedtestHeaderToggle`, `homepageSpeedtestRefresh`; the Pi-hole and
  AdGuard Home card options `homepagePiholeCombine`, `piholeHeaderToggle`, `homepagePiholeRefresh`,
  `adguardQueriesToggle`, `adguardQueriesBlockedToggle`, `adguardPercentToggle`, `adguardProcessingToggle`,
  `adguardDomainListToggle`, `adguardHeaderToggle`, `homepageAdGuardRefresh`.
- The homepage widgets' order: the `homepageOrder...` keys.

The secrets follow the same rule as for everyone: a credential only stays with the address it was saved for, and since
a `config:write` token can't change addresses, it can only replace the credential for the app already set up.

Never with `config:write`, even where a Co-Admin may: the API key (`organizrAPI`) and `organizrHash`; sign-in and trust
settings (`authBackend`, the directory's settings and `ldapBindPassword`, the identity providers' other settings and
the SSO auto-redirect, group mappings, `registrationPassword` and self-service, remember-me and lockout); any address
(`<app>URL` such as `speedtestURL`, the sign-in page's `loginResetUrl`, `loginForgotUsernameUrl` and
`loginRegisterUrl`, the calendar's iCal links); who sees what or whether it's on (the widgets' `homepage...Enabled` and
`homepage...Auth` keys, the plugins' `...-enabled` and `...-Auth-include` keys); the iframe policy (`sandbox`,
`iframeAllow`); certificate options
(`<app>DisableCertCheck`, `<app>UseCustomCertificate`); payment keys (`homepageDonateSecretToken`,
`homepageDonatePublicToken`); the Plex server id (`plexID`); Trakt's own access and refresh tokens; and any key
HomePort doesn't know. A token with `admin`, or the Organizr API key, may change those of the homepage, the portal's looks
and the plugins. **The others need a person**: on the admin pages, or signed in with `current_password`. `PUT /api/v2/config`
answers `403` with the key's name and changes nothing. Organizr lets its API key change everything; HomePort doesn't, on
purpose. Sending such a key back as it was, or masked, is fine, and
replacing the client secrets above keeps working.

## Using a token

Send it in the `Authorization` header (or in Organizr's `Token` header):

```bash
# printf is a shell builtin, so the token goes to curl on stdin and never shows up in the process list.
printf 'header = "Authorization: Bearer %s"\n' "$HOMEPORT_TOKEN" |
  curl --config - https://homepage.example.com/api/v2/config/title
```

Avoid `curl -H "Authorization: Bearer ..."`: anything on a command line can be read by other users of the machine
(for example with `ps`).

Never put it in the URL: unlike the API key, a token isn't read from `?apikey=`, since addresses end up in proxy logs.

### Example: rotating the Entra client secret

A token with only `config:write`, for the NAS script that renews the Entra app's client secret and tells HomePort:

```bash
#!/bin/bash
# Both secrets come from files only the script's user can read, never from the command line:
# the token HomePort showed once, and the new client secret the renewal step just wrote.
set -eu
umask 077
HOMEPORT_TOKEN="$(cat /path/to/secrets/homeport-token)"
NEW_SECRET="$(cat /path/to/secrets/entra-new-client-secret)"
EXPIRES="$1"             # its end date, YYYY-MM-DD (not a secret)

BODY="$(mktemp)"
trap 'rm -f "$BODY"' EXIT
# Entra client secrets contain no quotes or backslashes, so they can go into the JSON as they are.
printf '{"oidcEntraClientSecret": "%s", "oidcEntraClientSecretExpires": "%s"}' "$NEW_SECRET" "$EXPIRES" > "$BODY"

# printf is a builtin, so the token reaches curl on stdin; --data @file reads the body from the protected file.
printf 'header = "Authorization: Bearer %s"\n' "$HOMEPORT_TOKEN" |
  curl --config - --fail --silent --show-error -X PUT \
    -H "Content-Type: application/json" \
    --data "@$BODY" \
    https://homepage.example.com/api/v2/config
```

HomePort answers `{"response":{"result":"success","message":"Config items updated",...}}` and the audit log has a
`config.update` entry by `API token: NAS secret rotation` naming the two keys (never their values). A `401` means the
token ended, was revoked, or lacks `config:write`; a `422` "`<key>` can't be changed with this token" names a key
outside the list above. The same script works with the API key (put `header = "Token: <key>"` on curl's stdin instead),
as it did with Organizr.

## When a token stops working

- It ended (**Works for** ran out) or was revoked.
- The admin who made it is no longer an Admin, or their account is locked (they work again after that). Disabling the
  account on the Users page or with the API revokes its tokens for good: make new ones after enabling it again. Enabling
  revokes any that are still there. When SHIP disabled the account, its tokens are only paused. Deleting the account
  deletes them.
- It has **Only from** networks and the request came from elsewhere.
- The address it comes from sent 10 tokens HomePort didn't accept in 15 minutes; tokens from that address are then
  refused until the window has passed. Behind a reverse proxy, set `HomePort__TrustedProxyNetworks__0` so HomePort sees
  the real client address ([development.md](development.md#bootstrap-settings)).

A token is checked when a request arrives and again when its change is saved, so the same answer can come for a request that
was already under way; nothing was changed then. A body sent to `/api/v2` has two minutes to arrive, else the answer is `408`.

A known token that's refused (ended, revoked, owner locked, disabled or no longer an admin) leaves an `apitoken.refused` entry in the audit
log: a script to update, or a token someone else has. Unknown tokens are only logged, with the client address.

## What a token never does

- Sign anyone in. It sets no cookie, starts no session and grants nothing on HomePort's own pages or the native
  forward-auth check (`/auth/check`), nor on the built-in gate.
- Get stored, logged or audited. Only its fingerprint and its first 6 characters are in the database.
