# Built-in gate

HomePort can do the job of an nginx forward-auth gate itself: your reverse proxy (DSM's, for example, which can't call
an auth endpoint) sends the gated hosts to HomePort, and HomePort decides from the HomePort session who may open each
app and proxies the request with Microsoft's [YARP](https://github.com/dotnet/yarp). Rules live in HomePort's database
and are edited on **Admin > Gate**; a change applies at once, without a reload or a config file.

It is **off by default**. Nothing changes for any host until an Admin turns it on and adds apps. The
[forward-auth endpoints](forward-auth.md) keep working either way. Using a reverse proxy of your own instead? See
[Gate or any proxy?](#gate-or-any-proxy) for what it can and can't do with HomePort's rules.

## Before you turn it on

- **`HomePort__PublicUrl`** must be set (`https://homepage.example.com`). The gate sends people to the sign-in page
  there; without it the gate stays off. HomePort's own host is never proxied, even if an app lists it.
- **Trust the proxy.** Add your reverse proxy's network to `HomePort__TrustedProxyNetworks` so HomePort sees the real
  client address (`X-Forwarded-For`) and `https` (`X-Forwarded-Proto`). LAN rules use that address, and only a trusted
  proxy can set it.
- **The proxy must keep the host.** HomePort picks the app by the request's `Host` header, the name the proxy routed
  by. It doesn't use `X-Forwarded-Host` for that, even from a trusted proxy: many proxies (DSM's among them) pass on
  whatever the client sent there. In DSM, point each gated host at HomePort's port and keep the default headers; in
  nginx, `proxy_set_header Host $host;`.
