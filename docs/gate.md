# Built-in gate

HomePort can do the job of an nginx forward-auth gate itself: your reverse proxy (DSM's, for example, which can't call
an auth endpoint) sends the gated hosts to HomePort, and HomePort decides from the HomePort session who may open each
app and proxies the request with Microsoft's [YARP](https://github.com/dotnet/yarp). Rules live in HomePort's database
and are edited on **Admin > Gate**; a change applies at once, without a reload or a config file.

It is **off by default**. Nothing changes for any host until an Admin turns it on and adds apps. The
[forward-auth endpoints](forward-auth.md) keep working either way.

## Before you turn it on

- **`HomePort__PublicUrl`** must be set (`https://homepage.example.com`). The gate sends people to the sign-in page
  there; without it the gate stays off. HomePort's own host is never proxied, even if an app lists it.
- **Trust the proxy.** Add your reverse proxy's network to `HomePort__TrustedProxyNetworks` so HomePort sees the real
  client address (`X-Forwarded-For`), `https` and the public host name. LAN rules use that address, and only a trusted
  proxy can set it.
- **The proxy must keep the host.** HomePort picks the app by the request's host (or a trusted proxy's
  `X-Forwarded-Host`). In DSM, point each gated host at HomePort's port and keep the default headers.
- **Share the session** with `HomePort__CookieDomain=.example.com`, so the browser sends HomePort's cookie to
  `sonarr.example.com`. Apps on another parent domain, or apps you want isolated, use the
  [host-only cookie](#host-only-cookie) instead.

## Apps

| Field | Meaning |
| --- | --- |
| Host | The public host name people open, `sonarr.example.com`. One app per host. |
| Backend URL | Where the app really runs, `http://192.168.1.10:8989`. Loopback, link-local and `localhost` backends need **Allow a local backend**. |
| Accept any certificate | For an https backend with a self-signed certificate (a NAS). |
| Mode | `gate`, `lan` or `paths`, below. |
| Highest group allowed | 0 Admin, 1 Co-Admin, 2 Super User, 3 Power User, 4 User, custom groups, 998 anyone signed in. |
| Also allow users / groups | People or groups let in even though their group is above the threshold, picked from the existing users and groups (stored by id, so a rename changes nothing). |
| LAN networks | For `lan` mode; empty uses the gate's own LAN list (Admin > Gate). |
| Paths that need sign-in | For `paths` mode, such as `/admin`. |
| Send the public host name | On by default (`Host: sonarr.example.com`); off sends the backend's own. |
| Host-only cookie | See [below](#host-only-cookie). |
| Pass the Organizr cookie | Off by default; see [Headers and cookies](#headers-and-cookies). |
| Enabled, Maintenance | A disabled app is HomePort's again; maintenance shows a 503 page with your message. |

### Modes

- **gate**: every request needs someone signed in and allowed.
- **lan**: clients on a LAN network pass without signing in; everyone else as in `gate`. The client address is the
  connection's, or the `X-Forwarded-For` entry a trusted proxy added. A forwarded header from anyone else is ignored,
  and a trusted proxy's own address never counts as LAN: when a trusted proxy sends no usable `X-Forwarded-For`, the
  client is unknown and has to sign in. IPv4 networks and addresses may also be written in IPv6 form
  (`::ffff:192.168.0.0/120`); they match IPv4 clients either way. `0.0.0.0/0` (or `::ffff:0.0.0.0/96`) isn't
  accepted as a LAN.
- **paths**: only the listed path prefixes need sign-in, by whole segments and ignoring case (`/admin` covers
  `/admin/users` and `/ADMIN`, not `/administrator`). Anything a backend might read differently than HomePort (an
  encoded slash, a backslash, `//`, a `;` parameter, `.` or `..` segments, trailing dots or spaces) counts as
  protected.

### Who gets what

| Caller | Browser asking for a page | Anything else |
| --- | --- | --- |
| Allowed | The app | The app |
| Not signed in | `302` to `<PublicUrl>/signin?rd=<the page>`, back to the page afterwards | `401` |
| Signed in, not allowed | `403` page | `403` |

The caller is the HomePort session cookie, else the Organizr-compatible cookie, exactly as forward auth reads them
(cached a few seconds, dropped at once on sign-out, revocation, a lock or a group change). The Organizr cookie is
`SameSite=None`, so on a request another site's page made (`Sec-Fetch-Site: cross-site`) only HomePort's own cookie
counts. The install API key grants nothing here.

## Headers and cookies

On the way to the app HomePort:

- removes identity headers the browser sent (`Remote-*`, `X-Remote-*`, `X-HomePort-*`, `X-Organizr-*`,
  `X-Auth-Request-*`, `X-Forwarded-User`, `-Email`, `-Groups`, `-Preferred-Username`, `X-WebAuth-User`) and
  `Forwarded`, `X-Real-IP`, `X-Original-*`, and every header whose name contains an underscore (as nginx does by
  default: CGI and WSGI apps read `Remote_User` and `Remote-User` as the same `HTTP_REMOTE_USER`);
- sets `Remote-User`, `Remote-Email` and `Remote-Groups` (the group's name) for an allowed, signed-in person, encoded as
  in [forward auth](forward-auth.md); guests let in by `lan` or `paths` get none;
- sets `X-Forwarded-For` (the client), `-Proto`, `-Host` and `X-Real-IP`, replacing whatever came in;
- drops HomePort's own credentials: the HomePort session cookie (`homeport_session`), the gate's handshake and
  host cookies (`__Host-homeport_gate_state`, `__Host-homeport_gate`, or the names without `__Host-`) and HomePort's antiforgery cookie, always; and the
  Organizr-compatible `organizr_token_<uuid>` unless the app has **Pass the Organizr cookie** on (for Organizr-era apps
  that read it). These names, and the `C1`, `C2`, ... chunks ASP.NET splits a large session cookie into, are matched ignoring case, as
  HomePort reads them when it signs someone in. Every other
  cookie passes, including the SSO cookies HomePort sets so the apps can sign people in
  (`connect.sid` for Seerr, `jellyfin_credentials` for Jellyfin, `mpt` for Plex) and the apps' own cookies.

On the way back, gated responses get `Cache-Control: private, no-cache` (unless the app said `no-store`), so a browser
checks access again before reusing them. That includes open `paths` pages asked for by someone signed in (the app gets their
`Remote-*` headers); only anonymous requests for open pages keep the app's own caching, with `Cookie` and
`Sec-Fetch-Site` added to their `Vary` (the Organizr cookie doesn't count on cross-site requests) so no cache hands a
guest's copy to someone signed in (or the other way round). HomePort's own security
headers are not added to the app's responses. WebSockets and streaming pass through, and request bodies have no size
limit on gated hosts (Kestrel's usual 30 MB doesn't apply), so large uploads reach the app as they arrive.

## Host-only cookie

With **Host-only cookie** on, the app's host doesn't read the shared portal session at all. A browser without the
app's own cookie goes through a short handshake:

1. The gate redirects to `<PublicUrl>/gate/handshake?app=<id>&state=..&rd=<page>` and sets a short-lived state cookie on
   the app's host.
2. HomePort (signing the person in first if needed) issues a code that is good once, for 60 seconds, for this app,
   this session and that state, and redirects to `/.homeport/handshake?code=..&rd=<path>` on the app's host,
   always on HomePort's scheme and that scheme's default port (443 for https; 80 only when HomePort itself is http).
3. The gate redeems the code (only one request can), checks the state cookie, sets the host cookie (`HttpOnly`,
   `Secure`, `SameSite=Lax`, this host only, at most 8 hours and never past the session) and returns to the page.

When HomePort's public URL is https, both cookies are named `__Host-homeport_gate_state` and `__Host-homeport_gate`
(`Secure`, `Path=/`, no `Domain`). Browsers only accept a `__Host-` cookie from the host itself, so a page on a sibling
subdomain can't plant one, and a cookie under the plain name is ignored. The gate reads its cookies by their exact name
(case-sensitive, so a planted `__HOST-homeport_gate` doesn't count), and treats two cookies whose names differ only in
case as no cookie at all. Only an http public URL uses the plain names.

**Host-only cookie apps must be reachable on the default port.** The code always goes back to
`https://<app host>/` (no port), whatever port the browser used or a link names, so no other service on the same host
can receive it (cookies aren't port-scoped). Behind the reverse proxy, the usual setup, that is already the case;
Admin > Gate warns if such an app's host names a port.

**Apps on another site open in their own window.** The handshake cookies are `SameSite=Lax`, which browsers don't send
inside a frame whose page is on another site. So a host-only cookie app on another registrable domain than HomePort
(`media.other.net` next to `homepage.example.com`) can't sign in inside a HomePort iframe tab: make its tab a
new-window tab. Admin > Gate warns about such apps and names the iframe tabs that show them (tabs whose URL is an
absolute URL on that host; the site is worked out without the public suffix list, so treat it as a hint). Apps on
HomePort's own site work in iframe tabs either way.

**Iframe tabs of gated apps need `allow-same-origin`.** Every tab's "Security inside HomePort" preset (tab editor,
Advanced) has it: Recommended (the default for every tab), Strict, and Compatible with the default portal list. Only a
Custom tab (or a changed `portal.sandbox`) can leave it out, and then a gated app can't load: its files are requested
from an opaque origin, without the HomePort sign-in cookie, and the gate answers 401. See [development.md](development.md#iframe-security) for what each preset allows.

The cookie names the session, so signing out or revoking the session ends it too. Return URLs never leave the app's
host. `/.homeport/` on a gated host belongs to the gate.

## Health, maintenance and logs

- Every enabled backend is checked once a minute (an HTTP GET with a 5 second limit, four at a time). Any HTTP answer is
  "up"; a refused connection or a timeout is "down". The status shows on Admin > Gate.
- When the app can't be reached, people see a HomePort "App unavailable" page (503) instead of an error; with
  Maintenance on, the maintenance page. These pages (and the 403 page) may be framed by HomePort's own origin from
  `PublicUrl`, so they show inside iframe tabs, and by no other site.
- Decisions are logged at Debug; denied requests are counted per app per hour on the admin page. Every admin change is
  in the audit log.

## Who can change it

Only Admins change the gate (it decides who reaches other apps); Co-Admins can see the page. The settings are
`gate.proxyEnabled` and `gate.lanNetworks` in the `gate` section; apps are rows in `GatedApps`.

## Compared with organizr-gate

| | organizr-gate (nginx) | Built-in gate |
| --- | --- | --- |
| LAN bypass | nginx `satisfy any` | `lan` mode, only from addresses a trusted proxy vouched for |
| Denied, not signed in | Redirect to the portal's root | Sign-in page, then back to the page asked for |
| Denied, signed in | Same redirect | A 403 page |
| Rules | A generated config and a reload | Admin > Gate, applied at once |

The organizr-gate's `gate_conf.py` format isn't described in the spec, so there is no importer for it yet; enter the
hosts on the admin page.
