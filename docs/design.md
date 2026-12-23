# HomePort design proposal

Status: **approved by Josh on 2026-12-17.** Nothing beyond the scaffold is built yet.

HomePort is an original homepage portal in C#: tabs, a homepage with widgets, users and groups, single sign-on and a
forward-auth gate. It's for anyone who wants their web apps in one place (a home server, a family, a small business,
a team), not only homelabs. It is compatible with Organizr where that matters (importing an existing install, the forward-auth
endpoint and the `jellyfin_credentials` cookie the Jellyfin SSO plugin reads) and otherwise free to do things its own way. It is built from
the behavior spec in [`docs/spec/`](spec) under the clean-room rules in [CONTRIBUTING.md](../CONTRIBUTING.md).

## Goals

1. Replace Josh's Organizr without anyone noticing, other than a nicer UI: same tabs, users, groups, SSO and gate.
2. Code Josh can read: plain ASP.NET Core, short files, no layers for their own sake.
3. No plaintext secrets anywhere, and as few stored secrets as possible.
4. Make `organizr-gate` unnecessary. Work well next to SHIP (shared AD and Entra, links between the two) while each
   app stays complete on its own.

## Projects

Mirrors SHIP's layout (`src/`, `tests/`, central package versions, xunit v3).

| Project | What lives there |
| --- | --- |
| `src/HomePort.Web` | The app. ASP.NET Core host, Blazor UI, HTTP endpoints, sign-in. Folders by feature: `Tabs/`, `Users/`, `Homepage/`, `Auth/`, `Gate/`, `Compat/` (Organizr-compatible endpoints), `Settings/`, `Hosting/`. |
| `src/HomePort.Data` | The database: entity classes, `HomePortDb` (EF Core `DbContext`), migrations, and the secret protector. Used directly by the endpoints; no repository layer. |
| `src/HomePort.Integrations` | One folder per third-party app (Plex, Speedtest, UniFi, qBittorrent, ...). Each is a small typed `HttpClient` written from that app's public API docs plus the widget's settings class. |
| `src/HomePort.Import` | The Organizr importer: reads `organizr.db` and `config.php` and produces HomePort entities. The only code that knows Organizr's storage format. |
| `tests/HomePort.Tests` | Unit and in-process tests (`WebApplicationFactory`). Runs in CI. |
| `tests/HomePort.Parity` | Black-box parity tests: the same HTTP requests against a real Organizr container and HomePort, comparing status codes, headers, cookies and JSON shape. Opt-in, needs Docker. |

Four source projects is the most it should need. A feature that is only a page and an endpoint stays inside
`HomePort.Web`.

## Data storage

- **SQLite** at `/config/homeport.db` via **EF Core** (migrations run at startup, after an automatic backup copy of
  the database). SQLite keeps it a single-file, single-container app like Organizr.