- **Pick how an app's host knows who you are.** HomePort's own session cookie never leaves HomePort's host (it's
  `__Host-homeport_session`, whatever the cookie domain). So an app on a host the shared Organizr-compatible cookie
  doesn't reach (no `HomePort__CookieDomain` over it, or *Keep the Organizr cookie on this host only*) always signs in
  with the [host-only cookie](#host-only-cookie) handshake, whatever the app's own setting says. That's the
  recommended way anyway: a short hand-shake per app host, no shared cookie domain needed. Otherwise the gate reads the
  `organizr_token_<uuid>` cookie, which reaches `sonarr.example.com` with `HomePort__CookieDomain=.example.com`.
  A shared domain also sends every app's parent-domain cookies to every gated app; see
  [which cookies an app sees](#headers-and-cookies).

## Apps

**Add app**, or an app's pencil, opens it in a panel on the right, in five sections: **Where it runs** (host, backend,
certificate, local backend), **Who gets in** (mode, group, allow lists, LAN networks), **Path rules**, **Inside HomePort**
(framing, redirect fix, the HomePort bar) and **Advanced** (host name, cookies, timeouts, enabled, maintenance). Who gets in opens
first, with a summary at its top that is worked out again as the fields change: who gets in on the LAN and elsewhere,
and for every path rule (`On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere: Admin → User, plus bob, signed
in · /admin: Admins only, signed in, even on your LAN`). It asks the gate's own rules what each path needs, so it says
what the gate does. Where the gate is stricter than those lines, the summary says so too: another letter case of a
rule's path (`/api in another letter case (/API): ...`) and paths a backend might read more than one way (with
`%`-escapes, `\`, `;`, `//` or a part ending in a dot) get every answer that could apply. The table shows the same summary as the tooltip of an app's **Sign-in**. Escape, Cancel or a click beside
the panel closes it, asking first if something changed; focus goes back to the button that opened it.

| Field | Meaning |
| --- | --- |
| Web address | The public host name people open, `sonarr.example.com`. One app per host. |
| Where the app listens | The app's own address on your network, `http://192.168.1.10:8989`. Loopback, link-local and `localhost` backends need **Allow a local backend**, and so does a name that resolves to one: the gate, its health check and the address test won't connect to it without the tick. |
| Accept any certificate | For an https backend with a self-signed certificate (a NAS). |
| Sign-in | **Everyone signs in**, **No sign-in at home, sign-in from outside**, **Only from home, no sign-in**, **Sign-in only on some paths** or **Anyone on the internet, no sign-in** (`gate`, `lan`, `lan-only`, `paths` and `open` in an [import file](#importing-gate-rules)), below. |
| Who gets in | The highest group allowed: 0 Admin, 1 Co-Admin, 2 Super User, 3 Power User, 4 User, custom groups, 998 anyone signed in (every group but Guest, 999, which only gets in through the allow lists). The editor shows them by name ("Users and above", "Anyone signed in"), never by number. A new app starts at anyone signed in (the tab editor's apps follow their tab's group instead); the summary under **Who gets in** says who that lets in where (LAN clients the mode lets through, open or public paths and path rules with a group of their own don't use it), so pick the group the app is meant for. Imported apps take the group their file gives. |
| Also allow users / groups | People or groups let in even though their group is above the threshold, picked from the existing users and groups (stored by id, so a rename changes nothing). |
| LAN networks | For `lan` and `lan-only` modes and LAN-only path rules; empty uses the gate's own LAN list (Admin > Gate). Only your own networks are accepted, see [LAN networks](#lan-networks). |
| Paths that need sign-in | For `paths` mode, such as `/admin`. |
| Path rules | Optional, in any mode: path prefixes with their own rule, see [Path rules](#path-rules). |
| Send the public host name | On by default (`Host: sonarr.example.com`); off sends the backend's own. |
| Host-only cookie | On for new apps: HomePort's session cookie stays on HomePort's own host, so another host signs people in with a quick handshake. See [below](#host-only-cookie). |
| Pass the Organizr cookie | Off by default; see [Headers and cookies](#headers-and-cookies). |
| Send who's signed in to the app (Remote-User headers) | On by default (how the gate always worked). Off sends the app no `Remote-*` headers at all. Under **Advanced**; see [Headers and cookies](#headers-and-cookies). |
| Cookies the app gets | All the browser sends (default), or only the cookies you name; see [Headers and cookies](#headers-and-cookies). |
| Showing inside HomePort | Let the app decide (default), Let the app decide, or else only HomePort, Allow HomePort to show it, or Only HomePort may show it; see [below](#showing-inside-homeport). |
| Other sites allowed to embed it | Extra origins for the two framing choices, such as `https://dash.example.com`. |
| Fix http:// redirects to https | Off by default (ticked for you when you pick a framing choice); see [below](#fix-http-redirects). |
| HomePort bar | Off (default for apps added here), Pill or Top bar, and for the top bar **Make room for it**; see [below](#homeport-bar). Apps made from a tab are set up in the tab editor. |
| Header rules | None by default. Add, set or remove headers on requests to the app and on its answers, in order. Under **Advanced**; see [Header rules](#header-rules). |
| Idle timeout | Seconds the app may send (or take) nothing before the gate gives up on the request: 100 by default, 10 to 86,400. Raise it for long polling, quiet WebSockets, long imports or PowerShell sessions (Windows Admin Center); a stream that keeps sending is never cut. Under **Advanced**. |
| Connect timeout | Seconds connecting to the backend may take, 1 to 300; empty is 5, so an app that is down shows its page quickly. |
| Upload limit (MB) | The largest request body the gate passes on; bigger ones get a plain `413`. Empty (the default) is no limit; see [Uploads](#uploads). |
| Enabled, Maintenance | A disabled app is HomePort's again; maintenance shows a 503 page with your message. |

### Modes

- **gate** (Everyone signs in): every request needs someone signed in and allowed.
- **lan** (No sign-in at home, sign-in from outside): clients on a LAN network pass without signing in; everyone else as in `gate`. The client address is the
  connection's, or the `X-Forwarded-For` entry a trusted proxy added. A forwarded header from anyone else is ignored,
  and a trusted proxy's own address never counts as LAN: when a trusted proxy sends no usable `X-Forwarded-For`, the
  client is unknown and has to sign in. IPv4 networks and addresses may also be written in IPv6 form
  (`::ffff:192.168.0.0/120`); they match IPv4 clients either way. A network that covers more than a home network
  (`0.0.0.0/0`, `0.0.0.0/1`, a big public range) isn't accepted as a LAN, see [LAN networks](#lan-networks).
- **lan-only** (Only from home, no sign-in): only clients on a LAN network reach the app, without signing in; everyone else gets a plain `403`
  "Only on the local network" page (a bare `403` for anything but a browser asking for a page), never a sign-in
  redirect, signed in or not. For tools that should never be reachable from the internet, like FlareSolverr. The
  client address is worked out exactly as for `lan`: a forwarded header from an untrusted address is ignored, and a
  trusted proxy that names no client is refused. Off the LAN nothing of the app answers, not even the gate's own
  `/.homeport/` paths or the maintenance page. The app or the gate needs at least one LAN network.
- **paths** (Sign-in only on some paths): only the listed path prefixes need sign-in, by whole segments and ignoring case (`/admin` covers
  `/admin/users` and `/ADMIN`, not `/administrator`). Anything a backend might read differently than HomePort (an
  encoded slash, a backslash, `//`, a `;` parameter, a control character, `.` or `..` segments, trailing dots or
  spaces) counts as protected.
- **open** (Anyone on the internet, no sign-in): everyone reaches the app, signed in or not, on the LAN or off it. For
  apps with a sign-in of their own that you want behind HomePort's address anyway (Jellyfin, Immich, Plex, a camera
  page). The app is never told who someone is: no `Remote-*` headers, even for someone signed in to HomePort. Everything
  else still applies: HomePort's credential cookies are dropped both ways, the framing rewrite, the redirect fix, the
  HomePort bar, health checks and maintenance work, and the [Jellyfin hand-off](#jellyfins-hand-off) still signs a
  browser that is signed in to HomePort in to Jellyfin's web page (someone who isn't just sees Jellyfin's own sign-in;
  HomePort never asks them to sign in). [Path rules](#path-rules) can put paths behind sign-in
  (`/admin`), and on those paths the signed-in, allowed user is named to the app as in `gate` mode. The editor shows a
  warning under the mode, and the apps table marks it **no sign-in** in amber, so it isn't picked by accident. Saving an app
  in this mode (new, or switched to it) asks you to confirm that anyone can reach it, and raises the "An app was made
  public" [security alert](#security-alerts). So does **Sign-in only on some paths** (`paths`), which leaves everything but
  those paths open, unless one of them is `/`.

### LAN networks

The gate's **LAN networks** (Admin > Gate) and an app's own list say who counts as "at home": anyone on them skips
sign-in in `lan` mode and gets into `lan-only` apps and paths. So a list only takes your own networks, wherever it's
set (the gate page, the app editor, an [import](#importing-gate-rules), the admin API's `PUT /gate/settings` and
`PATCH /gate/apps/{id}`, or an approved plan), and the same rules apply everywhere:

- **Private ranges are always fine**, at their natural size or narrower: `10.0.0.0/8`, `172.16.0.0/12`,
  `192.168.0.0/16`, `100.64.0.0/10` (Tailscale and CGNAT), `127.0.0.0/8`, `169.254.0.0/16`, `fc00::/7`, `fe80::/10`
  and `::1`.
- **Anything shorter than `/8` (IPv4) or `/16` (IPv6) is refused**, such as `0.0.0.0/0`, `0.0.0.0/1` or
  `128.0.0.0/1`: together those are the whole internet.
- **A public network wider than `/16` (IPv6: `/32`) is refused** too, with a note that LAN lists are for your own
  networks. A public range of your own (an office's `/24`, a VPS address) is fine.

**Add my current network** under the gate's list shows the network your browser is on, such as `192.168.1.0/24`
(IPv6: `fd12:3456:789a:1::/64`), and puts it in the field; nothing changes until you save. HomePort only offers a private
network it can be sure of. There's no suggestion, and the page says why, when it sees:

- a public address (you're away from home, or a router hides yours). An IPv6 address from your provider is public too;
- your proxy, because it sends no `X-Forwarded-For`, isn't trusted, or has another proxy or a tunnel in front of it;
- a router's or Docker's gateway (addresses ending in `.1` or `.254`), an address of the server itself, or a range that
  Docker, Podman and clusters hand out (all of `172.16.0.0/12`);
- a Tailscale or CGNAT address (`100.64.0.0/10`), or one a device gave itself (`169.254.0.0/16`, `fe80::/10`).

If you know your home network, type it. To be sure visitors from the internet don't pass for people at home, open this page
once from outside (a phone on mobile data): it should say you're at a public address, not at one on that network.

Saving another network, or a wider one, asks an Admin to [confirm it's you](sso.md#what-else-asks-for-it), on the page, in
an import and in the admin API (send `code` or `currentPassword`; tokens have their own rules). Taking one away doesn't.

A list saved before these rules keeps working as it is, and HomePort starts as usual: the gate page shows a warning
next to the gate's list, or above the apps for an app's own list, naming the entries to remove. Until you do, saving
other changes still works; only adding a new entry like them is refused.

### Security alerts

Changing who can reach an app without signing in raises a [security alert](development.md#security-alerts), whatever
made the change: the gate page, the tab editor, the admin API, an import or an approved plan. The alert and the question
before saving use the same comparison; the question also comes when people away from home can now reach what only opened
at home ([what asks](sso.md#what-else-asks-for-it)). All of them follow the "An app or a path of one was made public" switch on Admin > Security alerts.

- **An app was made public: tv.example.com** (audited as `gate.app.public`): a new app that is public, or an app that
  becomes so, also by being turned on: Anyone on the internet, no sign-in, or Sign-in only on some paths without `/`.
- **A path on tv.example.com was made public: /api** (audited as `gate.app.public-paths`): a save that leaves a path
  reachable without signing in that wasn't before, while the app as a whole doesn't become public: a
  [path rule](#path-rules) added or changed to **Public**, or a sign-in rule or **Sign-in only on some paths** entry
  dropped. HomePort asks the gate's own rules about each path a rule or the paths mode names, before and after the
  save, so a new spelling counts (rules match case), while a rule under a path that was already public, a rule on an
  app that already was public everywhere, and rules on a `lan-only` app (they never reach past the LAN) don't alert.
  Several paths opened in one save are one alert ("Paths on tv.example.com were made public: /api, /media"), naming
  up to three; a path that looks like it holds a secret (a webhook token) is counted but never named.
- **A path on tv.example.com may now open without signing in: /api** (audited as `gate.app.maybe-public-paths`): some of
  the app's rules differ only in capitals (`/Feed` and `/feed/admin`), or have letters whose capitals HomePort can't
  compare (`/über`), so it can't tell whether the change opened anything. It stays quiet when the rules show that nothing
  did. Writing each path the same way everywhere, in plain letters where you can, avoids it. When the same save surely
  opened another path, it's one alert and one `gate.app.public-paths` entry that names both, apart.

A changed rule or path that opens something on the LAN only raises no alert. The audit log names the path
(`gate.app.lan-paths`). One that was open on the LAN already and now opens to everyone does alert.

### Path rules

Any app can give parts of itself their own rule: Vaultwarden's `/admin` or PWM's protected pages lose the LAN bypass, an
app's `/api` is public. Each rule is a path prefix and what it needs:

| Rule | Who passes |
| --- | --- |
| **Sign-in needed, even on the LAN** | Someone signed in and allowed: by the app's group and allow lists, or by the group the rule names (then the allow lists don't count, so `/admin` can be Admins only). LAN clients sign in too. |
| **Public** | Everyone, signed in or not (an anonymous answer keeps the app's own caching, as open `paths` pages do). Adding one, or changing a rule to it, raises a [security alert](#security-alerts). |
| **LAN only** | Only LAN clients, without signing in; everyone else gets the `403` of `lan-only` mode, also for the gate's own paths under the prefix (a rule for `/.homeport` covers the HomePort bar's script and the host-cookie handshake). |
| **Same as the app** | Whatever the mode says, to carve a longer path out of a shorter rule (`/admin` signed in, `/admin/assets` as the app). |

How a request finds its rule:

- **Longest prefix first**, by whole segments: `/admin` covers `/admin`, `/admin/` and `/admin/users`, not
  `/administrator`. A path no rule covers follows the mode. Up to 50 rules per app.
- **Case-sensitive, never loosened by case.** `/admin` is matched exactly. A request that only matches a rule when case
  is ignored (`/Admin`) gets that rule *and* the exact answer at once, the stricter of each part: an app that ignores
  case can't be opened at `/ADMIN`, and a public `/api` doesn't open `/API`.
- **After normalising.** The path is the decoded one HomePort (Kestrel) hands the app, with `.` and `..` segments
  resolved as browsers and servers do (`/x/../admin` and `/./admin` are `/admin`; `%2e%2e` is decoded to `..` first).
- **Anything ambiguous gets every rule at once.** A path that backends could read in different ways (a `%` left
  after decoding, such as an encoded slash `%2f`, backslash `%5c` or a double encoding `%252e`; a backslash; a `;`
  parameter; an empty segment `//`; a segment ending in a dot or a space; a control character) gets all the rules and
  the mode combined: sign-in by the most privileged group any rule names, and LAN only if any rule or the mode is. So
  `//admin` or `/api%2F..%2Fadmin` never reach `/admin` without what `/admin` needs. Apps without path rules are not
  affected.
- **Prefixes are typed decoded**, as people see them: they start with `/`, and can't contain `%` escapes,
  backslashes, `;`, `?`, `#`, empty, `.` or `..` segments, or segments ending in a dot or space. `/` alone isn't a rule
  (that's the mode); the same prefix twice (ignoring case) isn't allowed. A trailing `/` is dropped.
- On a `lan-only` app the rules only narrow it for LAN clients (a sign-in rule makes them sign in); nobody else gets in.

The [forward-auth endpoints](forward-auth.md) apply these rules too when the proxy asks with `?app=auto`
([One app's rules](forward-auth.md#one-apps-rules)), by the page the proxy names in `X-Forwarded-Uri` or
`X-Original-URI`; without one, every rule applies at once.

### Who gets what

| Caller | Browser asking for a page | Anything else |
| --- | --- | --- |
| Allowed | The app | The app |
| Not signed in | `302` to `<PublicUrl>/signin?rd=<the page>`, back to the page afterwards | `401` |
| Signed in, not allowed | `403` page | `403` |
| Off the LAN, for a `lan-only` app or path | `403` "Only on the local network" page | `403` |

The caller is the Organizr-compatible cookie (HomePort's own session cookie is host-only, so an app's host only sees
it from older versions, for at most a week after the update), exactly as forward auth reads them
(cached a few seconds, dropped at once on sign-out, revocation, a lock or a group change). The Organizr cookie is
`SameSite=None`, so on a request another site's page made (`Sec-Fetch-Site: cross-site`) only HomePort's own cookie
counts. Chromium leaves that header off WebSocket handshakes, so without it the `Origin` decides: the app's own host, or
one the shared cookie reaches, else it's another site. The install API key grants nothing here.

## Headers and cookies

On the way to the app HomePort:

- removes identity headers the browser sent (`Remote-*`, `X-Remote-*`, `X-HomePort-*`, `X-Organizr-*`,
  `X-Auth-Request-*`, `X-Forwarded-User`, `-Email`, `-Groups`, `-Preferred-Username`, `X-WebAuth-User`) and
  `Forwarded`, `X-Real-IP`, `X-Original-*`, and every header whose name contains an underscore (as nginx does by
  default: CGI and WSGI apps read `Remote_User` and `Remote-User` as the same `HTTP_REMOTE_USER`);
- sets `Remote-User`, `Remote-Email`, `Remote-Groups` (the group's name) and `Remote-Name` (the display name) for an allowed, signed-in person, encoded as
  in [forward auth](forward-auth.md); guests let in by `lan` or `paths` get none, and so does everyone in `open` mode
  unless a path rule makes them sign in. **Send who's signed in to the app** (on by default; `identityHeaders` in an
  import or the admin API) turns these headers off for one app: with it off the app gets none, whoever is signed in.
  Turning it on is High risk, because an app that trusts these headers signs in whoever they name: such an app must
  not be reachable except through HomePort, or anyone could send the headers themselves;
- sets `X-Forwarded-For` (the client), `-Proto`, `-Host` and `X-Real-IP`, replacing whatever came in. For a visitor HomePort
  doesn't know on its [own HTTPS](https.md#the-address-homeport-sees), the client is `192.88.99.1`, which is nobody's;
- drops HomePort's own credentials: the HomePort session cookie (`__Host-homeport_session`, or `homeport_session`
  over http and from older versions), the gate's handshake and
  host cookies (`__Host-homeport_gate_state`, `__Host-homeport_gate`, or the names without `__Host-`), Jellyfin's
  hand-off cookies (`__Host-homeport_jellyfin`, `__Host-homeport_jellyfin_state`, `__Host-homeport_jellyfin_handoff`,
  the older `homeport_sso_jellyfin`; [below](#jellyfins-hand-off)) and HomePort's antiforgery cookie, always; and the
  Organizr-compatible `organizr_token_<uuid>` unless the app has **Pass the Organizr cookie** on (for Organizr-era apps
  that read it). These names, and the `C1`, `C2`, ... chunks ASP.NET splits a large session cookie into, are matched ignoring case, as
  HomePort reads them when it signs someone in;
- passes the browser's other cookies as **Cookies the app gets** says. **All the browser sends** (the default, and
  how the gate always worked) passes every other cookie, including the SSO cookies HomePort sets so the apps can sign
  people in (`connect.sid` for Seerr, `mpt` for Plex; `jellyfin_credentials` only on Jellyfin's host), the apps' own cookies and,
  with a shared cookie domain, every other app's parent-domain cookies. **Only the cookies named below** passes just
  the names you list (`SonarrAuth`, `connect.sid`; a name ending in `*` covers every cookie starting with it; names are
  compared exactly, as browsers do), plus the Organizr cookie when **Pass the Organizr cookie** is on. List every
  cookie the app itself uses, or it signs people out: the edit form shows the cookies the app set since HomePort
  started. HomePort's own cookies can't be listed.

**Which cookies an app sees.** With `HomePort__CookieDomain` set, the browser sends every parent-domain cookie to every
gated host: Seerr's `connect.sid`, `mpt`, and whatever a sibling app put there reach every backend, so one compromised
app's server collects the others' sessions. Name the cookies for apps you don't fully trust. HomePort's session never
sits there (it's host-only), but `organizr_token_<uuid>` does: with a cookie domain set it only counts for forward auth
and this gate's check, never on HomePort's own pages (Admin > Sign-in > Organizr compatibility), yet a copy stolen
by one app still passes the gate as that person. Safest is **Host-only cookie** on for each app, then *Keep the
Organizr cookie on this host only* on that page (or no shared cookie domain at all): then no HomePort sign-in sits on
the parent domain (the SSO cookies need the shared domain, so single sign-on into Jellyfin and Seerr is off without one).

**`jellyfin_credentials` only reaches Jellyfin's host.** Every other gated host never passes it to its app and deletes
a host-only copy the browser sends (one an earlier hand-off left before Jellyfin's address moved, possibly another
person's); a parent-domain copy, for a Jellyfin the gate doesn't serve, stays. How Jellyfin's host gets it is in
[Jellyfin's hand-off](#jellyfins-hand-off).

On the way back, HomePort drops every `Set-Cookie` the app sends for one of HomePort's own credentials: the session
cookie and its `C1`, `C2`, ... chunks, the gate's handshake and host cookies, Jellyfin's hand-off cookies, the antiforgery cookie and
`organizr_token_*` (even for apps with **Pass the Organizr cookie** on), matched ignoring case, and also when the
name is hidden in a nameless cookie (`=homeport_session=...`). This is always on: with a shared cookie domain an app's
server could otherwise replace or plant HomePort's session for the whole domain (a browser accepts a
`Domain=.example.com` cookie from any sibling host). Every other cookie the app sets passes (`SonarrAuth`,
`connect.sid`, ...). Each dropped cookie is counted per app per hour on Admin > Gate and logged as a warning at most
once an hour per app, naming the kind of cookie, never its value. This only covers apps behind the gate: an app your
reverse proxy serves directly can still set cookies for the whole domain, so keep the
[host-only cookie](#host-only-cookie) in mind for apps you don't trust.

### The address the app gets

The app gets the path the browser asked for, with `.` and `..` parts resolved first, as browsers and servers do. An encoded
slash stays encoded (`/api/queues/%2F/orders` in RabbitMQ, `/@scope%2Fname` in an npm registry, project paths in GitLab's
API). For [path rules](#path-rules) and **Sign-in only on some paths** such a path can be read in more than one way, so it
needs everything any of them asks for.

When the app is a folder on its server (the backend address has a path, like `http://server/books`) or keeps its path on
HomePort's address, its paths have to stay in there. A path that still has a `..` part however a server reads it, such as
`/..%2Fadmin`, gets a `400` and never reaches the app. Dots inside a name (`/a..b`) are fine. A
[forward-auth check](forward-auth.md#one-apps-rules) for such an app answers `403` for it.

Gated responses get `Cache-Control: private, no-cache` (unless the app said `no-store`), so a browser
checks access again before reusing them. That includes open `paths` pages asked for by someone signed in (the app gets their
`Remote-*` headers); only anonymous requests for open pages keep the app's own caching, with `Cookie` and
`Sec-Fetch-Site` added to their `Vary` (the Organizr cookie doesn't count on cross-site requests) so no cache hands a
guest's copy to someone signed in (or the other way round). HomePort's own security
headers are not added to the app's responses (add the ones you want with [header rules](#header-rules)). WebSockets and streaming pass through, and request bodies have no size
limit on gated hosts (Kestrel's usual 30 MB doesn't apply), so large uploads reach the app as they arrive.

### Header rules

Under **Advanced** in an app's editor. Each rule works on requests **to the app** or on its answers **to the browser**, and
rules run from top to bottom, up to 30 an app. Any change to them asks you to [confirm it's you](sso.md#what-else-asks-for-it):

- **Set** replaces the header, or adds it if it isn't there; **Add** keeps what's there and adds another; **Remove** takes
  it away.
- **Add a common one** fills in HSTS, `X-Content-Type-Options`, `Referrer-Policy`, `Permissions-Policy`, removing `Server`
  or `X-Powered-By`, or an API key for the app. HomePort never adds a `Server` header of its own.
- A value may use `{client-ip}`, `{host}` (the app's host) and `{scheme}` (`https` or `http`). There are no others.
  Values are one line of plain text.
- Rules cover every answer of the app: pages, files, errors and redirects. HomePort's own pages on the app's host (sign-in, maintenance, "the app isn't
  answering") and the answer that opens a WebSocket don't get them.

**Secret values.** Tick **Secret** for a key or password the app needs. It's stored encrypted and never shown again: not
in the editor, the API, an export, a plan, the audit log or *Try a request*. Only headers to the app can be secret, one
value a header, and placeholders aren't filled in. The app only ever gets such a header from the rule, never the one a
browser sent, and gets none while the rule has no value: when nobody typed it yet, or when HomePort can't read it any
more, for example after a restore without the key ring. The editor then shows **Needs setup** on the rule. If the
app's address or its certificate check changes, type the secret again, so it only ever goes to the app it was meant for. When some of the app opens without signing in, those
visitors reach it with the secret too; the editor warns about that.

**HSTS is hard to undo.** A browser that saw `Strict-Transport-Security` refuses plain http and any certificate problem on
that host for as long as `max-age` says, even after you delete the rule. The common one starts at a day; raise it once https has
worked for a while. `includeSubDomains` does the same to every name below the host. To take it back, send `max-age=0` over
https until everyone has opened the app again. HomePort only sends it over https.

**What a rule can't touch**, because sign-in, caching or the connection depends on it. The editor says why, and the gate
checks again each time it loads the rules:

- who's signed in and where from: `Remote-*`, `X-Remote-*`, `X-HomePort-*` and the other identity headers above,
  `Forwarded`, `X-Forwarded-*`, `X-Original-*`, `X-Real-IP`, `X-Rewrite-URL`, `Host`, `Dock-*`, `Sec-*`, `Proxy-*`, and any
  name with an underscore;
- cookies: `Cookie`, `Set-Cookie`, `Clear-Site-Data`;
- framing: `X-Frame-Options` and `Content-Security-Policy` (use [Showing inside HomePort](#showing-inside-homeport)), and
  `Access-Control-*`, which could let other sites read the app with someone's sign-in;
- caching: `Cache-Control`, `Vary`, `ETag`, `Last-Modified` and their like;
- the connection and the body: `Connection`, `Upgrade`, `Transfer-Encoding`, `Content-Length`, `Content-Type`,
  `Content-Encoding`, `Range`, `Alt-Svc` and their like, `Location`, `Refresh`, `Service-Worker-Allowed`, and headers that steer a proxy in front
  (`X-Accel-*`, `X-Sendfile`).

For a gated Dock pairing, the gate leaves the app's framing headers, redirects and validators alone. Its own
maintenance, refusal and error pages may be framed only by HomePort's origin, not by the app's own origin or another
site. A signed-out iframe gets a credential-free **Sign in to HomePort** page on HomePort's own origin; the button
opens HomePort at the top level and returns to the docked tab. The gate answers Dock status/badge preflights for exact
snapshot paths and the paired host only; no preflight reaches the app. The GET still needs the gate's access and the
app's own session. Gate-generated `401`/`403` answers carry CORS only for those exact paths and that host.

## Showing inside HomePort

Many apps refuse to be shown inside another site's frame (`X-Frame-Options` or a `Content-Security-Policy` with
`frame-ancestors`): Grafana, Home Assistant, Uptime Kuma, Portainer and Vaultwarden among them. Browsers then show an
empty or error frame in the HomePort tab. Each gated app can change that:

| Choice | What the gate does |
| --- | --- |
| **Let the app decide** (default) | Nothing: the app's own framing headers apply. |
| **Let the app decide, or else only HomePort** | An answer with framing headers of its own keeps them. One that says nothing gets `frame-ancestors 'self' <HomePort>`, so other sites can't embed it. Once the app is [docked through the gate](docking.md#gated-apps-dock-12), the gate adds nothing at all. **Fix it** picks this one when you add an app that can dock. |
| **Allow HomePort to show it** | When the app limits framing, HomePort's origin (from `HomePort__PublicUrl`) is added to what it allows. An app that allows every site is left alone. |
| **Only HomePort may show it** | As above, and an app that says nothing gets `frame-ancestors 'self' <HomePort>` too, so other sites (Home Assistant dashboards included) can't embed it unless you list them under **Other sites allowed to embed it**. |

How the headers change (every proxied answer of the host: pages, redirects, `304 Not Modified`, errors and `HEAD`,
never a WebSocket upgrade. A `304`, a `206` and a `HEAD` answer only have the policies they carry rewritten,
never a new one added, because browsers may merge their headers over the stored page and a lone `frame-ancestors`
would replace that page's whole policy. The new headers depend only on the app's answer and these settings, never on
the request, so no cache can hand one variant to another):

- Only `frame-ancestors` changes. The app's other directives, nonces and hashes stay as they are, in the same order.
  `X-Frame-Options` is kept: browsers ignore it once `frame-ancestors` is present, and older ones stay safe.
- `X-Frame-Options` only counts when no enforced policy has `frame-ancestors` (browsers ignore it otherwise): an app
  with `frame-ancestors *` lets everyone frame it, whatever its `X-Frame-Options` says.
- The new list is `'self'` (when the app allowed its own origin: `'self'` or `*` in every `frame-ancestors`, or,
  without one, `X-Frame-Options: SAMEORIGIN` or none), HomePort's origin, the extra origins, the
  origins in `HomePort__FrameAncestors` (a frame inside HomePort is checked against HomePort's own ancestors too), and
  the sites the app already listed in every policy (Vaultwarden's browser extension origins, for example).
  `'none'`, `*` and scheme-only sources like `https:` are dropped. It goes into the first policy; any other
  `frame-ancestors` is removed, as is `frame-ancestors` in `Content-Security-Policy-Report-Only` (so the app's
  reports don't flag the framing you allowed; also for an app **Allow** leaves alone).
- A policy the gate can't read (a directive name that isn't letters, digits and `-`, or a control character) is kept
  exactly as it is and counted on Admin > Gate (logged at most once an hour). With **Allow** the app stays as framable
  as it was. With **Only HomePort** the gate adds a second `Content-Security-Policy` field with just
  `frame-ancestors ['self'] <HomePort> <extra origins>` (`'self'` unless `X-Frame-Options` refused it): browsers
  enforce every policy, so that can only narrow who may frame the app.
- If HomePort's origin can't be worked out from `HomePort__PublicUrl`, nothing is rewritten; the apps keep working.

**Stored copies follow the settings.** A `304` carries no policy of its own, so a browser revalidating a stored page
would keep that page's old `frame-ancestors` after you change these settings. So for apps with one of the framing
choices that change headers the gate adds a tag of the settings to every `ETag` (`"abc"` becomes `"abc-hpf1a2b3c4d"`) and drops
`Last-Modified`. On the way in, `If-None-Match` and `If-Range` keep only tags issued under the current settings (with
the tag removed again, so the app sees its own); `If-Modified-Since` and date `If-Range`s are dropped. A copy from other
settings, or from before the choice (and, after switching back to **Let the app decide**, any tagged copy), never
reaches the app as a validator, so the app sends the whole page with the current headers (an `If-Range` that can't be
kept takes its `Range` with it, so a resumed download restarts instead of mixing two versions). Apps on **Let the app
decide** get their own validators as sent, unreadable ones included; only the gate's tagged ones are taken out.
All of this is for reads (`GET`, `HEAD`): on a write (`PUT`, `POST`, `DELETE`, ...) a validator is a condition on the
change, so nothing is dropped and only the gate's tag comes off.
`If-Match` only loses the tag: it compares the app's content, which these settings don't change.

Admin > Gate shows what the app's start page sends (from the last health check, for example "Sends X-Frame-Options:
SAMEORIGIN") and the `frame-ancestors` the gate would send with the settings in the form; for a policy the gate can't
read with **Only HomePort**, the second policy it adds. Up to 20 extra origins; the same origin typed twice counts once.

**The risk you accept.** Anyone who can run script on HomePort's own address could then show the app in a frame and
trick clicks on it (clickjacking), including its sign-in and admin pages. HomePort's own policy (`script-src 'self'`)
keeps that bar high, but only allow apps you'd trust HomePort with. Apps that send no framing header at all can already
be framed by any site, a sibling subdomain included; **Only HomePort may show it** and **Let the app decide, or else only HomePort** close that for them.

### Fix http:// redirects

Some apps behind a proxy they don't trust (Sonarr and Radarr until the proxy's network is in `TrustedNetworks`)
redirect to `http://`. Your reverse proxy hides that in a window of its own, but inside an https frame the browser
blocks the redirect as mixed content and the tab stays blank. With **Fix http:// redirects to https** on, a
`Location: http://<this app's host>/...` (or `:80`) on an https request becomes `https://<host>/...`. Redirects to
any other host, relative ones and anything on plain http requests are left alone. Fixing the app's own proxy settings
is still better.

### On the start page

An app added on Admin > Gate has no tab, so nobody finds it unless they know its address. Turn on **Show on the start
page** (off by default) and it shows without one:

- [Front door only](deploy.md#front-door-only): a tile on the start page and in the app launcher.
- The full portal has no start page, so there it's in the menu, the sidebar or the app launcher, after the tabs without a
  category.

It's also in Ctrl K search and in the HomePort bar's app list. Signed-in people see it when the gate would let them open
its first page from where they are, so an app that only opens on your LAN isn't there for them elsewhere. Guests never see
it. Its name comes from its address (`home-assistant.example.com` is "Home Assistant"), or its path in path mode; when
that's the name of something else on the page too, the address shows instead. With the HomePort bar on it opens in the same
window, without it in a new one. For your own name, icon and category, add a tab for it. Someone who already has a tab for the app
only sees the tab, and an app HomePort made for a tab doesn't have the setting.

### Frame hint

When someone signed in and allowed opens a gated app inside a frame (`Sec-Fetch-Dest: iframe`) and the full HTML
page (`200`) that comes back doesn't let HomePort's origin frame it (the app decides and refuses, or its policy couldn't be read), the gate remembers that host for an
hour (in memory; any gate change, or a later framed page that passes, clears it). The check reads sources as browsers
do, close enough for a hint: `*`, `https:`, `https://*`, `*.example.com`, ports, and a source without a scheme takes
the gated page's (an http page's also allows https). Guests, redirects, errors and
`304`s never set or clear it, so nobody can change the hint for everyone without signing in. The portal uses it to show its
"can't be shown here" panel straight away, since a refused frame still looks loaded to the page around it.

## Host-only cookie

With **Host-only cookie** on, the app's host doesn't read the shared Organizr cookie at all. It's on, and can't be
switched off, for every app on a host the shared cookie doesn't reach: without a cookie domain over the host, nothing
else could tell the app's host who you are. A browser without the app's own cookie goes through a short handshake:

1. The gate redirects to `<PublicUrl>/gate/handshake?app=<id>&state=..&rd=<page>` and sets a short-lived state cookie on
   the app's host.
2. HomePort (signing the person in first if needed) issues a code that is good once, for 60 seconds, for this app,
   this session and that state, and redirects to `/.homeport/handshake?code=..&rd=<path>` on the app's host,
   always on the scheme of HomePort's public URL and [the port your apps are on](#where-your-apps-are-reached).
3. The gate redeems the code (only one request can), checks the state cookie, sets the host cookie (`HttpOnly`,
   `Secure`, `SameSite=Lax`, this host only, at most 8 hours and never past the session) and returns to the page.

When HomePort's public URL is https, both cookies are named `__Host-homeport_gate_state` and `__Host-homeport_gate`
(`Secure`, `Path=/`, no `Domain`). Browsers only accept a `__Host-` cookie from the host itself, so a page on a sibling
subdomain can't plant one, and a cookie under the plain name is ignored. The gate reads its cookies by their exact name
(case-sensitive, so a planted `__HOST-homeport_gate` doesn't count), and treats two cookies whose names differ only in
case as no cookie at all. Only an http public URL uses the plain names.

**Host-only cookie apps must be reachable on the port your apps are on.** The code always goes back to the app's host on
that port (443 in the usual setup), whatever port the browser used or a link names, so no other service on the same host
can receive it (cookies aren't port-scoped). Admin > Gate warns if such an app's host names a port.

### Where your apps are reached

Only for a HomePort whose public address names a port, such as `https://portal.example.com:8443`. On the standard port
there's nothing to choose and the setting doesn't show. **Admin > Gate > App addresses > Where your apps are reached**:

| | Apps are at |
| --- | --- |
| **On HomePort's own port** | `https://app.example.com:8443/` |
| **On the standard port** | `https://app.example.com/`, when another proxy serves your apps on 443 (80 over http) |

Sign-ins, Jellyfin's hand-off, the redirects an app answers with `http://` and the addresses HomePort shows all go by it. A path app
is on HomePort's own address, so it always has HomePort's port. Changing it asks you to confirm it's you, is in the audit log, and
changes the addresses of the tabs made for an app. Test the wildcard again afterwards.

An install without gated apps starts on HomePort's own port. One that had apps before this setting came stays on the
standard port, as it was, and Admin > Gate says so until you choose.

Gated docking needs HomePort on the standard HTTPS port (443) for now. With a port in HomePort's public address, a docked app opens in a window of its own.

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

**Signing in with a password** posts a form, and HomePort's `form-action 'self'` also covers every redirect after that
post. So the sign-in page never redirects straight to the handshake: `/signin/continue` starts it with a navigation of
its own. It does that only for other hosts and the few HomePort addresses that lead to one (`ReturnUrls.LeavesHomePort`:
the handshakes, a tab, the starts of single sign-on, of confirming with it and of linking Trakt); everything else gets a plain redirect. A return
address in HomePort's API goes to the home page.

**A docked app's frame** (a gated app paired with the Dock) can't show the sign-in page. The gate sends it to
`/gate/dock-signin` on HomePort instead, which issues the code itself when the person is signed in to HomePort. It does so
only for a frame navigation the browser marks as coming from HomePort's own site (`Sec-Fetch-Site`). Anyone else gets a
page with a sign-in button that opens a new window. A browser that keeps dropping the app's cookie gets a page that says
so, instead of going round.

The cookie names the session, so signing out or revoking the session ends it too. Return URLs never leave the app's
host. `/.homeport/` on a gated host belongs to the gate.

## Jellyfin's hand-off

Jellyfin keeps its web session in its own storage, and HomePort's SSO plugin fills it from a script-readable
`jellyfin_credentials` cookie ([sso.md](sso.md#jellyfins-cookie)). HomePort's own session never reaches Jellyfin's
host, so behind the gate Jellyfin's host gets that cookie through a round trip like the
[host-only cookie](#host-only-cookie) handshake. It works in any mode, and it's what makes Jellyfin in **open** mode
(the usual choice: phones and TVs sign in to Jellyfin themselves) sign HomePort users in to the web page.

1. A browser opens Jellyfin's web page (`/web`, `/web/` or `/web/index.html`, a page navigation) and sends no
   `jellyfin_credentials`, or only the one an earlier round trip set (someone else may have signed in to HomePort in
   this browser since, so its owner is checked again). The gate sets a state cookie on Jellyfin's host (`__Host-homeport_jellyfin_state`,
   HttpOnly, 2 minutes) and redirects to `<PublicUrl>/gate/jellyfin?app=<id>&state=..&rd=<page>`.
2. On HomePort's host, someone signed in whose sign-in signed them in to Jellyfin gets a code that is good once, for
   60 seconds, for Jellyfin's app, that session and that state; the Jellyfin credentials travel inside it, encrypted.
   The credentials are the ones that sign-in kept for Jellyfin's host as it was then; after Jellyfin's address changes
   they aren't sent anywhere until the next sign-in. Anyone else (not signed in, or their sign-in didn't reach
   Jellyfin) goes back without a code, and a copy an earlier round trip set is deleted. HomePort never asks anyone to
   sign in here.
3. Back on Jellyfin's host, `/.homeport/jellyfin?code=..&rd=<path>` (always on [the port your apps are on](#where-your-apps-are-reached))
   redeems the code, checks the state cookie, sets a host-only `jellyfin_credentials` (script-readable, `SameSite=Lax`,
   `Secure` on https, ending with the session) and `__Host-homeport_jellyfin` (HttpOnly, naming the session it came
   from), and returns to the page. The plugin does the rest.

What never starts one:

- **Apps.** Phones, TVs and other clients call the API with their own token (`X-Emby-Authorization`, `Authorization`,
  `X-Emby-Token`, `X-MediaBrowser-Token`) and don't navigate to the web page, and an Android app's web view
  (`X-Requested-With`, `; wv)` in its user agent) is left alone too. Open mode stays routing only for them.
- **A browser that already has another `jellyfin_credentials`** (the parent-domain one a sign-in wrote, say): the gate
  passes it on and starts nothing.
  The only copy it ever deletes is a host-only one on Jellyfin's host: the one a hand-off set, once its HomePort
  session ends (signed out, revoked, expired, blocked), Jellyfin SSO is turned off, or a newer HomePort sign-in put
  another `jellyfin_credentials` in the browser (the handed-over copy would shadow the newer one); and, when the web
  page loads, one without the `__Host-homeport_jellyfin` binding, which only an older HomePort version's gate set and
  whose session can't be checked. A host-only deletion never touches the parent-domain copy. The plugin then drops the
  session it handed over. Requests carrying the binding get `Cache-Control: private, no-cache`, so a cached page can't
  skip these checks.
- **A second try within 2 minutes.** While the state cookie is there no new round trip starts, whatever the first one
  brought back, so a browser makes at most one per 2 minutes. A browser that stored no state cookie comes back to the
  page with `?homeport-sso=off`, which stops it the same way. Someone not signed in to HomePort therefore sees Jellyfin's
  own sign-in page after one quick redirect.

Sign-in doesn't depend on any of this: it still writes the parent-domain `jellyfin_credentials` for Jellyfin reached
directly (whether or not Jellyfin also has a gate app), and keeps an encrypted copy of the credentials on HomePort's own
host (`__Host-homeport_jellyfin_handoff`, HttpOnly, ending with the session) for the round trip. So Jellyfin can move
behind the gate, or back, without anyone signing in again. Behind the gate, the round trip covers every visit once the
parent-domain copy is gone, so a short *Shared cookie lifetime* on the Jellyfin card limits how long the token sits on
the parent domain at no cost there ([forward-auth.md](forward-auth.md#jellyfins-cookie-without-the-built-in-gate)).
Scripts on Jellyfin's own host can read the token, as they can read the one Jellyfin keeps in its own storage.

Jellyfin's address must be its own host on [the port your apps are on](#where-your-apps-are-reached) (Admin > Single sign-on > Jellyfin, the public URL), and
that host a gated app. Saving the Jellyfin settings, on the admin page or through `PUT /api/v2/config` (`ssoJellyfin`,
`jellyfinURL`, `jellyfinSSOURL`), reloads the gate. Sessions signed in before this version have no copy on HomePort's
host. Where Jellyfin was reached directly they keep working through the parent-domain cookie; where it was already
behind the gate (whose older hand-off wrote no parent-domain cookie) people sign in to HomePort once more. Either way
the round trip works after their next sign-in.

## HomePort bar

Some apps can't be shown inside HomePort, and a new window leaves people without a way back. With the **HomePort bar**
on an app, the gate adds HomePort's own controls to the app's pages when they're opened in a window of their own. For an
app made from a tab, choose it in the tab editor (**Admin > Tabs**, a tab that opens in a window of its own, **Address
and HomePort bar**); for any other gated app on **Admin > Gate** (the app > Inside HomePort: **Off**, **Pill** or **Top
bar**):

- **Pill** (recommended, and the default for apps made from tabs): a small button in the bottom-left corner with the
  logo, "HomePort" and the 9-dot app launcher. People can move it to the right or shrink it to the logo; the choice
  lasts for the browser tab. It fits every app.
- **Top bar**: HomePort's header across the top of the page (56px high): the app launcher, the logo and "HomePort", the
  app's name and icon (its tab's, once HomePort's answer says which tab it is; until then its host's first label in
  words: `home-assistant.example.com` shows "Home Assistant"), the settings gear
  (for Co-Admins and Admins, to HomePort's Admin), and the person's profile picture, which opens their account menu:
  **Account**, **Settings** (Co-Admins and Admins), **Theme**, **Back to HomePort** and **Sign out**. People can fold it
  into the pill and back.

The pill is slightly see-through in HomePort's light or dark colours, and its buttons grow to 40px on touch screens.

The launcher lists the same tabs, grouped the same way, as the launcher in HomePort's own header, for the person
signed in. Choosing a tab goes where the portal would: a tab shown inside HomePort opens the portal at that tab, a
new-window tab opens its address in a new window, and a "this window" tab replaces the page. The first tile,
**HomePort**, goes back to the portal. **Theme** (System, Light, Dark; in the top bar's account menu, under the tiles in
the pill's launcher) is HomePort's own choice: changing it there changes it for HomePort and every app's bar, and a
choice made in HomePort's header shows on the apps' bars too. In the pill, the launcher also has the account, settings
and sign-out links. Off is the default for apps added on Admin > Gate, and with it off nothing about the app's responses
changes.

**Sign out** opens HomePort's sign-out page (`<PublicUrl>/signout`), which asks once and then signs out with the same
form as the portal's menu (a `POST /signout` with HomePort's antiforgery token), so no other site can sign people out
with a link. It ends the HomePort session, and with it the cookies of every app that signs in through the handshake,
then shows HomePort's sign-in page. The bar itself never posts anything to sign out.

**Make room for it** (top bar only, on by default) keeps the app whole under the bar, without a frame around it:

- The page moves down by the bar's height (a margin on `<html>`), so pages laid out in normal flow start below it.
- What the app pins to the very top of the window (`position: fixed`, or `sticky` against the window, with a `top`
  under the bar's height, such as **Jellyfin's own header** and its drawer) moves down by the bar's height too. Menus
  and tooltips a script placed lower, under their anchor, already follow the moved page and are left alone, as are
  anything placed with a transform (Floating UI's popups) and overlay containers that cover the whole window or have no
  size of their own (Angular's and MUI's), whose popups are placed by their anchors. A fixed drawer clipped below a
  full-width fixed header (for example MudBlazor's `top: 64px` below a 65px header) moves with that header too, and
  stays within the window's bottom edge.
- Pages sized to the window (an `<html>` at 100%, as Sonarr, Radarr and qBittorrent have, or a shell at `100vh`, as
  many single-page apps have) become the bar's height shorter, so their bottom (a status bar, a pager) stays in sight.
- The bar looks again whenever the page changes (a single-page app's new view, a drawer opening) or the window resizes,
  a few times a second at most. Everything it changed goes back when the bar folds into the pill.

It works from the outside, so it has limits: an app that moves its header with `top` itself (rather than a transform)
keeps the bar's value instead, and **an app that keeps resetting what the bar changed gets the pill instead**, for that
page, without anyone having to set anything. Turned off, the bar lies over the top of the page and covers what's there; people can
fold it into the pill.

> **Why not a frame?** Only a frame gives an app a smaller window of its own, so only a frame could fit an app that
> measures the window in script and draws to it (a canvas, a video wall) or that resizes its own layout on every
> `resize` from `window.innerHeight`. Such apps aren't common among self-hosted ones; for them use the pill. HomePort
> doesn't frame apps opened this way, because a frame brings back what opening them in a window of their own avoids
> (framing headers, third-party cookies, the host-only cookie handshake inside a frame).

> **The bar runs inside the app's pages, and the app can read what HomePort tells the bar.** The bar's script runs with
> the app's own scripts, so a misbehaving app can hide the bar or change where it points: HomePort's sign-in page is
> always at your `PublicUrl`. The launcher's list of tabs comes from HomePort through the browser, inside the app's page,
> so the app's scripts can read it too (tab names, icons and addresses, HomePort's theme choice, the address of the
> person's profile picture and whether they may open HomePort's settings; never a session, a token, a user name or an
> email). That is acceptable because the gated apps are your own trusted containers, and only the hosts of gated apps
> with the bar on get the list. Leave the bar off for any app you don't trust that much.

A tab can open such an app in the portal's own window: in the tab editor choose **Opens: This window, with the HomePort
bar** (stored as a new-window tab, type 2, with `SameWindow`; Organizr-compatible routes keep reporting type 2). For an
Admin, saving that gives the app a gated address of its own with the bar on: see
[HomePort bar and app addresses](#homeport-bar-and-app-addresses). A tab that opens in a new window can have one too,
with a click. A tab whose address already is a gated app you added keeps it; the editor then says which style its host
shows, when it isn't a gated app with the bar on, and that an `http://` address never gets the bar (browsers send
`Sec-Fetch-Dest` to https sites only).

How it works:

- Only a `GET` for a top-level page (`Sec-Fetch-Dest: document`, no `Range`, no `Cache-Control: no-transform`) is a
  candidate. Browsers send `Sec-Fetch-Dest` to https sites only, so the bar needs the app on https. Frames, scripts,
  API calls, `HEAD`, WebSockets and HomePort's own host are never touched.
- For candidates the gate asks the app for the whole page, uncompressed (`Accept-Encoding: identity`, without the
  browser's `If-None-Match` and `If-Modified-Since`, so a copy cached before the bar was on isn't kept). Only a
  `200` with `Content-Type: text/html` in an ASCII-compatible encoding (no UTF-16 or UTF-32 charset, including the
  other names browsers know UTF-16 by: `unicode`, `unicodefeff`, `unicodefffe`, `csunicode`, `ucs-2`,
  `iso-10646-ucs-2`, and no UTF-16 or UTF-32 byte order
  mark) that isn't a download (`Content-Disposition: attachment`) or marked `Cache-Control: no-transform` is changed:
  decoded if the app compressed it anyway (gzip, br, deflate), passed on as it arrives (never held back whole) and
  followed by `<script src="https://<app host>/.homeport/bar.js?v=<version>" async></script>` after its last byte
  (absolute, so a `<base href>` on the page can't send it elsewhere; the version changes with the app's bar settings, so
  a new style shows at once). `ETag`, `Content-Length`, `Accept-Ranges` and digests are dropped (the bytes differ from
  the app's); compression is up to your reverse proxy. HTML answers and `304`s of such apps get
  `Vary: Sec-Fetch-Dest, Cache-Control` (a frame, and a request asking for `no-transform`, get the page unchanged).
- **The app's Content-Security-Policy is never changed.** If it has a nonce, the tag carries the same nonce. If its
  policy wouldn't run a script from the app's own origin (`'strict-dynamic'` without a nonce, hash-only lists, no
  `'self'`, two policies with different nonces), the page is left alone and the answer says
  `X-HomePort-Bar: skipped-csp`. If it would run the script but its `connect-src` (or `default-src`) wouldn't let the
  page fetch from HomePort's address (HomePort reads `*`, schemes, hosts, `*.domain` and a scheme-qualified `https://*`,
  which allows that scheme only), the bar comes without its launcher, a plain "Open HomePort" link instead, and the
  answer says `X-HomePort-Bar: injected-no-launcher` (the tag carries `data-homeport-launcher="off"`). The top bar
  still gets the person's picture and settings link through the app's own `/.homeport/bar-profile` (see below), so
  a strict `connect-src 'self'` doesn't hide them. Changed pages otherwise say `X-HomePort-Bar: injected`.
- `/.homeport/bar.js` is the same for everyone: HomePort's address, the app's host and name and its bar settings,
  nothing about the person asking. It reads no cookies, carries no tokens and reads nothing from the page but the layout
  it makes room in. The gate serves it on hosts with the bar on, and answers 404 on every other gated host. The bar
  lives in a closed shadow root under `<html>` (so single-page apps that replace their `<body>` keep it, the app's CSS
  can't reach it and its CSS can't reach the app), draws its icons as inline SVG (no fonts, not even HomePort's), is
  styled without inline styles, works with the keyboard (the launcher opens on the Apps button, the arrow keys move
  between tiles, Escape closes it and puts focus back on the button, a click elsewhere or focus leaving closes it),
  follows HomePort's light or dark choice (System follows the system's) and reduced motion, and sits above everything
  (`z-index` 2147483647). If the page removes it, it comes back, up to 20 times. It keeps the theme in the app's local
  storage and the picture and settings link in its session storage (this browser tab only), so the next page shows them
  at once.
- **The launcher's list** comes from one request, `GET <PublicUrl>/api/bar/apps?host=<app host>`, sent with
  `fetch(..., { credentials: 'include' })` when each page loads (for the theme and the picture) and again on an
  opening of the launcher more than 30 seconds later. The browser adds HomePort's session cookie on its own: HomePort's cookie is `SameSite=Lax`, and a request from
  `jellyfin.example.com` to `homeport.example.com` is *same-site* (same registrable domain), so Lax cookies go along.
  When the app is on another registrable domain than HomePort (say `jellyfin.example.net` and `homeport.example.com`)
  the cookie stays home, and the launcher shows only a "Sign in to HomePort" link. HomePort answers only a request
  whose `Origin` is exactly a gated app with the bar on (HomePort's scheme and port with the app's host, and `host=`
  naming that same app), with `Access-Control-Allow-Origin: <that origin>`, `Access-Control-Allow-Credentials: true`,
  `Vary: Origin` and `Cache-Control: no-store`; any other origin, or none, gets a `403` without CORS headers, so no
  other site can read it. Signed in, the answer is the person's visible tabs by the portal menu's rules (names, icon
  addresses, the address to open, how it opens, the categories), HomePort's address, its theme choice
  (`homeport_theme`), the address of the person's profile picture, for Co-Admins and Admins the address of HomePort's
  settings, and for an app made from a tab that tab's tile (the top bar's title and icon); signed out, only `{ "signedIn": false, "signInUrl": ..., "theme": ... }`. The picture is an ordinary image
  from HomePort (`/images/avatars/...`, sent with HomePort's cookie like any image on the same site, and marked
  `Cross-Origin-Resource-Policy: cross-origin` so app pages may show it) or the directory's own address. Addresses are the tabs' as stored, never filled in: a tab whose address
  uses a [URL variable](spec/api/tabs.md#url-variables) (`{username}`, `{email}`, `{komga}`...) links to HomePort's `/tab/<name>` instead,
  which fills the variables in on HomePort's side when it's opened, so none of those values reach the app's page. A tab
  with a font icon comes with the icon's outline (SVG path data made from the bundled fonts), which the bar draws
  itself.
- **Strict CSP profile:** when the launcher is off, `GET <app>/.homeport/bar-profile` on the app's own origin returns
  only whether HomePort knows the person, their picture, their theme and (for Co-Admins and Admins) the HomePort
  settings link. It never returns the app list or other users' data. It uses the gate's host-only handshake cookie when
  the app has one; when that cookie hasn't been set yet on an open or LAN-allowed app, the menu can start the
  handshake explicitly through `<app>/.homeport/bar-signin`. An external origin is refused. A stored picture is served from `<app>/.homeport/bar-avatar` so
  `img-src 'self'` works too; external picture URLs remain subject to the app's own policy. Both answers are private
  and never cached. This only works for the app's own origin: HomePort doesn't loosen or rewrite the app's CSP.
- **The theme choice** in the bar is `POST <PublicUrl>/api/bar/theme?host=<app host>&theme=light|dark|system`, a
  simple request with HomePort's cookies, answered only for the same origins as the list (with the same CORS headers);
  it sets or clears HomePort's `homeport_theme` cookie and nothing else.

Known limits:

- A CSP in a `<meta>` tag can't be seen by the gate. If it blocks scripts, the bar silently doesn't show (the page works
  as before); if it blocks the request to HomePort, the launcher says it couldn't load the apps and offers Retry and
  "Open HomePort".
- Pages whose policy uses hashes with `'strict-dynamic'` are skipped.
- The app's own scripts run first and can hide the bar, move it, point it elsewhere (a lab test re-pointed it to a fake
  sign-in page) or read the launcher's list. Treat it as a convenience, never as the way to reach HomePort's sign-in.
- HomePort's code now runs on every page of the app; a bug in `bar.js` would be a bug in every app that has the bar on.
- With the top bar making room, the bar changes a few of the page's own styles (see above); an app that fights them
  wins after a while. The pill changes nothing on the page.

## HomePort bar and app addresses

*This section is written to stand on its own (it's also the wiki page "HomePort bar and app addresses").*

HomePort can open an app **in the browser window itself**, instead of inside a HomePort frame or in a new window, and
still keep HomePort one click away: the [HomePort bar](#homeport-bar) (a pill or a top bar with the app
launcher) sits on the app's pages. For that the app has to go through HomePort's built-in gate, at an address of its
own. HomePort sets that up for you.

### One click in the tab editor

Everything about an app is set up where its tab is: **Admin > Tabs**, open the tab (or **Add tab**). The editor asks one
question first, **How should people open it?**, with an answer per card: **Inside HomePort**, **Full page with the
HomePort bar**, **In a new window** (and, quietly, a HomePort page, picked from
a list: homepage, bookmarks, speed test or Admin). For the two that open the app in a window of its own, the **Address and HomePort bar** section has the rest:

- **Full page with the HomePort bar** always gives the app an address of its own.
- **In a new window** offers it: **Give it its own address: [jellyfin].example.com**. The app then opens in a new
  window at that address, through HomePort, with the bar (so people can switch apps from there too). **Keep the
  address it has** (or later **Go back to the app's own address**) undoes it.
- **Name**: the address's first label, made from the tab's name (`Home Assistant` becomes `home-assistant`) and yours
  to edit. While you type, the editor checks it: lower-case letters, digits and single hyphens; not taken by another
  app on the gate (then it offers the next free one, `jellyfin-2`); and that the name itself reaches this HomePort
  (below). It shows the address it will get, and for a saved one, a link to open it.
- **Who can reach it** (an address of its own only): **People who see the tab, signed in to HomePort**
  (recommended), or **Let the app sign people in itself** (*Anyone on the internet, no sign-in* on Admin > Gate): no HomePort sign-in, so
  anyone on the internet reaches the app's own sign-in page. The editor marks that choice with an amber **Public**
  chip, and **Save** asks you to confirm it and raises the "An app was made public" security alert. Only for apps with a
  strong sign-in of their own (two-factor, no default admin account). An app whose mode was
  set to something else on **Admin > Gate** (LAN, path rules) keeps it, and the editor leaves the choice out.
- **HomePort bar on its pages**: Pill (recommended), Top bar (with **Make room for it**) or Off, each with a small
  picture of where it goes.
- **Where it really runs**: the app's own address, see below.

Then **Save**. HomePort (only for an Admin, since it changes the gate):

- **Gives the app an address of its own**: a subdomain such as `https://jellyfin.homeport.example.com/` when subdomains
  work (see [the two kinds of address](#two-kinds-of-address)), else, for a "this window" tab, a path on HomePort's own
  address such as `https://homeport.example.com/jellyfin/`. A new-window tab only gets a subdomain: without one the
  editor says exactly what's missing (from the last wildcard test, with **Test again** right there) and the tab keeps
  its address. The tab's address becomes the new one.
- **Checks the name reaches HomePort first.** Your reverse proxy may already send some names elsewhere with rules of
  their own (exact names win over the wildcard), and HomePort can't see those rules. So before a subdomain is taken,
  HomePort asks for `https://<name>.<app domain>/.homeport/probe/<random>` itself, the same check as the wildcard test
  but for that name. If something else answers, nothing is saved and the editor says so plainly
  ("jellyfin.example.com is already used by something else on your network") and offers the next free name. Opening
  a saved tab checks its address again the same way (the gate answers the probe on its apps' hosts too).
- **Creates a gated app** for it on **Admin > Gate**, marked "for a tab": the backend is the address the tab had (or
  its local address, when that's the only one), as long as it's the app's address without a page
  (`http://192.168.1.10:8096/`). A tab that opens a page in the app (`http://192.168.1.10:8096/web/index.html`) can't
  say where the app runs, since the gate puts every request's path after the backend's: enter it in "**Where it really
  runs**" (in the same section, also how to change it later), with a base path only if the app has one; the tab then
  opens the app's start page on its new address. The backend can't be the app's new address itself. People must sign
  in (*Everyone signs in*; LAN networks only matter if you switch the app to a LAN mode), the **highest group
  allowed is the tab's** (so the same people see the tab and get through; a tab for guests lets anyone signed in
  through), and the bar is the one chosen in the editor (it starts at the default on **Admin > Gate > App addresses**,
  the pill unless you change it). A subdomain signs people in with the [host-only cookie](#host-only-cookie) handshake,
  since HomePort's session cookie stays on HomePort's own host; that handshake comes back on
  [the port your apps are on](#where-your-apps-are-reached), where the wildcard has to work too. A backend on this computer or a link-local address
  (HomePort's own container) needs **Allow a local backend**, which the editor offers right under the message.
- **Keeps it in step with the tab**: change the tab's group and the app's follows; switch between **New window** and
  **This window** and the app stays; choose **Inside HomePort** or **HomePort page** (or give the address back) and the
  app is removed and the tab gets its old address back; delete the tab and the app goes too. Apps HomePort didn't make
  are never touched: a tab whose address already is a gated app you added keeps using it. Deleting a "for a tab" app on
  **Admin > Gate** turns its tab back into a plain new-window tab with its old address.
- **Moves it when you ask**: a new name moves the app to that subdomain, and a path-mode app gets **Give it a subdomain
  of its own instead** once subdomains work. The old address stops opening it.
- **Says what happened** right away, in the editor: the new address and, in path mode, whether the app works there
  ([the test](#the-test-after-saving)). For a subdomain, **Open it and check sign-in** opens the app in a new browser
  tab and watches what HomePort records for your session there, the [host-only cookie](#host-only-cookie) handshake and
  the sign-in loop check: "Signed in OK", "Sign-in loops" with what to change, or that HomePort sent the sign-in but it
  never arrived (something else answers the name, or the address has a port). If the app doesn't ask HomePort at all,
  you were already signed in there. The saved tab is then shown, not edited: **Done** closes the editor, and you
  open the tab again to change more.
- **Needs the gate on.** If it's off but has LAN networks, the editor offers "Let HomePort answer for its apps when
  saving";
  otherwise set it up on **Admin > Gate** first. An app already on the gate can be changed with the gate off, and
  ticking the box turns it on then too.
- **Handles clashes**: a name made from the tab's name that another app already has gets a number (`jellyfin-2`), and
  the editor says so; a name you typed that's taken is refused with the next free one offered.

Every step is in the audit log: `gate.app.create`, `gate.app.update`, `gate.app.delete` (each naming the tab),
`gate.app.trust`, `gate.proxy`, `gate.addresses` and `gate.wildcard`. Co-Admins can edit such a tab's name, icon and
category, but changing how it opens, who sees it, where it runs, or deleting it, takes an Admin. The
Organizr-compatible tab routes follow the same rules: `DELETE /api/v2/tabs/{id}` removes the app with the tab (Admins
only), and `PUT /api/v2/tabs/{id}` keeps the app's group equal to the tab's and removes the app when the tab no
longer opens in a window of its own (Admins only); it refuses to change such a tab's address, which is the app's.

### Two kinds of address

| | Subdomain (recommended) | Path on HomePort's address |
| --- | --- | --- |
| Address | `https://jellyfin.homeport.example.com/` | `https://homeport.example.com/jellyfin/` |
| Needs | A wildcard DNS record, a wildcard certificate and a reverse proxy catch-all, once ([below](#optional-upgrade-subdomains)) | Nothing |
| The app's pages run | On their own origin, apart from HomePort | **On HomePort's origin** ([read this](#path-mode-means-trusting-the-app)) |
| The app must | Nothing special | Work under a path: a base URL setting, or only relative links |

HomePort uses a subdomain whenever one works. **App domain** (Admin > Gate > App addresses) is the domain apps get
names under; empty means HomePort's own host name, so with `HomePort__PublicUrl=https://homeport.example.com` apps get
`<name>.homeport.example.com`. To find out whether that works, HomePort asks for
`https://hp-probe-<random>.<app domain>/.homeport/probe/<random>` itself and checks that the answer is its own: that
only happens when DNS, the certificate (checked like a browser would) and the reverse proxy all send such names to
HomePort. The result is kept and shown with **Test again**; it says what's missing ("doesn't resolve", "a certificate
that doesn't cover it", "something answered, but not this HomePort").

Without it, apps get a path. A name that is one of HomePort's own (`admin`, `api`, `account`, `signin`, `tab`, `js`,
`css`, `_framework`, `.homeport` and every other first segment HomePort answers) goes under `/apps/` instead:
`/apps/admin/`. The gate never serves a path app over one of HomePort's own paths, and never serves HomePort's own pages
under an app's path.

Apps keep the address they got; switching on subdomains later doesn't move them by itself. To move one, open its tab:
a path-mode app offers **Give it a subdomain of its own instead**, and a subdomain moves when you change its name.

### Path mode means trusting the app

> **An app on a path shares HomePort's origin.** Its pages and scripts run as if they were HomePort's: they can call
> HomePort as whoever is signed in, admins included (open admin pages, read their forms' tokens, submit them). A
> subdomain keeps the app on an origin of its own, which is why it's the safer choice.

So path mode is the last resort. Without working subdomains the editor first says what's missing (with **Test again**);
only **Use HomePort's address instead (/jellyfin/)** offers the path, with one sentence to tick once per app:
**"Jellyfin's pages will run as part of HomePort, so they could act as you in HomePort. Only do this for apps you run
yourself."** Without that tick
nothing is saved, and the gate never serves a path app nobody confirmed. The confirmation is audited
(`gate.app.trust`, with who and when). What HomePort still does to keep them apart:

- HomePort's own pages are never served under an app's path: every request under `/<name>/` goes to the app, and
  HomePort's service worker (the installable app) only handles HomePort's own paths, so it never answers for an app's,
  even an older copy of it from before the app was added.
- The app's answers keep their own headers and Content-Security-Policy; HomePort's are not added.
- HomePort's sign-in, gate and antiforgery cookies are taken out of every request before it reaches the app, and any
  `Set-Cookie` from the app for those names is dropped.
- The app's cookies stay under its path (`Path=/` becomes `Path=/jellyfin`; a cookie without a `Path`, whose default
  for a response to the bare `/jellyfin` would be `/`, gets `Path=/jellyfin`), so they don't reach HomePort or other
  apps. `__Host-` cookies only work with `Path=/`, all of HomePort's address, so the gate drops them (and logs their
  name, once per app; the gate page counts them): an app that relies on them needs a subdomain, and the test after
  saving says so. `__Secure-` cookies are kept under the path like any other.
- The bar's app list (`/api/bar/apps?path=...`) answers only same-origin requests (no CORS).

What can't be avoided: HomePort's cookies (`homeport_session`, the antiforgery cookie, `homeport_theme`) are set for
`Path=/`, so the browser sends them with every request to the app's path. The gate strips the credentials before
forwarding, but the app's scripts run in HomePort's origin and the browser attaches those cookies to any request they
make to HomePort. `HttpOnly` stops scripts reading the session cookie, not using it.

### Path mode: the prefix and the app's base URL

By default the app gets the whole path, prefix included (`/jellyfin/web/index.html`): set the app's **base URL** to
`/jellyfin` (see [per-app notes](#per-app-notes)). **Strip the prefix** (tab editor, path mode) sends `/web/index.html`
instead, for apps that only use relative links. Either way the gate sends `X-Forwarded-Prefix: /jellyfin`, rewrites
the app's redirects so they stay under the prefix (`Location: /login` becomes `/jellyfin/login`; redirects to the
app's own backend address or HomePort's host become paths under the prefix, without the backend's own base path:
with the backend `http://nas/base/`, `http://nas/base/login` becomes `/jellyfin/login`; relative redirects like
`../login` and dot segments like `/web/../../login` are resolved first, so they can't climb out of the prefix, keeping
doubled slashes as browsers do; a scheme-relative `//host/...` counts as an absolute URL; a backslash counts as a slash
only before the query, and the query and fragment stay as the app sent them; with **Fix http:// redirects to https** on, an
`http://` redirect to HomePort's own host becomes `https://` first and then gets the prefix), and keeps its cookies'
`Path` under it (without the backend's base path, as for redirects). A page load of the bare prefix (`GET /jellyfin`)
is sent to `/jellyfin/` first, query and all, so the app's relative links resolve under it; other methods go to the
app as they are.
Page bodies, HTML and JavaScript are never rewritten: that breaks in subtle ways. Instead HomePort tests.

### The test after saving

Right after a path-mode app is saved, HomePort fetches its start page the way the gate forwards it (prefix kept or
stripped, HomePort's host and prefix named, or the backend's host name when **Send the public host name** is off; a
self-signed certificate is accepted when the app says so), follows its redirects through the same rewrite with the
cookies set on the way, and looks at the page:

- the start page must answer `200` ("Sonarr answers HTTP 404 at /sonarr/");
- redirects must stay under the prefix ("redirects to /login, outside /jellyfin/");
- links that start with `/` but not with the prefix would land on HomePort's own pages ("It links to /web/ at the site
  root, outside /jellyfin/"), and so would a `<base href="/">` (or `/jellyfin` without its trailing slash);
- up to 8 scripts and style sheets under the prefix must answer ("/jellyfin/web/main.js answers HTTP 404").

It reports **Works**, or the problems in plain words with a hint for the app (below) and a link to this page. It talks
to the app directly with the gate's headers, because the public address needs someone signed in.

### Per-app notes

| App | Subdomain | Path |
| --- | --- | --- |
| Jellyfin | Works | Dashboard > Networking > **Base URL** `/jellyfin`, restart; keep the prefix |
| Sonarr, Radarr, Lidarr, Readarr, Prowlarr, Bazarr | Works | Settings > General > **URL Base** `/sonarr` (and so on), restart; keep the prefix |
| qBittorrent | Works | No base URL setting, but its web UI only uses relative links: **Strip the prefix** |
| Portainer | Works | **Strip the prefix** |
| Home Assistant | Works | Can't run under a path: use a subdomain |
| Vaultwarden | Works | `DOMAIN=https://homeport.example.com/vaultwarden` (with the path), restart; keep the prefix |

The bar's own notes apply too: with the top bar, **Make room for it** keeps Jellyfin's own header, Sonarr's and Radarr's
pages and qBittorrent's status bar in view ([HomePort bar](#homeport-bar)); the pill fits everything.

Jellyfin on its own subdomain usually runs in **open** mode, so its apps keep signing in on their own. Add HomePort's
address to Jellyfin's *Known proxies* (Dashboard > Networking) so Jellyfin sees the real client address, and give the
app a long idle timeout (an hour) for quiet streams and WebSockets. Single sign-on into the web page works through
[Jellyfin's hand-off](#jellyfins-hand-off).

### Optional upgrade: subdomains

Three pieces, once, for the app domain (here `homeport.example.com`; apps become `jellyfin.homeport.example.com`):

1. **DNS**: a wildcard record `*.homeport.example.com` pointing where `homeport.example.com` points (a `CNAME` to it,
   or the same `A` record), at your DNS provider.
2. **Certificate**: one covering `*.homeport.example.com`. Wildcard certificates need a DNS challenge.
3. **Reverse proxy**: a catch-all sending `*.homeport.example.com` to HomePort, keeping the host name (as for any
   [gated host](#before-you-turn-it-on)) and passing WebSockets.

On **Synology DSM 7** the wildcard can't be a reverse proxy rule; it's a small nginx file of your own instead.

**Why not a rule.** DSM's template for a reverse proxy rule writes the source host name twice: as `server_name` and in
a guard, `if ($host !~ "(^<host name>$)") { return 404; }`. With `*.homeport.example.com` that guard is the regular
expression `(^*.homeport.example.com$)`, which nginx can't compile ("nothing to repeat"). DSM's own pages, the Login
Portal and every reverse proxy rule share that one nginx, so a configuration it can't load takes down every DSM web
service at once. (If DSM escaped the `*` instead, the guard would turn every real name away with a 404.) Don't try it.

**The catch-all file** sits next to the rules DSM generates. nginx always prefers an exact `server_name` over a
wildcard, whatever the file order, so every rule you already have keeps its host name; only names without a rule of
their own reach HomePort.

1. *Certificate*: Control Panel > Security > Certificate > **Add**. DSM's own Let's Encrypt only issues wildcard
   certificates for Synology DDNS names (`*.yourname.synology.me`); for your own domain, get one with a DNS challenge
   (for example `acme.sh` with your DNS provider's API) and **Import certificate** it there. The file below uses DSM's
   **default certificate**, so it follows renewals. DSM's own pages and every rule without a certificate of its own use
   the default too, so if you make this one the default, it must also cover those names: put them all in one
   certificate (`example.com`, `*.example.com` and `*.homeport.example.com`, say). To leave the default alone
   instead, replace the `system_default` include below with `ssl_certificate` and `ssl_certificate_key` lines pointing
   at the imported certificate's `fullchain.pem` and `privkey.pem` under `/usr/syno/etc/certificate/_archive/<its id>/`.
2. Over SSH, as root, create `/usr/local/etc/nginx/conf.d/http.<name>.conf` (any name; `http.homeport_edge.conf`,
   say), with your app domain in `server_name` and HomePort's port (`HOMEPORT_PORT`, 8090 in the compose file) in
   `proxy_pass`. For the app domain `homeport.example.com` (apps at `jellyfin.homeport.example.com`):

   ```nginx
   # /usr/local/etc/nginx/conf.d/http.homeport_edge.conf
   # Every *.homeport.example.com name without a DSM rule of its own goes to HomePort.
   server {
       listen 443 ssl;
       listen [::]:443 ssl;
       server_name *.homeport.example.com;

       # DSM's default certificate and TLS settings
       include /usr/syno/etc/www/certificate/system_default/cert.conf*;
       include /usr/syno/etc/security-profile/tls-profile/config/dsm.conf*;

       location / {
           proxy_pass http://127.0.0.1:8090;
           proxy_http_version 1.1;
           proxy_set_header Host              $host;
           proxy_set_header X-Forwarded-Host  $host;          # replace whatever the client sent
           proxy_set_header X-Real-IP         $remote_addr;
           proxy_set_header X-Forwarded-For   $remote_addr;   # one hop: replace, don't append
           proxy_set_header X-Forwarded-Proto $scheme;
           proxy_set_header Upgrade           $http_upgrade;  # WebSockets
           proxy_set_header Connection        $connection_upgrade;

           proxy_buffering         off;
           proxy_request_buffering off;    # stream uploads instead of spooling them on the system partition
           client_max_body_size    0;      # HomePort's upload limit per app decides
           proxy_connect_timeout   10s;
           proxy_read_timeout      3600s;  # at least as long as the longest idle timeout of your gated apps
           proxy_send_timeout      3600s;
       }
   }
   ```

   `server_name *.homeport.example.com` doesn't match the bare `homeport.example.com`, and a name under it that has a
   DSM rule or a custom block of its own keeps going there.
3. Check it and load it. A reload doesn't restart anything, and with `&&` a failed check loads nothing:

   ```bash
   sudo nginx -t -c /etc/nginx/nginx.conf.run && sudo /usr/syno/bin/synosystemctl reload nginx
   ```

   If the check fails, move the file out of `conf.d` straight away, before you change anything in DSM: DSM reloads
   nginx by itself when you save a rule or a certificate, and at every start, and would then load the broken file. Fix
   it and try again. To undo it later, move the file away and run the same line again.
4. **Keep a copy of the file somewhere else.** DSM doesn't know about it, and a DSM update can wipe customisations
   under `/usr/local/etc/nginx/conf.d`; after an update, check it's still there and put it back if not (a scheduled
   task that copies it back at boot works too).
5. Then **Admin > Gate > App addresses > Test again** in HomePort. Apps given an address of their own get subdomains
   from then on, and path-mode apps offer **Give it a subdomain of its own instead**.

With the wildcard in place, any name under the app domain reaches HomePort. A name that isn't HomePort's own or a
gated app's gets a plain `404` ([Unknown hosts](#unknown-hosts)). A name that has its own DSM rule never reaches
HomePort, so don't give an app a name that's already in use there.

## Health, maintenance and logs

- Every enabled backend is checked once a minute (an HTTP GET with a 5 second limit, four at a time). Any HTTP answer is
  "up"; a refused connection or a timeout is "down". The status shows on Admin > Gate; while **Proxy the hosts below** is
  off, one note above the table says the hosts aren't proxied yet (with **Turn on**), and apps with a host of their own
  are still checked, for forward auth ([below](#gate-or-any-proxy)).
- The backend check can't see sign-in, so the gate watches for it too: a signed-in browser that an app sends back to
  sign in 4 times within 30 seconds is in a **sign-in loop**. Instead of another round (and the browser's "too many
  redirects"), HomePort's sign-in page shows a card saying the app didn't get the sign-in and what to change, and the
  app's Status reads **Sign-in loops** for an hour, or until an app or the gate's settings change.
- When the app can't be reached, people see a HomePort "App unavailable" page (503) instead of an error; with
  Maintenance on, the maintenance page. These pages (and the 403 page) may be framed by HomePort's own origin from
  `PublicUrl`, so they show inside iframe tabs, and by no other site.
- An app whose saved settings the gate can't use, such as an address that isn't a valid name, is closed for everybody while
  the other apps keep working. Its Status says so, `GET /gate/health` has the reason in `problem` with `served` false, and
  HomePort's log has the details.
- Should the proxy refuse the gate's settings as a whole, every app answers "App unavailable" until they load again. Admin >
  Gate and the Overview's Health card say so, and `GET /gate/health` has the same reason and `served` false for every app.
  Saving an app or the gate tries again.
- The health check also notes the app's framing headers for the admin page ([Showing inside HomePort](#showing-inside-homeport)),
  sending the same `Host` live requests do (the public host name when **Send the public host name** is on).
- Decisions are logged at Debug; denied requests, dropped HomePort cookies and unreadable framing policies are counted
  per app per hour on the admin page (the dropped cookies and policies in a "Response fixes this hour" column that only
  shows once there was one). Every admin change is in the audit log: `gate.app.update` names the changed
  fields, with `Mode (Lan -> LanOnly)`, `PathRules`, `Framing (AppDecides -> OnlyHomePort)`, `ExtraFrameAncestors`, `FixHttpRedirects`,
  `ForwardCookies (All -> OnlyNamed)` and `CookieAllowList` among them (never the origins or cookie names themselves).
  An import adds one `gate.app.create` or `gate.app.update` per changed app and a `gate.import` summary; the audit page
  and the Overview read that as "imported gate rules: 3 apps added, LAN networks replaced", and the Overview folds the
  import's per-app entries into that one line. `ActivityTimeoutSeconds (100 -> 1200)` and `ConnectTimeoutSeconds` say
  the old and new timeouts. A change through the [API](#automating-the-gate) is written the same way, under the
  token's owner and marked with the token (`api:<id>`).

### What works through the gate

Everything passes as it happens; nothing waits for a whole answer or upload. Tests run each of these through the real
gate to a real app (`GateStreamingTests`), in path mode too for WebSockets and server-sent events.

| Traffic | Through the gate |
| --- | --- |
| WebSockets (`ws`, `wss`) | Yes, nothing to turn on: text and binary, large messages, subprotocols, and closing from either side with its code and reason. Also to `https` apps. |
| Server-sent events, long polling | Yes, each event arrives as the app sends it. |
| Range requests | Yes, so players can seek and downloads resume. |
| Large downloads and uploads | Yes, streamed and never held in memory; see [Uploads](#uploads). |
| gRPC and trailers | Not yet from outside: they need HTTP/2 all the way, and HomePort's own port speaks HTTP/1.1. The gate itself passes them both ways between HTTP/2 and an `https` app. gRPC to an `http` app isn't supported. |

- **Quiet connections** end at the app's **Idle timeout** (100 seconds by default) when nothing at all is sent in either
  direction. Many apps send a ping more often than that; raise it for one that drops its live updates. A reverse proxy
  in front has a timeout of its own (`proxy_read_timeout` in nginx).
- **Leaving.** A browser that closes the page, or cancels halfway, ends the request at the app too. An app that dies
  halfway gives a broken download, never one that looks complete.
- **Sign-in is checked when a connection opens.** Without access a WebSocket or stream gets `401` or `403` and the app
  never hears of it. It's checked again while it's open: see [When access ends](#when-access-ends).
- **Trickled uploads.** Small pieces of an HTTP/1.1 request body are passed on in blocks of about 4 KB, or when the
  body ends.

### When access ends

A WebSocket, stream, download or upload that's already open ends when the person couldn't open it any more. That covers
signing out, locking the screen, a session that expired or that an Admin ended, an account that was turned off or deleted, another group, a
stricter access mode, allow list or path rule, and an app that was turned off, removed or put in maintenance.

- **How soon.** Changes made in HomePort: within a few seconds. A session that runs out, or a change made with the
  admin command: within about 30 seconds.
- **Only what's affected.** Signing out on one device ends that session's connections, not those on other devices.
  Connections that needed no sign-in (open apps, LAN clients) stay, unless the rule that let them in changed or the
  app was told who the person is.
- **When the app was told who it is,** by the `Remote-*` headers or the Organizr-compatible cookie, the connection is that
  person's, also on the LAN and on open paths where no sign-in is needed. It ends when they sign out or lose access. It
  also ends when their user name, email address or group changes (or the group is renamed), because the app was told the
  old one. The page connects again and the app hears the new one. A new display name doesn't end anything. Guests stay,
  and so does everyone in open mode, where the gate tells the app nothing.
- **An app's own sign-in is the app's,** one that HomePort's single sign-on got (Jellyfin, Plex) included. The gate only
  follows HomePort's.
- **What the app's page sees.** A WebSocket gets a close code: `1008` when the person signed out or lost access or their account changed, `1001`
  when the app is off or in maintenance. If the browser doesn't answer, the connection is cut after 5 seconds. Anything
  else is cut off, so a download shows as failed, never as complete. Ordinary requests less than 5 seconds old get
  to finish first. A reconnect is checked like any new request.
- **When HomePort itself stops,** for an update or a restart: see [Updates and restarts](#updates-and-restarts).
- **When HomePort can't read its database**, or it takes longer than 10 seconds, nobody is cut off for their sign-in.
  HomePort logs a warning, tries again about every 5 seconds, and ends what it has to once it can read again. Changes to the
  app's own rules that HomePort already knows about still apply meanwhile.
- **With forward auth** your own reverse proxy holds the connections, so HomePort can't end them. They stay open until
  either side closes them or the proxy's timeout does.

### Updates and restarts

Apps behind the gate can't be reached while HomePort updates or restarts, so it stops quickly:

- **WebSockets and server-sent events** end at once. A WebSocket gets close code `1001`, "HomePort is restarting", and a
  second to answer. Most apps connect again by themselves, and so do HomePort's own pages.
- **Anything else,** a page, an upload, a download or a long poll, gets 5 seconds and is then cut off. A download shows as
  failed, never as complete.
- **What HomePort is saving** is saved as a whole or not at all, with its audit entry. The access log gets 2 seconds to write
  the lines that are still waiting. An email that's still waiting to be sent is lost, as it always was.

With nothing that hangs, HomePort stops in under 10 seconds, the time `docker stop` gives a container by default.

### Uploads

- **Streamed, never buffered.** A request body goes to the app as it arrives: nothing on the way (HomePort's
  middleware, the access log, the HomePort bar, antiforgery) reads or holds it, and a test proves the app gets the first
  bytes while the browser is still sending the rest. Responses stream the same way.
- **Size.** No limit by default (Kestrel's own 30 MB limit doesn't apply to gated hosts). **Upload limit (MB)** gives an
  app one: a body over it gets a plain `413` (at once when its `Content-Length` says so, else when the limit is
  reached). Leave it empty for Immich, Nextcloud, Seafile and other upload apps; set it for apps that never take big
  bodies.
- **Slow clients.** Kestrel's minimum upload rate (240 bytes a second after a 5 second grace) only drops a client
  that has all but stopped; it never slows a working upload down.
- **Speed.** The gate is one more hop: Kestrel reads the body and YARP writes it to the app, so the machine copies
  every byte twice more than with no proxy at all. On a busy development machine over loopback a 1 GB upload through
  the gate ran at about 60-90% of the speed straight to the app (`HOMEPORT_BENCH=1 dotnet test ... --filter-method
  "*Upload_throughput*"` measures it), and neither server GC nor Kestrel's inline scheduling changed that measurably,
  so HomePort keeps the defaults (workstation GC in the image, to keep memory low on a NAS). Behind DSM there are more
  hops: DSM's nginx, Docker's `docker-proxy` for the published `127.0.0.1:8090` port and, for an app on the NAS
  itself, `docker-proxy` again for the app's published port. To find out which hop costs what, compare an upload to
  `http://127.0.0.1:8090` (with the app's name in `Host`) with one to the app's port from the NAS shell; if
  `docker-proxy` is the cost, host networking for HomePort (`network_mode: host`, `ASPNETCORE_URLS=http://127.0.0.1:8090` so it still only listens on the NAS itself,
  `HomePort__TrustedProxyNetworks__0=127.0.0.1/32`) takes it out.

### Access log

`HomePort__GateAccessLog=true` (off by default) writes one JSON line per request on a gated host (or under a path-mode
app's prefix) to standard output, where `docker logs homeport` shows it:

```json
{"time":"2026-12-21T23:40:41.193Z","host":"sonarr.example.com","method":"GET","path":"/api/v3/queue","status":200,"bytes":5120,"durationMs":42,"client":"203.0.113.9","lan":false,"user":"alice","app":3}
```

- `path` never has the query string (API keys travel there); cookies and other headers are never written. `user` is
  the signed-in caller's user name, allowed or not, else `guest`; `client` the address the LAN rules use (`null` when a
  trusted proxy didn't say); `lan` whether it counts as the app's LAN; `app` the app's id; `bytes` the response body
  sent; `durationMs` until the request was done (for a WebSocket, until it closed).
- When `client` is `null`, `"passedOnBy": "192.168.1.20"` is the address that connected. **That's not the visitor's own**, and no
  rule uses it: it's a proxy, a tunnel, a router or Docker, so you can find out which device passes requests on.
  `clientUnknown` says why, with the same words as `why` in [`GET /https/visitors`](admin-api.md).
- Strings are JSON-escaped, so nothing a client sends can start a line of its own.
- With another proxy, each forward-auth check by one app's rules (`/auth/check?app=`) is a line too, with
  `"forwardAuth": true`: `path` and `method` are the ones the proxy named (`path` empty when it named none), `status`
  is HomePort's answer (`200`, `401`, `302`, `403`, `503`), `bytes` is `0`. Plain group checks aren't logged.
- Lines are queued in memory and written by one background task: a request never waits for the console, nothing goes
  to the database. If standard output can't keep up (more than 10,000 lines queued), lines are dropped and a warning
  says how many. When HomePort stops, the lines still queued get 2 seconds; a warning says how many didn't make it.
- Rotation is Docker's (`max-size` in the compose file). Turn it off again by removing the variable.

## Unknown hosts

With a wildcard catch-all in front of it (`*.example.com` to HomePort, see
[Optional upgrade: subdomains](#optional-upgrade-subdomains)), every name under the domain reaches HomePort.
HomePort only answers as itself on its own names: `PublicUrl`'s host, the names in `HomePort__AdditionalHosts__0..n`
(a test name such as `homeport-test.example.com`), and loopback (`localhost`, `127.0.0.1`, `[::1]`, for the
container's own healthcheck and an SSH tunnel). A gated app's host goes to the app. Any other name gets a plain `404`
("Not found", no cookie, no HomePort page): never the portal or the sign-in page, which on a stranger's name would
look like phishing and leave host-only cookies there. Path-mode apps answer only on HomePort's own names too.

These work on any name, as before:

- `/healthz` and `/healthz/ready`, for probes, and `/metrics` (it needs its API token anyway);
- `/.homeport/probe/...`, the [wildcard test](#homeport-bar-and-app-addresses);
- the [forward-auth endpoints](forward-auth.md) (`/auth/check`, `/api/v2/auth/...`): a proxy calls them by an internal
  name (`homeport:8080`) and names the protected app in `X-Forwarded-Host`, which only these endpoints read (from a
  trusted proxy, for the sign-in link's return address).

`HomePort__UnknownHosts` picks the answer: `NotFound` (the default), `Redirect` (a `302` to `PublicUrl`'s start page,
never to the path asked for) or `Allow` (HomePort answers on any name, as before this check existed; only for a
setup where nothing but your own names can reach it). Without `PublicUrl` every name is HomePort's. A name is compared
without its port, ignoring case and a trailing dot. An entry in `HomePort__AdditionalHosts` that isn't a host name or
an address (a scheme, a port, a wildcard) stops HomePort at start-up with a message saying so.

The host is the request's `Host` header, never `X-Forwarded-Host`; DSM's rules and the catch-all file in
[Optional upgrade: subdomains](#optional-upgrade-subdomains) pass the name the browser used. A proxy that rewrites
`Host` and only names the browser's host in `X-Forwarded-Host` gets its requests refused as unknown hosts; HomePort
logs a warning saying so once.

## Try a request

*Admin > Gate > Try a request* (Admins only) takes a page's address, a person (or nobody signed in) and a client IP,
and says what would happen: let in (and whether the app is told who), asked to sign in, refused, or the maintenance
page. For a request let in while the gate is on, it also lists what the app's [header rules](#header-rules) do, never a secret's value.
It uses the apps' rules as saved, without sending anything; while the gate is off it answers as a forward-auth
check with `app=` would.

## Gate or any proxy?

Who gets in is always HomePort's call, but the requests don't have to go through HomePort. There are two ways to run:

- **HomePort is the proxy.** Your reverse proxy (or DSM) sends the app's host to HomePort, and the gate does
  everything on this page.
- **Your proxy, HomePort's rules.** Caddy, Traefik, Nginx Proxy Manager or nginx proxies the app itself and asks HomePort
  about each request through [forward auth](forward-auth.md). `/auth/check?app=auto` applies an app's rules from
  Admin > Gate ([One app's rules](forward-auth.md#one-apps-rules)): its mode, group, allow lists, LAN networks and path
  rules. The app has to be on Admin > Gate and enabled; **Proxy the hosts below** can stay off.

Everything that changes the request or the answer on its way, or needs HomePort to own the address, only works with
HomePort as the proxy. Those options say **Needs HomePort as the proxy** in the app editor and the tab editor.

| Feature | Over forward auth | Notes |
| --- | --- | --- |
| Everyone signs in (`gate`) | Yes | `?group=N`, or `?app=auto` for the app's group and allow lists. |
| No sign-in at home, sign-in from outside (`lan`) | Yes | `?app=auto`. The client is the trusted proxy's `X-Forwarded-For` entry; a proxy that names nobody, or isn't trusted, never counts as the LAN. |
| Only from home, no sign-in (`lan-only`) | Yes | `?app=auto` answers `403` off the LAN, signed in or not, never a sign-in link. |
| Sign-in only on some paths (`paths`) | Yes | `?app=auto`, by the proxy's `X-Forwarded-Uri` or `X-Original-URI`. |
| Anyone on the internet, no sign-in (`open`) | Yes | `?app=auto` answers `200` and names nobody, or leave forward auth off for the app. |
| Who gets in (the highest group allowed) | Yes | `?group=N` or `?app=auto`. |
| Also allow users / groups | Yes | `?app=auto` only. |
| LAN networks (the app's or the gate's) | Yes | `?app=auto` only. |
| Path rules (sign-in, public, LAN only, same as the app) | Yes | `?app=auto` only. Without a usable page from the proxy (none, two that disagree, not a path, `.` or `..` segments), every rule applies at once. |
| Who's signed in (`Remote-*`), **Send who's signed in** | Yes | On every `200` for someone signed in; with `?app=` only as the gate would send them (not in `open` mode, not with the switch off). The proxy copies them and must drop the browser's own. |
| Sign-in redirect | Yes | `401` with `X-HomePort-Signin` (nginx, NPM), or a `302` with `redirect=1` (Traefik, Caddy). |
| Security alerts for public apps | Yes | They come from saving the rules, whoever enforces them. |
| Showing inside HomePort (framing, frame hint) | No | Rewrites the app's `frame-ancestors`. Your proxy can set fixed headers instead. |
| HomePort bar | No | Added to the app's pages on the way back. |
| Host-only cookie (handshake) | No | Needs `/.homeport/handshake` on the app's host. Forward auth reads the shared Organizr-compatible cookie (`HomePort__CookieDomain`). |
| Jellyfin's hand-off | No | Needs `/.homeport/jellyfin` on Jellyfin's host. Without the gate the parent-domain `jellyfin_credentials` still works ([forward-auth.md](forward-auth.md#jellyfins-cookie-without-the-built-in-gate)). |
| Plex sign-on | No | Plex Web has to run under HomePort's own address (path mode). |
| Seerr sign-on | Yes | `connect.sid` sits on the shared cookie domain. |
| Path mode (an app under HomePort's address) | No | HomePort owns that address. |
| Maintenance page | Traefik, Caddy | With `maintenance=1` on a check that names the app (`app=auto` or `app=<host>`, [forward-auth.md](forward-auth.md#authcheck)); otherwise the app stays reachable. |
| Health checks | Yes | HomePort checks each app's backend address itself, gate on or off (apps with a host of their own). |
| Idle and connect timeouts, upload limit | No | Set them in your proxy. |
| Send the public host name | No | Your proxy decides the `Host` the app gets. |
| Removing identity headers the browser sent | No | Your proxy must (see the snippets in [forward-auth.md](forward-auth.md)). |
| Keeping HomePort's cookies from the app, both ways | No | The app gets the Organizr-compatible cookie and could set cookies for the shared domain. |
| Cookies the app gets (allow list), Pass the Organizr cookie | No | Request rewriting. |
| Header rules | No | Your proxy has its own (`proxy_set_header` and `add_header`, Traefik's `headers` middleware, Caddy's `header_up` and `header_down`). |
| Fix http:// redirects | No | Response rewriting. Your proxy may have its own (`proxy_redirect`, Caddy's `header_down`). |
| `Cache-Control: private` on gated answers | No | Keep shared caches away from gated apps yourself. |
| Access log | With `app=` | Each check is a line in the [access log](#access-log); denials per hour aren't counted. |
| Unknown hosts get a 404 | No | HomePort only sees the names your proxy sends it. |

## Certificates

The reverse proxy in front of HomePort serves the certificates for these hosts. HomePort can also answer on HTTPS itself, for
now to try it out next to the proxy: [HomePort's own HTTPS](https.md), with [its own certificates](certificates.md).

## Who can change it

Only Admins change the gate (it decides who reaches other apps); Co-Admins can see the page. Scripts can do the same
through the [admin API](#automating-the-gate) with an Admin's token. The settings are
`gate.proxyEnabled`, `gate.lanNetworks`, `gate.appDomain`, `gate.appPort`, `gate.barStyle` and `gate.wildcard` (the last wildcard test)
in the `gate` section; apps are rows in `GatedApps`, each with its path rules as JSON in `PathRules` (apps made for a
tab have its id in `TabId`, path-mode ones their prefix in `PathPrefix`).

## Compared with organizr-gate

| | organizr-gate (nginx) | Built-in gate |
| --- | --- | --- |
| LAN bypass | nginx `satisfy any` | `lan` mode, only from addresses a trusted proxy vouched for |
| LAN only | nginx `allow` / `deny all` without `auth_request` | `lan-only` mode or a LAN-only path rule |
| Per-path rules | Extra `location` blocks | [Path rules](#path-rules) |
| Denied, not signed in | Redirect to the portal's root | Sign-in page, then back to the page asked for |
| Denied, signed in | Same redirect | A 403 page |
| Rules | A generated config and a reload | Admin > Gate, applied at once, or an [import](#importing-gate-rules) |

## Importing gate rules

**Admin > Gate > Import gate rules** takes a small JSON file describing apps and their rules, previews what it would
change and applies it in one go (Admins only). HomePort doesn't read nginx configuration: an nginx file can do far more
than a gate needs, and guessing at it would be the wrong kind of clever for something that decides who reaches what.
Instead you (or a script you trust) write the few facts the gate needs in this format.

```jsonc
{
  // Comments and trailing commas are fine.
  "format": "homeport-gate/1.1",          // required: this, or "homeport-gate/1" for the first format
  "lanNetworks": ["192.168.0.0/24"],      // optional: replaces the gate's LAN networks
  "appPort": "homeport",                  // optional: where your apps are reached, homeport | standard
  "apps": [
    {
      "host": "vault.example.com",        // required: the public host name
      "upstream": "http://192.168.0.21:80", // required for a new app: where the app listens
      "mode": "lan",                      // gate | lan | lan-only | paths | open
      "group": "User",                    // a number (0-998), a group's name, or "anyone signed in"
      "allowUsers": ["alice"],            // user names let in above the group
      "allowGroups": ["Family"],          // group names or numbers let in above the group
      "lanNetworks": [],                  // this app's own LAN networks (empty: the gate's)
      "signInPaths": [],                  // for "paths" mode
      "paths": [                          // path rules, see above
        { "prefix": "/admin", "access": "sign-in", "group": 0 },   // public | sign-in | lan-only | app
        { "prefix": "/api", "access": "public" }
      ],
      "acceptAnyCertificate": false,
      "allowLocalBackend": false,
      "preserveHost": true,
      "enabled": true,
      // From format 1.1 on:
      "hostOnlyCookie": true,             // the host-only cookie handshake
      "framing": "allow-homeport",        // app-decides | app-or-homeport | allow-homeport | only-homeport
      "extraFrameAncestors": ["https://dash.example.com"],
      "fixHttpRedirects": true,
      "showOnStartPage": false,           // show it on the start page or in the menu; no use for an app made for a tab
      "injectBar": false,                 // the HomePort bar (keeps the app's bar style)
      "forwardCookies": "only-named",     // all | only-named
      "cookieAllowList": ["SonarrAuth", "app_*"],
      "activityTimeoutSeconds": 1200,     // idle timeout, 10-86400
      "connectTimeoutSeconds": 10,        // 1-300; 0 puts back the default (5)
      "maxRequestBodyMegabytes": 4096,    // upload limit in MB; 0 means no limit (the default)
      "identityHeaders": true,            // send Remote-User and friends (the default); false sends none
      "headerRules": [                    // the whole list, in order; [] removes them all
        { "on": "response", "action": "remove", "name": "X-Powered-By" },
        { "on": "request", "action": "set", "name": "X-Client", "value": "{client-ip}" },
        { "on": "request", "action": "set", "name": "X-Api-Key", "secret": true }  // the value is never in a file
      ]
    }
  ]
}
```

- **Formats.** `homeport-gate/1.1` adds `open` mode and the fields after `enabled` above. A `homeport-gate/1` file
  still imports exactly as before; one that uses `open` or a 1.1 field is refused with a note to say `1.1`, so a file
  can't mean more than its format says.
- Apps are matched by host. An app already on the gate is updated with the fields the file gives; **a field left out
  keeps its current value** (maintenance, the bar style and anything else the file can't say are never touched by an import). A
  new app starts from the defaults, with `group` 0 (Admins only) unless the file says otherwise. Apps the file
  doesn't name are left alone; nothing is deleted.
- A secret in `headerRules` never comes in a file: leave `value` out, and the one stored for that header stays. An app without one skips the
  rule until an Admin types the value in its settings.
- List fields take one value per entry (`"cookieAllowList": ["a", "b"]`, not `["a, b"]`).
- `ownerRef` (any format) is a service's own id for an app. Only a token limited to one owner (Rigging's) sends it,
  through the admin API or a plan ([admin-api.md](admin-api.md#owners)); a file imported on this page can't.
- Every app goes through the same checks as the form; the file is checked as a whole. Unknown fields (a typo like
  `upsteam`), a `null` list entry, unknown users or groups, a bad prefix or network, a host listed twice, a `group` on a rule that isn't
  `sign-in`: any problem and **nothing** is imported. The preview lists every problem at once.
- **Preview** runs the real import in a transaction and throws it away, so it shows exactly what **Apply import** will
  do: per host `Add` (with the mode, the upstream and who gets in, worked out like the summary on the app's panel),
  `Update` (with the changed fields and their new values, and who gets in now when one of them changes access) or
  `No change`,
  and whether the LAN networks change. Apply is only offered for the text you previewed.
- Paste up to 64,000 characters; drop or browse for a bigger file (at most 1 MB) instead, which stays on the server. At most 200
  apps. Apply reloads the gate at once and only says it worked when the import was saved **and** the gate loaded it;
  otherwise it shows what went wrong.

### From an nginx gate

Go through the gate's `server` blocks one by one. For each gated host:

| In nginx | In the file |
| --- | --- |
| `server_name sonarr.example.com;` | `"host": "sonarr.example.com"` |
| `proxy_pass http://192.168.0.20:8989;` in the main `location /` | `"upstream": "http://192.168.0.20:8989"` |
| `auth_request` to `/api/v2/auth/4` (or `auth-4`, `?group=4`) | `"group": 4`, `"mode": "gate"` |
| `satisfy any;` with `allow 192.168.0.0/24; deny all;` and the `auth_request` | `"mode": "lan"`; the `allow` networks go in `lanNetworks` (the top-level one if every host uses the same) |
| `allow 192.168.0.0/24; deny all;` and no `auth_request` | `"mode": "lan-only"` |
| A `location /admin` that drops `satisfy any` (only `auth_request`, maybe to a lower group) | `{ "prefix": "/admin", "access": "sign-in", "group": 0 }` |
| A `location /api` with `auth_request off;` | `{ "prefix": "/api", "access": "public" }` |
| A `location /internal` with only `allow` / `deny all` | `{ "prefix": "/internal", "access": "lan-only" }` |
| `proxy_ssl_verify off;` to an https backend | `"acceptAnyCertificate": true` |
| `proxy_set_header Host $proxy_host;` (the backend's own name) | `"preserveHost": false` |

Things to check while translating:

- nginx `location` prefixes are plain string prefixes (`location /admin` also matches `/administrator`); HomePort's
  match whole segments. Write the prefix without the trailing slash; `/admin` covers `/admin/...`.
- Regex locations (`location ~ ...`) don't translate one to one: list the plain prefixes they are meant to cover.
- The usual `proxy_set_header` lines (`Host`, `X-Real-IP`, `X-Forwarded-*`, `Upgrade`) aren't needed: the gate sends those
  itself (see [Headers and cookies](#headers-and-cookies)). Other `proxy_set_header`, `add_header` and `proxy_hide_header`
  lines become `headerRules`.
- Rewrites and `return` redirects have no place in the file.
- On `401` an nginx gate sends people to the portal's root; the built-in gate sends them to the sign-in page and back.

Example: this nginx gate (Sonarr for Users with the LAN bypass, FlareSolverr only on the LAN, Vaultwarden with the LAN
bypass except for `/admin`, which needs an Admin from anywhere)

```nginx
server {
    server_name sonarr.example.com;
    location / {
        satisfy any;
        allow 192.168.0.0/24;
        deny all;
        auth_request /auth-4;
        proxy_pass http://192.168.0.20:8989;
    }
}
server {
    server_name flaresolverr.example.com;
    location / {
        allow 192.168.0.0/24;
        deny all;
        proxy_pass http://192.168.0.20:8191;
    }
}
server {
    server_name vault.example.com;
    location / {
        satisfy any;
        allow 192.168.0.0/24;
        deny all;
        auth_request /auth-4;
        proxy_pass http://192.168.0.21:80;
    }
    location /admin {
        auth_request /auth-0;
        proxy_pass http://192.168.0.21:80;
    }
    location /api {
        auth_request off;
        proxy_pass http://192.168.0.21:80;
    }
}
```

becomes

```json
{
  "format": "homeport-gate/1",
  "lanNetworks": ["192.168.0.0/24"],
  "apps": [
    { "host": "sonarr.example.com", "upstream": "http://192.168.0.20:8989", "group": 4, "mode": "lan" },
    { "host": "flaresolverr.example.com", "upstream": "http://192.168.0.20:8191", "mode": "lan-only" },
    {
      "host": "vault.example.com", "upstream": "http://192.168.0.21:80", "group": 4, "mode": "lan",
      "paths": [
        { "prefix": "/admin", "access": "sign-in", "group": 0 },
        { "prefix": "/api", "access": "public" }
      ]
    }
  ]
}
```

Paste it, **Preview**, check the table, **Apply import**. Then point the hosts at HomePort in your reverse proxy and turn
**Proxy the hosts below** on, as in [Before you turn it on](#before-you-turn-it-on).

## Automating the gate

Scripts, AI agents and Rigging (the suite's wiring service) manage the gate through HomePort's
[admin API](admin-api.md), under `/api/admin/v1/gate`, with an API token from **Admin > API tokens** (or an Admin's
session). Answers are JSON; errors are problem details with a stable `code`; each app and the settings carry an
`ETag` to send back in `If-Match`.

| Route | Scope | Does |
| --- | --- | --- |
| `GET /api/admin/v1/gate/apps` | `gate:read` | Every app (`items`): its settings in the [import file's](#importing-gate-rules) words (`host`, `upstream`, `mode`, `group`, `enabled`, the timeouts, ...), plus `id`, `pathPrefix`, `tabId`, `owner` and `ownerRef` (who manages it: `homeport`, `rigging`, `ship` or `external`, and their id for it), `sameOriginConfirmed`, `maintenance`, `whoGetsIn` (the summary sentence) and `health`. A secret in `headerRules` only shows as `***Secure***`. |
| `GET /api/admin/v1/gate/apps/{id}` | `gate:read` | One app, the same way, with its `ETag`. |
| `PATCH /api/admin/v1/gate/apps/{id}` | `gate:write` | Changes the fields the body gives, in the import file's words; the others stay. Answers `message` (the change in words, or `No change`) and the `app` as saved. |
| `DELETE /api/admin/v1/gate/apps/{id}` | `gate:write` | Deletes the app as the editor does (an app made for a tab gives the tab its own address back, opening in a new window). Takes `If-Match`; answers `204`. |
| `GET /api/admin/v1/gate/health` | `gate:read` | `gateOn`, and per app `health`: `status` (`up`, `down`, or `unknown` before the first check), `statusCode`, `problem`, `checked`, and `served` (the gate routes it now). |
| `GET /api/admin/v1/gate/settings` | `gate:read` | `proxyEnabled`, `active` (on and usable), `lanNetworks`, `appDomain`, `appPort` (`homeport`, `standard`, or null while nobody chose, which is the standard port), and, read-only from the environment, `portalHost`, `additionalHosts`, `unknownHosts` and `accessLog`. |
| `PUT /api/admin/v1/gate/settings` | `gate:write`, High risk | `proxyEnabled`, `lanNetworks` (the whole list) and/or `appPort` (`homeport` or `standard`); a field left out stays. A person who adds a network or moves the apps to another port [confirms it's them](sso.md#what-else-asks-for-it). |
| `POST /api/admin/v1/gate/import?preview=true` | `gate:write` | The [import](#importing-gate-rules), body = the file (either format). `preview=true` (the default) changes nothing; `preview=false` applies it and takes an `Idempotency-Key`. Answers `changes` (`host`, `action` `Add`, `Update` or `No change`, `details`, `changesAccess`: the change is High risk, as below), `lanChange`, `highRisk` and `errors`; any error and nothing is imported. |

What the API refuses, as the editor does:

- Anything the form refuses (`422`, with the same words), unknown fields, and the host or group of an app made for a
  tab (the tab editor's).
- **Path-mode apps** can be read but not changed (`403` `gate.path-mode`): they share HomePort's origin, so only an
  Admin signed in to HomePort confirms and edits them, in the tab editor.
- **Who gets in is High risk.** A new app; a change to an app's mode, group, allow lists, LAN networks, path rules,
  upstream, host or "send the public host name" (an open app pointed at another service, or at another virtual host of
  the same one, would publish that one); turning an app back on; turning `identityHeaders` on (the app then trusts
  who HomePort says is signed in; turning it off is Normal); any change to `headerRules`; and the gate's own
  settings need a token with `admin:high` (`403` `auth.high-risk` otherwise). An Admin's session decides by level, as on
  the page, and [confirms it's them](sso.md#what-else-asks-for-it) for a new app, another host or address, more passed on to the app, or a change to who
  opens it without signing in (a less strict mode or path, more LAN networks of its own, or turning off an app that only
  opens at home). Everything else (timeouts, upload limit, framing, cookies, the bar, turning an app off) only
  needs `gate:write`. Maintenance is read-only through the API; change it on Admin > Gate. A preview tells you up front: `highRisk: true`.
- **Owners.** A token limited to one owner (Rigging's) only changes that owner's apps (`403` `owner.not-yours`), and
  apps it imports belong to that owner.

Every change goes through the same checks as the editor, is in the audit log like a change on the page (under the
token's owner, through `api:<token id>`), and applies at once. The admin API's rate limits apply.

```bash
H="Authorization: Bearer $TOKEN"                 # a gate:write token; keep it out of shell history
B=https://homepage.example.com/api/admin/v1/gate
curl -fsS -H "$H" $B/apps
curl -fsS -H "$H" $B/health

# Raise Jellyfin's idle timeout, but only if nobody changed the app since you read it
etag=$(curl -fsS -D - -o /dev/null -H "$H" $B/apps/7 | sed -n 's/^etag: //Ip' | tr -d '\r')
curl -fsS -X PATCH -H "$H" -H "If-Match: $etag" -H 'Content-Type: application/json' \
  -d '{"activityTimeoutSeconds": 3600}' $B/apps/7

# Preview a file, then apply it
curl -sS -X POST -H "$H" -H 'Content-Type: application/json' --data-binary @gate.json "$B/import?preview=true"
curl -fsS -X POST -H "$H" -H "Idempotency-Key: gate-$(date +%s)" -H 'Content-Type: application/json' \
  --data-binary @gate.json "$B/import?preview=false"
```

The routes are in the OpenAPI document, `/openapi/v1.json`.