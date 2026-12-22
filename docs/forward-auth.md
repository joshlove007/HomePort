# Forward auth

A reverse proxy (nginx, Traefik, Caddy) can ask HomePort whether the browser behind a request may open an app. HomePort
answers from the person's HomePort session, so the apps behind the proxy need no sign-in of their own and see who is
calling in a header.

There are two endpoints:

| Endpoint | For | Answers |
| --- | --- | --- |
| `/auth/check?group=N` | New setups (nginx `auth_request`, Traefik `forwardAuth`, Caddy `forward_auth`) | `200` allowed, `401` not signed in (with a sign-in link), `403` signed in but not allowed |
| `/api/v2/auth/N` | An existing Organizr gate, unchanged | `200` allowed, `401` anything else |

Both accept any HTTP method, need no request body, never set a cookie and contact no other service (DNS only for
host names an admin allowed in allow and deny lists). To have HomePort proxy the apps itself instead, see the [built-in gate](gate.md).

## Before you start

- **Share the Organizr cookie with the apps.** HomePort's own session cookie never leaves HomePort's host
  (`__Host-homeport_session`), so the checks read the Organizr-compatible `organizr_token_<uuid>` cookie, which the
  browser only sends to `sonarr.example.com` when it is set on the parent domain: `HomePort__CookieDomain=.example.com`.
  Without it every check sees a guest. With it, that cookie only counts here, never as a sign-in on HomePort's own
  pages (*Admin > Sign-in > Organizr compatibility*), so an app that steals it can pass the gate as that person but
  can't open HomePort. Don't turn on *Keep the Organizr cookie on this host only* there while a proxy relies on these
  checks.
- **Trust the proxy.** HomePort only believes `X-Forwarded-*` headers (client address, scheme, host, original URL)
  from `HomePort__TrustedProxyNetworks`, loopback by default. Add the proxy's network, for example
  `HomePort__TrustedProxyNetworks__0=172.16.0.0/12` for a proxy container on the Docker bridge.
- **Set the public address.** Sign-in links are built from `HomePort__PublicUrl` (`https://homepage.example.com`).
  Without it HomePort uses the `Host` the proxy called it by (never a forwarded or `X-Original-Host` header), which is
  often an internal one.
- **List the protected hosts** in Admin > Access > Forward auth (`sonarr.example.com`, or `*.example.com`). After
  signing in, people are only sent back to those hosts and to HomePort itself; any other return URL is dropped.

## Groups

`group` is the highest group allowed, the same numbers Organizr uses:

| Group | Meaning |
| --- | --- |
| `0` | Admin |
| `1` | Co-Admin |
| `2` | Super User |
| `3` | Power User |
| `4` | User |
| `5`+ | Custom groups |
| `998` | Anyone signed in (the default for `/auth/check`) |
| `999` | Everyone, guests included |

A name instead of a number means the group of the first tab whose name contains it (ignoring case), or `0` when no tab
does. Blocked and disabled accounts have no valid session, so they only pass `999`, as guests.

## `/auth/check`

