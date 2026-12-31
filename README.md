<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/branding/homeport-logo-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/branding/homeport-logo-light.svg">
    <img alt="HomePort: Homepage Portal" src="docs/branding/homeport-logo-light.svg" width="420">
  </picture>
</h1>

<p align="center"><em>Every SHIP has a HomePort.</em></p>

<p align="center">
  <a href="https://hub.docker.com/r/joshlove007/homeport">Docker Hub</a> ·
  <a href="docs/deploy.md">Install</a> ·
  <a href="https://github.com/joshlove007/HomePort/wiki">Wiki</a> ·
  <a href="docs/import.md">Coming from Organizr</a>
</p>

HomePort puts all your web apps in one place. Every app is a tab in a sidebar or an app launcher, a homepage shows
live cards from the services you run (Plex, Jellyfin, the *arr apps, download clients, Pi-hole, Uptime Kuma, weather,
calendars and more), and one sign-in covers it all: local accounts with two-factor sign-in, Active Directory or LDAP,
Microsoft Entra ID, Synology or any OpenID Connect provider. It can also guard the apps themselves, as a forward-auth
endpoint for your reverse proxy or as a built-in gate that proxies them, so an app with no login of its own is only
reachable by the people you choose. It suits a home server, a family, a small business or a team. HomePort is written
from scratch in C# on .NET 11, runs as one small container with a SQLite database, and can take over an existing
[Organizr](#not-affiliated-with-organizr) install, users and passwords included.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/portal-sidebar-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/portal-sidebar-light.png">
    <img alt="The HomePort portal: apps grouped by category in the sidebar, and the homepage with weather, speed test, Pi-hole, qBittorrent and bookmark cards" src="docs/screenshots/portal-sidebar-light.png" width="900">
  </picture>
</p>

> **Status:** pre-release. Everything below works and is tested, but there is no tagged release yet; the image is
> built from `main`. Coming from Organizr, run HomePort next to it first: [moving from Organizr](docs/cutover.md)
> walks through a careful switch with a way back.

## What it does

**Portal**
- Your apps as tabs, grouped in collapsible categories, in a sidebar or a 9-dot app launcher (each person can pick).
  App logos come from the [dashboard-icons](https://github.com/homarr-labs/dashboard-icons) set, or upload your own.
- Tabs open inside HomePort or in a new window. Apps opened inside stay loaded when you switch away, and HomePort
  tells you when an app refuses to be shown in a frame instead of leaving a blank page.
- Who sees each tab is decided by group, from Admin down to Guest, with your own groups in between.
- **Ctrl K** finds any tab, admin page or setting.
- Light and dark mode, works on phones, and installs as an app (PWA).
- Announcements: banners for everyone or chosen groups, optionally on the sign-in page too.

**Homepage**
- Cards that refresh on their own: Plex, Jellyfin, Emby, Tautulli, JellyStat, Sonarr, Radarr, Lidarr, Seerr and Ombi
  requests, qBittorrent, Transmission, Deluge, SABnzbd, NZBGet and more, Pi-hole, AdGuard Home, Uptime Kuma, SHIP, UniFi,
  Netdata, Speedtest, Weather & Air, Home Assistant, Immich, Nextcloud, Vaultwarden, RSS feeds, a calendar with iCal
  feeds, bookmarks and custom HTML. See the [full list](https://github.com/joshlove007/HomePort/wiki/Homepage-widgets).
- Data is fetched by the server, so API keys never reach the browser, and each card has its own group.

**Sign-in and single sign-on**
- Local accounts with two-factor sign-in (TOTP) and recovery codes, lockouts and rate limits.
- Active Directory, OpenLDAP or FreeIPA over LDAPS or StartTLS, as the only way in or before local accounts.
- OpenID Connect: Microsoft Entra ID (with a certificate instead of a client secret), Synology SSO Server, Authentik,
  Keycloak, Pocket ID, Zitadel, Google or any other provider. Directory and identity-provider groups can set the
  HomePort group.
- Signs people in to Jellyfin and Seerr when they sign in to HomePort, and to Plex Web where Plex allows it
  ([how](docs/sso.md)).
- Optional password reset by email, self-registration and invite codes.

**Access and the gate**
- Forward auth for nginx, Traefik and Caddy: the proxy asks HomePort whether this person may open the app
  ([docs/forward-auth.md](docs/forward-auth.md)).
- A built-in gate that proxies the apps itself, for proxies that can't call an auth endpoint (Synology DSM): per app
  everyone signs in, no sign-in at home, only from home, or per-path rules, with a plain-language summary of who gets
  in ([docs/gate.md](docs/gate.md)).

**Admin and security**
- Admin pages for users, groups, tabs, the homepage, sign-in, single sign-on, the gate, email and plugins, with an
  overview of what's left to set up.
- No plaintext secrets: API keys and passwords are encrypted at rest and write-only in the UI and API. Single sign-on
  client secrets, the email password, the Jellyfin and Seerr API keys, the Seerr fallback password and the SHIP card's
  metrics token can also come from Docker secret files (see [deploy.md](docs/deploy.md#6-secrets)).
- Audit log, security alerts by email, webhook or ntfy (new admins, attacks on sign-in, protection turned off),
  scoped API tokens that expire, and backups with encrypted exports and restore.
- Plugins: Bookmarks, Speed test, Invites, Chat, Health checks and ShuckStop.

**Organizr compatibility**
- Imports an Organizr install: users and their passwords, groups, tabs, categories, bookmarks, homepage cards,
  sign-in and single sign-on settings and their secrets, with a dry run first ([docs/import.md](docs/import.md)).
- Answers Organizr's API (`/api/v2/...`) for the routes scripts and plugins use, its forward-auth check and the
  Jellyfin SSO plugin's cookie, so the proxy rules, scripts and plugins around it keep working.

## Screenshots

<table>
  <tr>
    <td align="center"><a href="docs/screenshots/homepage-widgets-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/homepage-widgets-dark.png"><img src="docs/screenshots/homepage-widgets-light.png" width="280" alt="Homepage calendar and Uptime Kuma cards"></picture></a><br>Homepage cards</td>
    <td align="center"><a href="docs/screenshots/portal-launcher-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/portal-launcher-dark.png"><img src="docs/screenshots/portal-launcher-light.png" width="280" alt="The app launcher"></picture></a><br>App launcher</td>
    <td align="center"><a href="docs/screenshots/command-palette-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/command-palette-dark.png"><img src="docs/screenshots/command-palette-light.png" width="280" alt="The Ctrl K search"></picture></a><br>Ctrl K</td>
  </tr>
  <tr>
    <td align="center"><a href="docs/screenshots/signin-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/signin-dark.png"><img src="docs/screenshots/signin-light.png" width="280" alt="The sign-in page with a Sign in with Microsoft button"></picture></a><br>Sign-in</td>
    <td align="center"><a href="docs/screenshots/admin-overview-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-overview-dark.png"><img src="docs/screenshots/admin-overview-light.png" width="280" alt="Admin overview"></picture></a><br>Admin overview</td>
    <td align="center"><a href="docs/screenshots/admin-tabs-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-tabs-dark.png"><img src="docs/screenshots/admin-tabs-light.png" width="280" alt="Tabs admin page"></picture></a><br>Tabs</td>
  </tr>
  <tr>
    <td align="center"><a href="docs/screenshots/admin-users-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-users-dark.png"><img src="docs/screenshots/admin-users-light.png" width="280" alt="Users admin page"></picture></a><br>Users</td>
    <td align="center"><a href="docs/screenshots/admin-signin-sso-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-signin-sso-dark.png"><img src="docs/screenshots/admin-signin-sso-light.png" width="280" alt="Single sign-on providers"></picture></a><br>Single sign-on</td>
    <td align="center"><a href="docs/screenshots/admin-gate-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-gate-dark.png"><img src="docs/screenshots/admin-gate-light.png" width="280" alt="Built-in gate with an app's who-gets-in summary"></picture></a><br>Built-in gate</td>
  </tr>
  <tr>
    <td align="center"><a href="docs/screenshots/admin-security-alerts-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-security-alerts-dark.png"><img src="docs/screenshots/admin-security-alerts-light.png" width="280" alt="Security alerts"></picture></a><br>Security alerts</td>
    <td align="center"><a href="docs/screenshots/admin-backup-restore-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-backup-restore-dark.png"><img src="docs/screenshots/admin-backup-restore-light.png" width="280" alt="Backup and restore"></picture></a><br>Backup &amp; restore</td>
    <td align="center"><a href="docs/screenshots/admin-plugins-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-plugins-dark.png"><img src="docs/screenshots/admin-plugins-light.png" width="280" alt="Plugins"></picture></a><br>Plugins</td>
  </tr>
  <tr>
    <td align="center"><a href="docs/screenshots/admin-import-organizr-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-import-organizr-dark.png"><img src="docs/screenshots/admin-import-organizr-light.png" width="280" alt="Organizr import dry run report"></picture></a><br>Import from Organizr</td>
    <td align="center"><a href="docs/screenshots/admin-api-tokens-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-api-tokens-dark.png"><img src="docs/screenshots/admin-api-tokens-light.png" width="280" alt="API tokens"></picture></a><br>API tokens</td>
    <td align="center"><a href="docs/screenshots/admin-announcements-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/admin-announcements-dark.png"><img src="docs/screenshots/admin-announcements-light.png" width="280" alt="Announcements"></picture></a><br>Announcements</td>
  </tr>
  <tr>
    <td align="center"><a href="docs/screenshots/phone-homepage-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/phone-homepage-dark.png"><img src="docs/screenshots/phone-homepage-light.png" width="150" alt="Homepage on a phone"></picture></a><br>On a phone</td>
    <td align="center"><a href="docs/screenshots/phone-launcher-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/phone-launcher-dark.png"><img src="docs/screenshots/phone-launcher-light.png" width="150" alt="App launcher on a phone"></picture></a><br>Launcher on a phone</td>
    <td align="center"><a href="docs/screenshots/phone-signin-light.png"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/phone-signin-dark.png"><img src="docs/screenshots/phone-signin-light.png" width="150" alt="Sign-in on a phone"></picture></a><br>Sign-in on a phone</td>
  </tr>
</table>

The screenshots come from a throwaway install filled with made-up people and apps.

## Quick start with Docker

The image is [`joshlove007/homeport`](https://hub.docker.com/r/joshlove007/homeport) (amd64 and arm64). It listens on
port 8080, runs as uid 1654 and keeps everything in `/config`. A minimal `docker-compose.yml`, trimmed from
[deploy/compose.synology.yml](deploy/compose.synology.yml):

```yaml
services:
  homeport:
    image: joshlove007/homeport:latest
    container_name: homeport
    restart: unless-stopped
    user: "1654:1654"
    environment:
      HomePort__DataPath: /config
      HomePort__PublicUrl: https://homepage.example.com   # the address people use
      # The network your reverse proxy connects from, so its X-Forwarded-* headers are trusted.
      HomePort__TrustedProxyNetworks__0: 172.16.0.0/12
    volumes:
      - ./config:/config
    ports:
      - "127.0.0.1:8090:8080"   # put your reverse proxy in front of this
    read_only: true
    tmpfs:
      - /tmp:size=64m,mode=1777
    cap_drop: [ALL]
    security_opt: [no-new-privileges:true]
```

```bash
mkdir config && sudo chown 1654:1654 config && sudo chmod 700 config
docker compose up -d
docker exec -it homeport dotnet HomePort.Web.dll admin create-admin alice --email alice@example.com
```

`create-admin` asks for the password (it never goes on the command line). Then sign in at
`https://homepage.example.com/signin?local=1`, turn on two-factor sign-in under your account, and add your apps on
*Admin > Portal > Tabs*. No secrets go in the compose file or environment: API keys and passwords are entered in the admin pages
and stored encrypted.

The full walk-through, with a Synology NAS behind DSM's reverse proxy, trusted proxies, single sign-on redirect URIs,
backups and upgrades, is [docs/deploy.md](docs/deploy.md). [docs/admin-cli.md](docs/admin-cli.md) covers the `admin`
command for getting in when the web pages can't help.

## Coming from Organizr

HomePort reads a copy of Organizr's `organizr.db` and `config.php` (the PHP file is parsed as data, never run), shows a
dry-run report of what it would create and what it can't map, and imports only when you confirm. People keep their
passwords: Organizr's hashes are checked at the next sign-in and replaced with HomePort's own.

- [docs/import.md](docs/import.md): what is imported and how, in the browser or on the command line.
- [docs/cutover.md](docs/cutover.md): the runbook for switching a live install, side by side first, with checks and a
  rollback.

## Documentation

| Topic | Page |
| --- | --- |
| Install on Docker or a Synology NAS, reverse proxy, backups, upgrades | [deploy.md](docs/deploy.md) |
| The `admin` command: first Admin, lost passwords and two-factor, directory CA | [admin-cli.md](docs/admin-cli.md) |
| Importing from Organizr | [import.md](docs/import.md) |
| Moving a live Organizr install to HomePort | [cutover.md](docs/cutover.md) |
| Forward auth for nginx, Traefik and Caddy | [forward-auth.md](docs/forward-auth.md) |
| The built-in gate | [gate.md](docs/gate.md) |
| Single sign-on into Plex, Jellyfin and Seerr | [sso.md](docs/sso.md) |
| Email, password reset and self-registration | [email-and-self-service.md](docs/email-and-self-service.md) |
| Invites, Chat, Health checks and ShuckStop plugins | [plugins.md](docs/plugins.md) |
| API tokens for scripts | [api-tokens.md](docs/api-tokens.md) |
| Logbook events: the contract apps use to send signed events to HomePort (1.0 draft, not built yet) | [logbook-events.md](docs/logbook-events.md) |
| Backup and restore | [backup.md](docs/backup.md) |
| Developing HomePort: settings, layout, conventions | [development.md](docs/development.md) |
| Design decisions | [design.md](docs/design.md) |
| Parity tests against Organizr | [parity.md](docs/parity.md) |
| Behavior specification | [docs/spec](docs/spec) |

The [wiki](https://github.com/joshlove007/HomePort/wiki) has friendlier guides: installation, configuration,
sign-in and SSO, the gate, homepage widgets, security, migrating from Organizr and a FAQ.

HomePort is a sibling of [SHIP](https://github.com/joshlove007/SHIP) (Self-Hosted Identity Portal), which handles
self-service passwords for Active Directory. They're separate apps and each works fine alone. Run both and they can
share the same Active Directory and Entra tenant, and HomePort's "Forgot password?" link can send people to SHIP; see
[Using HomePort with SHIP](https://github.com/joshlove007/HomePort/wiki/Using-HomePort-with-SHIP).

## Building

Requires the .NET 11 SDK. The look HomePort shares with its sibling apps comes from
[OwnWaters](https://github.com/joshlove007/OwnWaters) as a git submodule, so clone with it (in a clone you already have,
run `git submodule update --init`):

```bash
git clone --recurse-submodules https://github.com/joshlove007/HomePort.git
cd HomePort
dotnet build HomePort.slnx
dotnet test --solution HomePort.slnx
dotnet run --project src/HomePort.Web
```

See [docs/development.md](docs/development.md) for settings, project layout and the conventions features follow. The
Docker image is built from [docker/Dockerfile](docker/Dockerfile) and published to Docker Hub from the `main` branch.

## Not affiliated with Organizr

HomePort is an independent project. It is not affiliated with, endorsed by or derived from the source code of
[Organizr](https://github.com/causefx/Organizr). It is a separate implementation written from a behavior
specification (see [docs/spec](docs/spec) and [CONTRIBUTING.md](CONTRIBUTING.md)). "Organizr" is used only to describe
compatibility. No Organizr code, artwork or logos are used.

## License

[Apache-2.0](LICENSE). Copyright (c) Josh Lovelace. App logos shown in the portal come from
[dashboard-icons](https://github.com/homarr-labs/dashboard-icons) and remain trademarks of their owners.
