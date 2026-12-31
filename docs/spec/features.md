# Feature inventory

Tier: **MVP** = what the owner uses today and HomePort's first release must provide (behaviour-compatible);
**Later** = may come after. "Fork" = only in joshlove007/Organizr, not upstream.

## 1. Portal shell and navigation

| Feature | Description | Tier |
|---|---|---|
| Tabs | Admin-defined menu entries; the core of the product. | **MVP** |
| Tab type: iframe (1) | Opens the app inside the portal in an iframe (sandbox / allow attributes from config). | **MVP** |
| Tab type: internal (0) | Portal-rendered page (homepage, settings, bookmarks) loaded into the content area. | **MVP** |
| Tab type: new window (2) | Opens the URL in a new browser tab. | **MVP** |
| Categories | Collapsible menu groups with icon; "Unsorted" (id 0) built in. | **MVP** |
| Tab/category ordering | Drag-and-drop order persisted as integers. | **MVP** |
| Per-tab access range | `group_id` (least privileged) .. `group_id_max` (most privileged), `add_to_admin`. | **MVP** |
| Default tab | Tab opened at start-up. | **MVP** |
| URL variables | `{domain}`, `{username}`, `{username_lower}`, `{email}`, `{group}`, `{group_id}`, `{komga}` substituted in tab URLs. | **MVP** |
| Local URL | Alternate `url_local` used when the client is on a local network. | Later |
| Enabled flag | Hide a tab from everyone without deleting it. | **MVP** |
| Splash page | Grid launcher of tabs flagged `splash`. | Later |
| Tab preload | Load selected tabs in the background at start-up. | Later |
| Tab auto-close / auto-reload | Close idle or reload tabs after `timeout_ms`. | Later |
| Tab status ping | Up/down dot (and latency) per tab via `ping_url`, sounds on change. | Later |
| iframe sandbox / allow lists | Global iframe attributes (`sandbox`, `iframeAllow`). | **MVP** |
| Unsorted placement | Uncategorised tabs at top or bottom of the menu. | **MVP** |
| Menu behaviour options | Collapsible side menu, auto-expand, auto-collapse categories. | Later |
| Branding | Title, logos, login wallpaper, favicon. | Later (title **MVP**) |
| Themes, styles, colours, custom CSS/JS | Visual customisation; theme marketplace. | Later |
| Lock screen | Inactivity lock requiring the password. | Later |
| Notifications style / sounds | Toast library and position. | Later |
| Translations | Multi-language UI strings (not to be reused). | Later |
| User menu links | GitHub/docs/support links toggles. | Later |

## 2. Users, groups, sessions

| Feature | Description | Tier |
|---|---|---|
| Groups / privilege levels | Admin 0 … User 4, custom 5+, Guest 999; lower = more privileged. | **MVP** |
| Group CRUD | Create, rename, icon, default group; system groups protected. | **MVP** |
| User CRUD | Admin create/edit/delete users; group assignment. | **MVP** |
| Self-service profile | User changes own username/email/password/avatar. | **MVP** |
| Sessions list / revoke | User sees own sessions (from `/launch`/`/token/me`) and revokes one. | **MVP** |
| Gravatar default avatars | New users get a Gravatar URL. | **MVP** |
| Profile picture sync (fork) | From LDAP photo, Entra Graph photo or IdP `picture`; scheduled directory refresh. | **MVP** |
| User import | Import users from Plex friends, Jellyfin, Emby. | Later |
| Lock / unlock users | Admin or self lock flag. | Later |
| Self-registration | Sign-up with a shared registration password. | Later |
| Password recovery by email | Emailed random password (needs mailer). | Later |
| TOTP 2FA | Per-user Google-Authenticator-style 2FA. | Later |

## 3. Authentication

| Feature | Description | Tier |
|---|---|---|
| Local (internal DB) login | bcrypt passwords in the portal DB. | **MVP** |
| LDAP / Active Directory backend | Bind as prefix+user+suffix; reads mail/photo; LDAPS/StartTLS; bind account. | **MVP** |
| "Both" mode | Backend first, local fallback; keeps local hash in sync; auto-creates users. | **MVP** |
| Session cookie across subdomains | `organizr_token_<uuid>` JWT cookie on the parent domain + host. | **MVP** |
| Remember me | 1 day vs `rememberMeDays`. | **MVP** |
| Login lockout | Client-counted attempts + `lockout` cookie. | **MVP** |
| Global API key | 20-char key in `Token` header / `apikey` query = admin. | **MVP** |
| Form key (CSRF) | Required on some POSTs unless API key. | **MVP** (equivalent) |
| Forward-auth endpoint | `/api/v2/auth/<group>` for nginx/Traefik with identity headers. | **MVP** |
| IP blacklist | Block IPs from the whole portal. | Later |
| Bind session to UA / IP | Optional token pinning. | Later |
| Traefik redirect mode | 401 + Location to login with `?return=`. | Later |
| Plex / Jellyfin / Emby / FTP backends | Alternative password backends. | Later |
| Plex OAuth sign-in | "Sign in with Plex". | Later |
| Auth proxy (header) login | Trust a header from a whitelisted proxy. | Later |
| Local-network login bypass | Auto sign-in as a fixed user on LAN. | Later |

## 4. OIDC single sign-on (fork-extended)