- Tables, roughly: `Users`, `Groups`, `Categories`, `Tabs`, `HomepageItems` (widget type, order, size, settings JSON),
  `Bookmarks`, `Settings` (one row per settings section, stored as JSON and bound to a plain C# class), `Secrets`,
  `Sessions` (for revocation and "sign out everywhere"), `AuditLog`.
- **Groups keep Organizr's numeric levels** (0 Admin, 1 Co-Admin, ... 999 Guest) so imported tab permissions and
  `/api/v2/auth/<group>` thresholds mean exactly the same thing.
- Bootstrap settings (data path, trusted proxies, cookie domain) come from environment variables
  (`HomePort__...`), everything else is edited in the UI.

## Secrets (the NAS incident rules)

- **Fewer secrets first.** AD sign-in binds as the user who is signing in, so there's no LDAP service-account password.
  Entra ID uses a **certificate credential** that HomePort generates and keeps in `/config/keys` (you upload only the
  public cert to the app registration), so there's no client secret.
- **What must be stored** (integration API keys and tokens) goes in the `Secrets` table, encrypted with ASP.NET Core
  Data Protection. Keys live in `/config/keys` (mode 700). A stolen database, backup or export is useless on its own.
- **Or not stored at all:** any secret setting can instead point at a file, e.g. a Docker secret at
  `/run/secrets/plex_token`.
- Secret fields are write-only in the UI and API (you can replace a value, never read it back), never logged and never
  included in exports or diagnostics.
- Honest limit, same as SHIP's docs: root on the host can still read the keys. Encryption protects backups, exports
  and file leaks, not a compromised host.

## Authentication and sessions

- **Sign-in backends:** local accounts, LDAP/AD (LDAPS, `System.DirectoryServices.Protocols`), "both" (Organizr's
  behavior, as described in the spec), and OpenID Connect (Entra ID, or any OIDC provider) with the
  standard ASP.NET Core OIDC handler. The sign-in page can be **SSO-first** (one big "Sign in with Microsoft" button,
  password form behind a link), like Josh's fork.
- **Passwords:** new and changed passwords use ASP.NET Core Identity's `PasswordHasher` (PBKDF2). Imported Organizr
  hashes are verified in their original format on the user's next sign-in and then rehashed.
- **Session:** a HomePort cookie (ASP.NET Core cookie authentication, encrypted by Data Protection), always host-only
  (`__Host-homeport_session` over https), so no other app under the domain receives it. The configurable cookie domain
  (`.josh-nas.com`) only carries the compatibility token and the SSO cookies. Server-side session rows allow revocation.
- **Compatibility token:** where other software reads Organizr's own session cookie (the nginx gate), HomePort also
  issues a cookie with the name, format and claims the spec describes, so it keeps working unchanged. HomePort, unlike
  Organizr, verifies the token's signature on every request, and with a shared cookie domain accepts it only for forward auth. Old Organizr sessions are **not** carried over by
  default: everyone signs in once after the switch (safer after this week's incident); the importer can opt in.
- **SSO into other apps** depends on how each app keeps its sign-in, because a shared parent domain shares
  cookies but not browser storage (`localStorage` belongs to one origin):
  - *Cookie-based* apps (Seerr/Overseerr): HomePort gets the app's session through its API and sets the cookie on
    the shared domain.
  - *Storage-based* apps need a handoff that runs on the app's own origin. Jellyfin already has one: Josh's
    Jellyfin SSO plugin runs a small script on Jellyfin's origin that reads a parent-domain cookie
    (`jellyfin_credentials`) and signs the web client in. HomePort sets that cookie exactly as the spec describes.
  - Plex Web keeps its token in its own origin's storage and has no such hook, so Plex SSO only works when Plex is
    served under the portal's origin or through Plex's own sign-in. The spec notes it is effectively inactive in
    Josh's setup today; it stays "best effort" until there's a supported handoff.
- 2FA (TOTP) for local accounts, and rate limiting on every sign-in path.

## Forward auth and the built-in gate

- **Compatible endpoint:** `GET /api/v2/auth/{group}` returns 200 or 401 exactly as the spec says, reading the session
  cookie, so `organizr-gate` keeps working on day one.
- **Native endpoint:** `GET /auth/check?group=..` with the usual reverse-proxy conventions (Traefik/Caddy/nginx
  `auth_request`): reads `X-Forwarded-Host`/`-Uri` and returns `Remote-User`, `Remote-Email`, `Remote-Groups`
  headers. A denied check answers **401** (not signed in) or **403** (signed in, not allowed), never a redirect,
  because nginx `auth_request` treats a redirect from the check as an error. The proxy sends the browser to
  HomePort's sign-in page itself. So that the return URL survives intact (query strings included), the 401 response
  carries an `X-HomePort-Signin` header with the absolute sign-in URL (`https://portal/signin?rd=<return URL>`, where only the `rd` value is percent-encoded) that HomePort built from
  `X-Forwarded-*`/`X-Original-URI`; nginx copies it with `auth_request_set $signin $upstream_http_x_homeport_signin;`
  and redirects with `error_page 401 = @signin;` + `location @signin { return 302 $signin; }`. HomePort only accepts
  return URLs on hosts it is configured to protect.
  An optional `?redirect=1` mode answers with a 302 for proxies that support it (Traefik `forwardAuth`, Caddy).
- **Built-in gate (replaces `organizr-gate`):** DSM's reverse proxy can't call an auth endpoint, which is why the nginx
  container exists. HomePort can optionally do that job itself with Microsoft's YARP reverse-proxy library: a table of
  host → backend, mode (`gate`, `lan`, `lan-only`, `paths`), optional per-path rules and minimum group, edited in the
  admin UI (or imported from a small JSON file), with a trusted-networks LAN
  bypass. DSM then forwards those hosts to HomePort instead of nginx. Same behavior as `gate_conf.py`, one less
  container.

**Why YARP over nginx for the gate** (nginx stays fully supported through the forward-auth endpoints):

| | nginx + `auth_request` | Built-in gate (YARP) |
| --- | --- | --- |
| Auth check | An extra HTTP sub-request to the portal for every request, including every image and script | In-process: the session cookie is checked in memory, no extra hop |
| Rules | A generated config file, a script and a reload | Edited in HomePort's admin UI with the same users and groups, applied instantly |
| After sign-in | Possible with extra config (today's gate just sends you to the homepage) | Returns you to the page you asked for by default |
| Logging | nginx access log, separate from users | Audit log with the HomePort user name for every gated host |
| Moving parts | One more container and config to secure and update | None extra |
| Maturity and raw speed | Battle-tested, best for heavy static/streaming traffic | Microsoft-maintained and production-grade (WebSockets, streaming, uploads), but newer here |
| If HomePort is down | Gated hosts are down too (the auth check fails) | Same |

So the gate is about simplicity and security, not raw speed. It's built after the forward-auth endpoints, behind a
setting, and the cutover from `organizr-gate` is a separate decision.

## UI

Blazor, with the render mode chosen per page:

- **Everyday pages (sign-in, the tab shell, the homepage) are server-rendered** HTML with a little JavaScript, no live
  connection. They load fast, work through any reverse proxy without WebSocket setup, survive restarts without a
  "reconnecting" banner and scale to many users. Widgets refresh by fetching small JSON endpoints.
- **Admin pages use interactive server rendering with MudBlazor** (rich forms, tables, drag and drop for ordering),
  where a live connection is worth it and only admins pay for it.
- Shared design tokens with SHIP (same blue to teal palette and fonts, [branding/tokens.md](branding/tokens.md)) so the
  projects feel related without being identical. Light and dark mode, mobile friendly.
- The portal shell is a sidebar of tabs grouped by category. Iframe tabs stay loaded when you switch away (shown and
  hidden by a few lines of JavaScript) so apps don't reload. New-window tabs open in a new window, the homepage tab
  shows widgets.
- Homepage widgets are cards that refresh on their own timer. Data is fetched server-side, so API keys never reach the
  browser.
- Admin pages for tabs, categories, users, groups, homepage, gate and settings, plus an import wizard.
- Icons: MudBlazor's Material icons (Apache-2.0) and app logos from
  [homarr-labs/dashboard-icons](https://github.com/homarr-labs/dashboard-icons) (Apache-2.0), plus uploads. The app
  logos remain trademarks of their owners. Icon-font references (`fontawesome::cog`, `materialize::home`, ...) use
  icon fonts bundled in `wwwroot/fonts/icons`: Font Awesome Free, Material Design Icons, Simple Line Icons, Themify
  Icons and Weather Icons (licenses in `THIRD-PARTY-NOTICES.txt`). Nothing from Organizr.
- Only the admin pages need WebSockets through the reverse proxy.

## Organizr importer

- Upload `organizr.db` and `config.php` in the import wizard, or run
  `dotnet HomePort.Web.dll import --db organizr.db --config config.php` against a copy.
- `config.php` is **read with a small parser for the array literal it contains, never executed**.
- **Dry run first:** a report of what will be created (tabs, categories, users, groups, homepage widgets and order,
  bookmarks, SSO and LDAP settings), what can't be mapped, and which settings are weaker than HomePort's defaults.
- Encrypted values in `config.php` are decrypted as the spec describes and immediately re-protected with HomePort's
  keys; you can also choose to skip secrets and re-enter them.
- Imported files are only read from a copy and deleted after import. Real data never goes into the repo or tests;
  tests use a synthetic fixture database built from the spec.

## Compatibility endpoints and parity testing

- Organizr-compatible routes live in `HomePort.Web/Compat/`, one file per area, implemented only from `docs/spec/`.
  They share one helper that builds Organizr's response envelope.
- MVP compatibility surface: `/api/v2/auth/<group>` for the nginx gate; the `jellyfin_credentials` cookie contract
  (set at sign-in, cleared at sign-out, on the parent domain, as `docs/spec/compatibility.md` §B describes; the plugin
  itself calls no HomePort endpoint); and the sign-in/session routes behind them. The optional plugin-management
  admin routes come later. The rest of the 264 routes follow in batches, ordered by how likely something external
  calls them.
- Parity tests run **separate, throwaway Organizr containers** (other ports, seeded with fake users), never Josh's dev
  container on port 8091 or the NAS. Two baselines: Josh's fork built from the commit the spec pins (`2853c13`), which
  is the reference for MVP behavior including the fork-only Entra and Seerr/Jellyfin SSO; and the official upstream
  image for upstream-only behavior. The harness builds the fork image from the Git URL without anyone reading its
  source. Each test sends the same request to both apps and compares the observable result.

## SHIP integration

SHIP and HomePort are separate products. Each works fine alone, and every integration between them is optional and
off by default. The user guide is the wiki page
[Using HomePort with SHIP](https://github.com/joshlove007/HomePort/wiki/Using-HomePort-with-SHIP).

- **SHIP is not an identity provider.** It signs people in to SHIP only (a directory password checked by its broker
  on a domain controller or, in its direct LDAP mode, by SHIP itself, or Entra ID for AD accounts) and serves no
  OpenID Connect endpoints to other apps. HomePort keeps its own sign-in.
  If SHIP ever adds OIDC provider support, HomePort's generic OIDC preset would work with it unchanged. Until then,
  *Admin > Single sign-on* shows a SHIP card first that says so, links to SHIP's docs, and shows "Set up" when one of
  the providers there points at SHIP (its discovery URL is on SHIP's address as HomePort knows it, or it's named SHIP).
- **Shared directory.** HomePort's LDAP sign-in can point at the same AD domain SHIP manages, binding as the user, and
  its directory group mapping turns AD groups into HomePort groups. A password changed in SHIP works in HomePort at
  the next sign-in. With `both`, the saved copy of the old one only works while the directory can't be reached
  ([auth-and-sso.md §9 item 20](spec/auth-and-sso.md)), so the guide still recommends "the directory only"
  (`external`).
- **Shared Entra tenant, two app registrations.** Both can offer "Sign in with Microsoft" from one tenant, each with its
  own registration and credential. With its default matching, SHIP only accepts accounts synced from AD
  (`onprem_sid`).
- **Links, not trust.** SHIP is shown as a HomePort tab (new window recommended, so people see SHIP's address before
  typing a password). HomePort's "Forgot password?", "Forgot username?" and "Create account" links (`loginResetUrl`,
  `loginForgotUsernameUrl`, `loginRegisterUrl`) can point at SHIP's `/forgot`, `/forgot-username` and `/register`. A
  generic "Password portal" setting with a SHIP preset and a SHIP
  status widget (reading SHIP's `/metrics`) are next.
- **Never:** SHIP behind HomePort's gate or with the HomePort button, shared keys, cookies or app registrations, or
  SHIP's broker port through any proxy.
- Shared look: [branding/tokens.md](branding/tokens.md), to be copied unchanged into SHIP.

## Build order

1. **Foundation:** data model, local sign-in, groups, tabs, categories, the portal shell UI and admin pages, importer
   with dry run. Prove it with your real export (on your machine, never committed).
2. **Identity:** LDAP/AD and "both" mode, Entra OIDC, SSO-first sign-in page, cross-subdomain cookie,
   `/api/v2/auth/<group>`, the `jellyfin_credentials` cookie, first parity tests.
3. **Homepage:** Bookmarks, Plex, Speedtest, UniFi and qBittorrent widgets, the Speedtest plugin, SSO into Plex,
   Jellyfin and Overseerr. This completes the MVP.
4. **Gate:** built-in YARP gate and the native forward-auth endpoint; cutover plan from `organizr-gate`.
5. **Everything else** in batches: remaining API routes, the other homepage integrations and plugins, until it's 1:1.
6. **SHIP, side by side:** the "using them together" guide and example compose file, shared design tokens, a
   "Password portal" setting with a SHIP preset, and a SHIP status widget. All optional.

## Decisions

- UI: per-page render modes as above (Josh: "pick whatever is best").
- Parity tests may run a separate throwaway Organizr container (approved).
- Built-in gate: optional, after the forward-auth endpoints; cutover from `organizr-gate` decided later.
- Product wording: "Homepage Portal", not "Homelab Portal".
- Plex SSO: each user can link their Plex account once (Plex's PIN sign-in); HomePort stores that user's Plex token
  encrypted and uses it for SSO where Plex supports it.
- Sign-in page: SSO-first layout with a big "Sign in with Microsoft" button, no automatic redirect.
- Bookmarks page access: keep Organizr's behavior (visible to everyone once a Bookmarks tab exists).