| Query | Meaning |
| --- | --- |
| `group` | The threshold above. Default `998`. |
| `rd` | Optional page to return to after signing in. Otherwise HomePort builds it from `X-Forwarded-Proto`, `X-Forwarded-Host` and `X-Forwarded-Uri` (or `X-Original-URI`), only when the request comes from a trusted proxy. Either way it must be on a protected host (or HomePort's public host); an `X-Forwarded-Host` that isn't one gives a link without `rd`. These endpoints are the only place HomePort reads `X-Forwarded-Host`. |
| `redirect=1` | Answer a `302` to the sign-in page instead of the `401`, for proxies that pass the check's answer to the browser (Traefik, Caddy). |

On `200` the response carries `Remote-User` (the short user name), `Remote-Email` (the primary address),
`Remote-Groups` (the group's name) and `Remote-Name` (the display name, else the user name) for signed-in people. On `401` it carries `X-HomePort-Signin` with the absolute sign-in URL, for example
`https://homepage.example.com/signin?rd=https%3A%2F%2Fsonarr.example.com%2Fcalendar%3Fweek%3D2`; only the `rd` value
is percent-encoded, so the return URL survives with its query string. A `403` has neither: the person is signed in,
sending them to the sign-in page wouldn't help. The install API key and [API tokens](api-tokens.md) grant nothing here.

### nginx

nginx's `auth_request` treats a redirect from the check as an error, so HomePort answers `401` and nginx redirects with
the link HomePort put in `X-HomePort-Signin`:

```nginx
server {
    listen 443 ssl;
    server_name sonarr.example.com;

    location / {
        auth_request /homeport-auth;
        auth_request_set $homeport_signin $upstream_http_x_homeport_signin;
        auth_request_set $homeport_user $upstream_http_remote_user;
        auth_request_set $homeport_email $upstream_http_remote_email;
        auth_request_set $homeport_groups $upstream_http_remote_groups;
        auth_request_set $homeport_name $upstream_http_remote_name;
        error_page 401 = @homeport_signin;

        # Always set all four, so a browser can't send its own. An empty value (a guest) drops the header.
        proxy_set_header Remote-User $homeport_user;
        proxy_set_header Remote-Email $homeport_email;
        proxy_set_header Remote-Groups $homeport_groups;
        proxy_set_header Remote-Name $homeport_name;
        proxy_pass http://sonarr:8989;
    }

    location = /homeport-auth {
        internal;
        proxy_pass http://homeport:8080/auth/check?group=4;
        proxy_pass_request_body off;
        proxy_set_header Content-Length "";
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header X-Original-URI $request_uri;
    }

    location @homeport_signin {
        return 302 $homeport_signin;
    }
}
```

Apps behind the proxy trust `Remote-User`, `Remote-Email`, `Remote-Groups` and `Remote-Name`, so every example sets or removes all four
on every request: otherwise a browser could send them itself, for example on a page that allows guests (`group=999`),
where HomePort answers without them.

Set `X-Forwarded-For` to `$remote_addr` (not `$proxy_add_x_forwarded_for`) so the browser can't add addresses of its
own; HomePort uses the last entry either way.

### Traefik

```yaml
http:
  middlewares:
    homeport:
      forwardAuth:
        address: "http://homeport:8080/auth/check?group=4&redirect=1"
        authResponseHeaders: ["Remote-User", "Remote-Email", "Remote-Groups", "Remote-Name"]
    # An empty value removes the header: drop whatever the browser sent before HomePort's answer is copied in.
    homeport-clear:
      headers:
        customRequestHeaders:
          Remote-User: ""
          Remote-Email: ""
          Remote-Groups: ""
          Remote-Name: ""
  routers:
    sonarr:
      rule: "Host(`sonarr.example.com`)"
      middlewares: ["homeport-clear", "homeport"]
      service: sonarr
```

Traefik sends `X-Forwarded-Proto`, `-Host`, `-Uri` and `-For` itself and passes the `302` to the browser.

### Caddy

```caddyfile
sonarr.example.com {
    # `route` keeps this order (Caddy otherwise runs forward_auth before request_header):
    # drop whatever the browser sent, then forward_auth copies HomePort's values in.
    route {
        request_header -Remote-User
        request_header -Remote-Email
        request_header -Remote-Groups
        request_header -Remote-Name
        forward_auth homeport:8080 {
            uri /auth/check?group=4&redirect=1
            copy_headers Remote-User Remote-Email Remote-Groups Remote-Name
        }
        reverse_proxy sonarr:8989
    }
}
```

## `/api/v2/auth/N` (Organizr compatible)

The Organizr forward-auth endpoint as docs/spec/api/auth.md describes it, so an existing gate keeps working:

- Routes `/api/v2/auth`, `/api/v2/auth/{group}`, `/api/v2/auth/{group}/{type}`, `/api/v2/auth/{group}/{type}/{ips}`,
  the same under `/api/v2/organizr-auth`, `/api/v2/auth-{group}`, and `?group=N` on any of them (the query wins).
  `GET /api/?v1/auth&group=N` redirects to `/api/v2/auth?group=N`. A missing group means `0`.
- The caller is the HomePort session cookie (only on HomePort's own host, or an older version's copy on the parent
  domain), else `organizr_token_<uuid>`, else the install API key (`Token` header or
  `apikey` query, as `Organizr API` at level 0) or an [API token](api-tokens.md) with the `forward-auth` or `admin` scope (as `API token: <name>` at level 0), else a guest. An `organizr_token_<uuid>` that isn't valid makes the
  caller a guest whose email reads `guest@guest.com` (in `data.email` and `X-Organizr-Email`), as in Organizr. No account may have that address (auth-and-sso.md §9 item 18).
- Allowed: `200` with Organizr's JSON envelope and `X-Organizr-User`, `X-Organizr-Email`, `X-Organizr-Group` (plus
  `Remote-User`, `Remote-Email`, `Remote-Groups`, `Remote-Name` for signed-in people). `X-Organizr-User` is always the
  short user name and `X-Organizr-Email` the primary address, whatever display name or principal name the account has. Anything else: `401`. Header values keep visible
  ASCII and inner spaces as they are; `%`, control characters, non-ASCII letters and leading or trailing spaces are
  percent-encoded as UTF-8 (`josé` becomes `jos%C3%A9`, a literal `jos%C3%A9` becomes `jos%25C3%25A9`), so two
  different names never produce the same header.
- Allow and deny lists: `{type}` is `whitelist`/`white`/`w`/`wl`/`allow` or `blacklist`/`black`/`b`/`bl`/`deny`,
  `{ips}` a comma list; `?whitelist=` and `?blacklist=` work on every form. Every entry counts (none are dropped from a
  long list) and is matched exactly against the client address. A host name in a list is only looked up (A records) when an admin listed it under *Host names the lists
  may look up in DNS* (Admin > Access > Forward auth, setting `gate.resolvableHostNames`, empty by default, at most
  50). Any other host name is never looked up and matches nobody, on allow and deny lists alike. A listed name's answer
  is kept for 5 minutes (10 seconds when DNS says it doesn't exist; timeouts and errors aren't kept); after that the old
  answer is still used while one lookup refreshes it in the background, until it is 10 minutes old. Requests asking
  about the same name at once share one lookup, which times out after 2 seconds, and the names of one list are looked
  up together, within 3 seconds in all. When a listed name has no usable answer (the lookup timed out or failed, or the
  3 seconds ran out), a deny list treats it as listed and an allow list as not listed, so a failing
  lookup denies rather than lets anyone through.
- "Traefik mode" (Admin > Access > Forward auth, imported from Organizr's `traefikAuthEnable`, or a request header
  `X-Forwarded-Server: traefik` from a trusted proxy): a denial is an empty `401` with a `Location`. With a portal URL
  set there it is `<portal URL>?return=<original URL>` as in Organizr (added before any `#fragment`); without one it is
  HomePort's sign-in page, `<HomePort>/signin?rd=<original URL>`, which brings people back after signing in. The original
  URL comes from a trusted proxy's forwarded headers and is only included for protected hosts.

### Josh's organizr-gate

The nginx gate in front of the NAS apps (docs/spec/compatibility.md §A item 11) works against HomePort without changes
to its config:

- It calls `/api/v2/auth/0`, `/3` and `/4` with the browser's `Cookie` header, `Host: homepage.<domain>`, `X-Real-IP`,
  `X-Forwarded-For` and `X-Forwarded-Proto: https`, and no body. HomePort answers `200` or `401` the same way.
- Import the Organizr install so HomePort keeps its `uuid`: the gate's browsers then carry `organizr_token_<uuid>`
  under the same name. Set `HomePort__CookieDomain=.<domain>` so that cookie reaches the gate. HomePort's own session
  cookie stays on HomePort's host; the first visit after updating from a version that shared it moves it there and
  deletes the parent-domain copy, without signing anyone out.
- Add the gate's network to `HomePort__TrustedProxyNetworks` so the client address comes from its `X-Forwarded-For`
  (it only matters for allow/deny lists and the optional "same address" session rule; the gate uses neither).
- On `401` the gate sends people to the portal's root, as before. The LAN bypass (`satisfy any`) stays in nginx.
- To return people to the page they asked for, switch a location to `/auth/check` as in the nginx example above.
- To retire the gate, the [built-in gate](gate.md#importing-gate-rules) takes its hosts, LAN bypass, LAN-only hosts and
  per-path rules from a small import file. These endpoints decide by group only; LAN-only and path rules exist only in
  the built-in gate.

### Jellyfin's cookie without the built-in gate

With an nginx gate (or no gate) in front of Jellyfin, HomePort hands Jellyfin's session over the way Organizr did:
`jellyfin_credentials` on the shared cookie domain, readable by scripts because the HomePort SSO plugin reads it with
`document.cookie` ([sso.md](sso.md#jellyfins-cookie)). Every host under that domain gets it, so the scripts of every
app there, and any XSS in any of them, can read a working Jellyfin access token. The gate doesn't help: it only
decides who reaches an app, while the cookie sits in the browser for every sibling host. HomePort can't make it
host-only from its side either, since a browser only takes a host-only cookie from the host itself, and HomePort
answers as the portal; only a response from Jellyfin's own host can set one, which is what the built-in gate does.

In order of how much they help:

1. **Put Jellyfin behind the built-in gate** ([gate.md](gate.md#jellyfins-hand-off)), even if every other app stays
   on nginx: one host on HomePort's gate is enough. Its host then gets a host-only copy through a short round trip to
   HomePort whenever the parent-domain one is gone, so together with a short lifetime (3, below) the token only sits on
   the parent domain for a few minutes after each sign-in. Open mode suits Jellyfin (its apps sign in on their own).
2. **Narrow the cookie domain.** `HomePort__CookieDomain` decides where every shared cookie goes. Only the portal, the
   apps forward auth protects and Jellyfin and Seerr need it; hosts outside it (a wiki, a test app, anything you
   trust less) never see the token. Moving apps under their own parent (`homepage.apps.example.com`,
   `jellyfin.apps.example.com`, cookie domain `.apps.example.com`) is the way to do that, at the cost of new host
   names, certificates and redirect URIs.
3. **Shorten its exposure.** *Shared cookie lifetime* on *Admin > App sign-on* (`/admin/sso/apps`, Jellyfin; `cookieMinutes` in
   `sso.jellyfin`, 0 to 43,200 minutes; 0 keeps it as long as the HomePort session). The cookie then expires after
   that many minutes, which limits how long the token sits on the parent domain where other apps' scripts can read
   it. It is not a Jellyfin session timeout: the plugin only looks at the cookie when a Jellyfin page loads, so a
   Jellyfin tab that stays open stays signed in, and the session it handed over is cleaned up from the browser at the
   next Jellyfin page load after the cookie is gone (people get it back at their next HomePort sign-in). Nor does it
   limit the token's own life: a token read meanwhile keeps working until Jellyfin ends that session (sign the device
   `HomePort_...` out on Jellyfin's *Dashboard > Devices*). Behind the built-in gate the hand-off keeps working after
   the cookie expires, so there a few minutes is enough.

Seerr's `connect.sid` is HttpOnly, so scripts can't read it; any app server under the domain still receives it (see
[which cookies an app sees](gate.md#headers-and-cookies)).

### Trying it next to Organizr

While Organizr still runs on the same parent domain, keep `HomePort__CookieDomain` empty. After the import HomePort
writes `organizr_token_<uuid>` under Organizr's own name, and `jellyfin_credentials` and `connect.sid` under the names
Organizr uses: on the shared domain each sign-in to HomePort would replace Organizr's (signing people out of Organizr,
or into Jellyfin and Seerr as whoever last signed in to HomePort in that browser), and a HomePort sign-out would delete
them. What you can check before the switch, and how, is in
[cutover.md](cutover.md#forward-auth-the-gate-and-app-sign-on-before-the-switch).

## Speed and caching

A proxy asks about every request a browser makes, images and scripts included, so the checks skip HomePort's usual
per-request session handling and keep each valid session in memory for **5 seconds** (at most 10,000 at a time; the
list is cleared when full), and never past the end of that session or of the cookie that named it. A typical check is a cookie decryption and a dictionary lookup. Signing out, revoking
sessions, locking, disabling or deleting an account, or changing someone's group or security stamp in HomePort drops
what the cache holds, so forward auth sees it at once. That includes the [admin](admin-cli.md) and import commands,
which run as processes of their own: when they change access they write a new stamp to the database, and every check
first asks SQLite whether anything was committed since it last looked (`PRAGMA data_version` on a connection HomePort
keeps open for this, no table read) and only then reads that stamp again, once for all the checks waiting on it. Only
a change made directly in the database waits up to 5 seconds.

## How this differs from Organizr

- The client address comes from `X-Forwarded-For` only when the request comes from a trusted proxy, and then it is the
  entry that proxy added (the last one), not the first: the first can be written by the browser and would let anyone
  match an allow list. `Client-IP`, `X-Forwarded`, `Forwarded-For` and `Forwarded` are not read. With a single proxy
  that sets `X-Forwarded-For`, like the organizr-gate, the result is the same.
- Organizr looks up every host name in an allow or deny list; HomePort only the ones an admin listed. The lists are
  part of the request URL, which anyone can send through the proxy, so looking up whatever they contain would let
  strangers make HomePort query DNS for names of their choosing.
- No cookies are set on these answers (Organizr may delete a stale session cookie or set `organizr_user_uuid` there;
  nginx discards both anyway).
- HomePort is always set up, so it never answers "Organizr is not setup".