| Feature | Description | Tier |
|---|---|---|
| Microsoft Entra ID provider (fork) | Tenant-based discovery, ID-token claims, Graph photo. | **MVP** |
| Group claim overage via Graph (fork) | Reads transitive group membership when the token omits groups. | **MVP** |
| Group mapping to portal groups | Global + per-provider (fork) JSON maps, name-variant matching (fork), first/highest/lowest mode, default group. | **MVP** |
| Update group on every login | Global and per-provider (fork) override. | **MVP** |
| Link existing user by username/email | Account linking. | **MVP** |
| Auto-create users | First OIDC login creates the account. | **MVP** |
| SSO-first login page (fork) | Layouts classic / sso_first / sso_only, `#local` escape. | **MVP** |
| Auto-redirect to provider | `#noredirect`/`#local` bypass. | **MVP** |
| Login page reset/register links (fork) | External self-service links. | **MVP** |
| Client-secret expiry warning (fork) | Admin warning 30 days before `...ClientSecretExpires`. | **MVP** |
| Provider connection test | Checks discovery document. | **MVP** |
| Synology SSO Server provider (fork) | OIDC sign-in against Synology SSO Server (DSM). | **MVP** |
| Authentik, Keycloak, PocketID, Zitadel providers | | Later |
| Readable OIDC error page (fork) | Explains expired/rejected secrets. | **MVP** |

## 5. SSO into downstream apps

| Feature | Description | Tier |
|---|---|---|
| Plex SSO | `mpt` cookie -> Plex Web localStorage (only for Plex-token sign-ins). | **MVP** (see open question) |
| Jellyfin SSO (password logins) | Authenticate with the user's password, hand session to Jellyfin web via cookies. | **MVP** |
| Jellyfin SSO for OIDC logins via Quick Connect (fork) | Approve Quick Connect with the API key for the matched Jellyfin user. | **MVP** |
| Jellyfin SSO across subdomains (fork) | Parent-domain `jellyfin_credentials` + Jellyfin plugin/bridge script. | **MVP** |
| One-click Jellyfin SSO plugin install (fork) | Adds repo, installs plugin, restarts Jellyfin. | **MVP** |
| Overseerr/Seerr SSO | `connect.sid` from local/Plex/Jellyfin sign-in; fallback account. | **MVP** |
| Seerr SSO for OIDC via Quick Connect (fork) | | **MVP** |
| Ombi, Tautulli, Petio, Komga SSO | Cookies for those apps. | Later |

## 6. Homepage

| Feature | Description | Tier |
|---|---|---|
| Homepage framework | Ordered, permission-gated, auto-refreshing items. | **MVP** |
| Homepage order editor | Admin reorders items. | **MVP** |
| Bookmarks item | Link collections. | **MVP** |
| Plex item | Now playing, recently added, playlists, details pop-up. | **MVP** |
| Speedtest item | Latest Speedtest-Tracker result. | **MVP** |
| UniFi item | Network health. | **MVP** |
| qBittorrent item | Torrent queue. | **MVP** |
| Artwork image proxy/cache | `/homepage/image`. | **MVP** |
| Other 35 integrations | See homepage.md. | Later |
| Custom HTML blocks (8) | Admin HTML/JS on the homepage. | Later |
| Media search | Search Plex libraries from the homepage. | Later |
| Request widgets (Ombi/Overseerr) | Browse/approve requests. | Later |
| Calendar | Combined PVR/iCal/Trakt calendar. | Later |
| Socks API pass-through | Keyed proxy to app APIs for widgets. | Later |

## 7. Plugins

| Feature | Description | Tier |
|---|---|---|
| Bookmark plugin | Tables + editor + page. | **MVP** |
| SpeedTest plugin | In-browser speed test to the portal. | **MVP** |
| Plugin list / enable flags | `GET /plugins`, `<PREFIX>-enabled`. | **MVP** |
| Chat, HealthChecks, Invites, PHP Mailer, ShuckStop | See plugins.md. | Later |
| Plugin & theme marketplace | Install third-party code. | Later (consider never) |

## 8. Administration and operations

| Feature | Description | Tier |
|---|---|---|
| Settings read/write API | `GET/PUT /api/v2/config` incl. automation use. | **MVP** |
| Settings UI for MVP features | Auth, LDAP, OIDC, SSO, homepage items, tabs, users, groups. | **MVP** |
| Connection tests | LDAP, LDAP login, Plex, UniFi (+site list), qBittorrent, OIDC. | **MVP** |
| Importer from Organizr | Reads config.php + organizr.db + uploaded images (data-model.md). | **MVP** (HomePort-specific) |
| Status / launch / ping | Health and bootstrap endpoints. | **MVP** |
| First-run wizard | Create config, DB, first admin. | Later (import first) |
| Image manager / icon picker | Upload/delete tab images, icon font catalogue. | Later |
| Logs viewer, Slack/Discord log forwarding | | Later |
| Backups (manual + cron) | Zip of DB/config. | Later |
| Cron scheduler | Auto-update, auto-backup, plugin jobs. The scheduled avatar refresh is the exception: it is **MVP** (see profile picture sync). | Later |
| Self-update (git/Docker), update source (fork) | | Later (HomePort ships its own releases) |
| Custom CA certificate upload | Trust private CAs for integrations. | Later |
| SQLite journal mode switch | WAL/DELETE. | Later |
| MySQL / PostgreSQL drivers | | Later |
| News / sponsors / easter egg | Upstream-specific content. | Later (do not reproduce) |
| Debug area, PHP error echo | | Later |
