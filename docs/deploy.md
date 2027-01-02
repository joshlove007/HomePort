# Running HomePort on a Synology NAS

How to run HomePort on a Synology NAS (DSM 7, Container Manager or `docker compose` over SSH) behind DSM's own
reverse proxy, next to an existing Organizr until you switch over. Everything here uses two files from this repo:

- [`deploy/compose.synology.yml`](../deploy/compose.synology.yml): the container.
- [`deploy/.env.example`](../deploy/.env.example): the values you change. Placeholders only.

The examples use `homepage.example.com` for the portal and `homeport-test.example.com` for the side-by-side test.
Use your own names.

**Replace `/path/to/homeport` everywhere** with the full path of a folder on one of the NAS's storage volumes, for
example inside the `docker` shared folder that Container Manager makes. Run as written, the commands would put HomePort's data on DSM's small system partition,
which DSM updates can wipe.

## What the container is

- Image: `joshlove007/homeport`, built from `main` for amd64 and arm64. Tags: `latest` and `sha-<commit>` (first
  seven characters of the commit), see [Pinning a version](#pinning-a-version).
- Runs as uid/gid **1654** (the .NET image's non-root `app` user). No shell, no package manager.
- Listens on port **8080** inside the container.
- Everything it keeps is in **`/config`**: the database, the keys that protect stored secrets, backups and uploaded
  images. HomePort writes nowhere else, so the compose file runs it with a read-only root filesystem and a small
  `/tmp` in memory for the .NET runtime.
- Health: `GET /healthz` answers `Healthy`. The image's healthcheck runs `dotnet HomePort.Web.dll --healthcheck`,
  which calls that endpoint (there is no curl in the image). Readiness and metrics are in
  [Monitoring and reminders](#12-monitoring-and-reminders).
- No secrets in environment variables. Passwords, tokens and API keys are entered in the admin pages (or imported)
  and stored encrypted, see [Secrets](#6-secrets).

## 1. Folders

Over SSH on the NAS (Control Panel > Terminal & SNMP > Enable SSH, then `ssh <admin user>@<nas>`):

```bash
sudo mkdir -p /path/to/homeport/config
sudo chown 1654:1654 /path/to/homeport/config
sudo chmod 700 /path/to/homeport/config
```

The folder must belong to uid 1654, or HomePort can't create its database and keys and stops at startup. Don't
change its permissions in File Station afterwards; DSM's ACLs can take the ownership away.

## 2. Compose file and settings

Copy the two files into the project folder under these names (`docker-compose.yml` is the name both Container
Manager and `docker compose` look for):

```text
/path/to/homeport/
├── docker-compose.yml   <- deploy/compose.synology.yml
├── .env                 <- deploy/.env.example, filled in
└── config/              <- created above
```

```bash
sudo chmod 600 /path/to/homeport/.env
```

Edit `.env`:

| Variable | Example | What it does |
| --- | --- | --- |
| `HOMEPORT_TAG` | `latest` | Image tag. For an exact build, use a digest instead, see [Pinning a version](#pinning-a-version). |
| `HOMEPORT_PUBLIC_URL` | `https://homeport-test.example.com` while testing, `https://homepage.example.com` after the switch | Becomes `HomePort__PublicUrl`: the address people use. Sign-in redirects and the single sign-on redirect URI are built from it. Must be an absolute `http(s)` URL or HomePort won't start. |
| `HOMEPORT_COOKIE_DOMAIN` | empty while testing, `.example.com` after the switch | Becomes `HomePort__CookieDomain`. Empty means cookies for HomePort's own host only. Set to the parent domain so apps on sibling subdomains (the nginx gate, Jellyfin and Seerr SSO) see the Organizr-compatible and single sign-on cookies. HomePort's own session cookie always stays on its own host. See [Cutover](#8-cutover). |
| `HOMEPORT_SUBNET` | `10.250.80.0/24` | The subnet of the `homeport` Docker network. |
| `HOMEPORT_TRUSTED_PROXY` | `10.250.80.1/32` | Required. The network's gateway, the only address whose `X-Forwarded-*` headers count: `HomePort__TrustedProxyNetworks__0`. Change it together with `HOMEPORT_SUBNET`. See [Trusted proxy network](#4-trusted-proxy-network). |
| `HOMEPORT_PORT` | `8090` | Port on `127.0.0.1` that DSM's reverse proxy forwards to. Any free port. |
| `HOMEPORT_TZ` | `Europe/London` | Becomes `TZ`: HomePort's own time zone, an IANA name. The days and times on the homepage widgets (calendars, upcoming, Live TV, JellyStat, SHIP) are in this zone, and cron schedules (profile picture refresh, health checks) run by it. The container doesn't take the NAS's zone, so leaving it empty means UTC. The admin pages (audit log, announcements, account times) use each viewer's browser zone instead. |
| `HOMEPORT_CONFIG` | `/path/to/homeport/config` | The `/config` folder on the NAS. |
| `HOMEPORT_IMPORT` | `/path/to/homeport/import` | Only for the import, see [Import from Organizr](#7-import-from-organizr). |

The compose file also sets `HomePort__DataPath=/config` (the image's default, stated so it's visible). Other bootstrap
settings HomePort reads, not needed here: `HomePort__FrameAncestors__0..n` (sites allowed to show HomePort in a
frame), `HomePort__ImageCacheMaxMegabytes` (homepage artwork cache, default 500), `HomePort__AdditionalHosts__0..n`
and `HomePort__UnknownHosts` ([unknown hosts](gate.md#unknown-hosts)) and `HomePort__GateAccessLog`
([the gate's access log](gate.md#access-log)). See [development.md](development.md#bootstrap-settings).

HomePort answers as itself only on `PublicUrl`'s host, the names in `HomePort__AdditionalHosts__0..n` and loopback;
any other name that isn't a gated app gets a plain `404`. When you switch `HOMEPORT_PUBLIC_URL` from the test name to
the real one, add the test name as `HomePort__AdditionalHosts__0` for as long as it should keep working.

If you also run SHIP, [suite/compose-with-ship.yml](suite/compose-with-ship.yml) is an example compose file with both,
explained on the wiki page
[Using HomePort with SHIP](https://github.com/joshlove007/HomePort/wiki/Using-HomePort-with-SHIP).

## 3. Start it

Over SSH:

```bash
cd /path/to/homeport
sudo docker compose pull
sudo docker compose up -d
sudo docker compose ps          # STATUS should become "healthy" within about 30 seconds
curl -fsS http://127.0.0.1:8090/healthz && echo
sudo docker logs homeport
```

Or in Container Manager: *Project > Create*, path `/path/to/homeport`, *Use existing docker-compose.yml*, then
*Next* through to *Done*. Container Manager should read `.env` from the project
folder like `docker compose` does; if the project fails with "set HOMEPORT_PUBLIC_URL in .env", use the SSH commands
instead.

What the compose file does, besides the settings above:

- `127.0.0.1:8090:8080`: the port is only reachable from the NAS itself, so everyone goes through the reverse proxy.
- `restart: unless-stopped`.
- `read_only: true` with a 64 MB `tmpfs` on `/tmp`, `cap_drop: ALL` and `no-new-privileges`. HomePort's own code only
  writes under `/config`; `/tmp` is there for the .NET runtime. Start-up, the healthcheck, the sign-in page and the
  import command were tried this way locally; the import's file uploads and the admin pages weren't. If something
  fails with a read-only file-system error, comment out `read_only` and `tmpfs`, recreate and report what the log
  said.
- Logs rotate at 10 MB, three files.

## 4. Trusted proxy network

HomePort only believes `X-Forwarded-For` and `X-Forwarded-Proto` from addresses in
`HomePort__TrustedProxyNetworks`. Without that, anyone on the LAN could claim to be any IP address or claim https.
Behind DSM's proxy the headers are what tell HomePort the visitor's real address and that the request came in over
https (so cookies are marked `Secure`). If the proxy isn't trusted, HomePort ignores the headers and sign-in works
oddly: every visitor seems to come from the same address, and cookies aren't marked secure.

HomePort takes its host name from the `Host` header, not `X-Forwarded-Host`, so the proxy must pass the browser's
`Host` on (DSM does). DSM's rules don't set `X-Forwarded-Host`; they pass on whatever the client sent, which is why
HomePort doesn't apply it, even from a trusted proxy. Only the [forward-auth endpoints](forward-auth.md) read it, to
build the return address of a sign-in link, and only for hosts HomePort protects.

DSM's reverse proxy runs on the NAS itself and connects to `127.0.0.1:8090`. Docker passes that connection into the
container from the **gateway address of the container's network**, so that address is what HomePort sees. The
compose file gives the `homeport` network a fixed subnet (`10.250.80.0/24`, gateway `10.250.80.1`), so the gateway
stays the same when the network is recreated, and trusts **only the gateway**, `10.250.80.1/32`
(`HOMEPORT_TRUSTED_PROXY`).

Why not the whole subnet: every container attached to the `homeport` network (an nginx gate, a helper you add later)
connects from an address in it. If the subnet were trusted, any of them could send its own `X-Forwarded-For:
192.168.0.50` and HomePort would believe it, so a compromised or careless container could pass as a LAN client and
skip sign-in on every `lan` app. With only the gateway trusted, those containers are ordinary clients: their headers
are ignored and they're seen by their own address. A container that really is a proxy in front of HomePort (a
reverse proxy container instead of DSM) gets its own fixed address and a `/32` of its own in
`HomePort__TrustedProxyNetworks__1`.

Upgrading from a compose file that trusted the `/24`: add `HOMEPORT_TRUSTED_PROXY=10.250.80.1/32` to `.env` (or the
gateway of your own subnet; `docker compose up` stops and says so until it's there), `docker compose up -d`, browse
HomePort once and check the log below stays empty. A forward-auth gate container on the network needs its own entry
(below). To undo, set it back to the subnet.

If `10.250.80.0/24` is used elsewhere on your network or by another Docker network, `docker compose up` stops with
"Pool overlaps with other one on this address space". Pick another private /24 and put it in `HOMEPORT_SUBNET`, and
put its gateway (the subnet's `.1`, as a `/32`) in `HOMEPORT_TRUSTED_PROXY`. The compose file refuses to start without
`HOMEPORT_TRUSTED_PROXY`, so a changed subnet can't leave HomePort trusting the wrong address.

To check which address HomePort actually sees: if forwarded headers arrive from an address it doesn't trust, it logs
one warning (once per start):

```text
Ignored X-Forwarded-* headers from ::ffff:10.250.80.1, which isn't a trusted proxy. ...
```

(`::ffff:` is just how an IPv4 address looks on the container's dual-stack socket; the address is `10.250.80.1`.)

```bash
sudo docker logs homeport 2>&1 | grep "Ignored X-Forwarded"
sudo docker network inspect homeport --format '{{range .IPAM.Config}}{{.Subnet}} gateway {{.Gateway}}{{end}}'
```

No such line after browsing through the proxy means it's set up right. If there is one, trust that address (as a
single address it's `<address>/32`, for example in `HomePort__TrustedProxyNetworks__1`) or fix the subnet.

## Address and network

*Admin > Portal > Portal settings > Address and network* changes these without editing the compose file or restarting:

| Setting | Compose value |
| --- | --- |
| Public address | `HomePort__PublicUrl` |
| Trusted proxies | `HomePort__TrustedProxyNetworks__0..n` |
| Sites that may show HomePort in a frame | `HomePort__FrameAncestors__0..n` |
| Cookie domain | `HomePort__CookieDomain` |
| Additional names | `HomePort__AdditionalHosts__0..n` |

Each setting shows whether its value comes from Compose or was set on the page. The Compose value counts until an Admin
sets one on the page, and *Use the Compose value* goes back to it. `HomePort__UnknownHosts` stays in Compose; the page shows it.

**A change is tried for two minutes.** It works at once, and HomePort goes back to the old values by itself unless an
Admin presses *Keep the new settings*. When the public address changes, that has to happen at the new address: open it,
sign in there and confirm. HomePort also checks that the confirming request came over https (if the address is https) and
through a proxy it trusts. The old address keeps answering while the change waits, so *Undo now* works there too. If
there was no public address before, every name does. A restart doesn't stop the clock. Once a page is asked for at the new address and arrives as it should, there are five
minutes in all, once, so there's time for a two-factor sign-in.

**Moving between http and https** gives each address its own sign-in while the change waits: refreshing, signing out and
signing in at the old address keep working. Once you keep the change, only the new address's sign-in counts, so everyone
signs in once more, and a sign-in cookie sent over http before opens nothing over https. If you keep the old name for
your home network, people can go on signing in there over http, for the apps there; that sign-in doesn't open the https
address either. Apps that rely on the Organizr or
single sign-on cookies keep the old address's until then; people who already signed in at the new address may have to do
that again for Plex, Jellyfin or Seerr. Browsers don't let an http page replace a cookie set over https, so after moving
back to http, clear HomePort's cookies in a browser whose apps ask to sign in again.

- Set up the new address in DNS and your reverse proxy first.
- Moving the address and changing the proxy at the same time is one change: fill in both, then try them.
- The page lists what else needs a look, such as the redirect addresses at your single sign-on provider and docked apps
  to dock again.
- A trusted proxy is believed about who is connecting. HomePort refuses networks that cover far more than a proxy, and
  asks before it takes any other network than a single address.
- A script or an agent can ask for a change through the [admin API](admin-api.md#address-and-network). Only an Admin keeps it,
  here, after confirming it's them, and while a script's change is being tried you can undo it or save your own instead.
- Only Admins can change these, after confirming it's them. Every step is in the audit log, and a change raises a
  security alert.

**Locked out anyway?** On the host, go back to the Compose values (a running HomePort notices within seconds):

```bash
docker exec homeport dotnet HomePort.Web.dll admin reset-address
```

If the container doesn't stay up, run it in a new one, from the folder with the compose file:

```bash
docker compose run --rm homeport admin reset-address
```

Restoring a backup never brings along its address settings: this install keeps its own. The rehearsal, and the Backups page
after the restore, say which ones the archive had.

## 5. DSM reverse proxy

Control Panel > Login Portal > Advanced > **Reverse Proxy** > *Create*:

| Field | Value |
| --- | --- |
| Name | `homeport` |
| Source: protocol / hostname / port | `HTTPS` / `homeport-test.example.com` (later `homepage.example.com`) / `443` |
| Destination: protocol / hostname / port | `HTTP` / `localhost` / `8090` |

On the **Custom Header** tab: *Create > WebSocket*. This adds the `Upgrade` and `Connection` headers. The admin pages
are interactive and keep a WebSocket open; without these headers they load but never respond (or keep showing a
"reconnecting" message). The everyday pages (sign-in, tabs, homepage) don't need it.

DSM already passes the original `Host` and sends `X-Forwarded-For` and `X-Forwarded-Proto`; nothing to add for those.
Keep the `Host` as it is: HomePort goes by it (see [Trusted proxy network](#4-trusted-proxy-network)).

Big headers: a browser signed in to several apps on one parent domain sends a large `Cookie` header. DSM's nginx
accepts request lines and header lines up to 32 KB each (`large_client_header_buffers 8 32k`), and HomePort matches
it: request lines up to 32 KB and 64 KB of headers in all (Kestrel's defaults are 8 KB and 32 KB). Past that a request
gets `431 Request Header Fields Too Large`; that is a browser with too many cookies, so clear the old ones (or narrow
`HomePort__CookieDomain`).

Certificate: Control Panel > Security > Certificate > *Settings*, and pick a certificate that covers the host name
for the new reverse proxy entry (a wildcard `*.example.com` certificate covers both names).

Check from a browser: `https://homeport-test.example.com/healthz` says `Healthy`, the sign-in page loads, and
`docker logs homeport` has no "Ignored X-Forwarded" warning.

HomePort can also answer on HTTPS without DSM's proxy, off by default: [HomePort's own HTTPS](https.md).

## 6. Secrets

- **Never in the compose file or `.env`.** HomePort has no secret environment variables (and no `*_FILE` variables).
- Secrets entered in the admin pages or imported from Organizr are stored in the database, encrypted with ASP.NET
  Core Data Protection, whose keys are in `/config/keys` (mode 700). Both are sensitive on their own:
  - the **database** holds password hashes, two-factor and sign-in records and everyone's user data, even though the
    stored secrets in it are encrypted;
  - **`/config/keys`** holds the Data Protection keys and the Entra certificate's private key (encrypted with those
    keys), which is enough to recover the Entra credential and to forge sign-in cookies.

  Protect each of them like a password store, and back them up together (secrets can't be read without the keys),
  see [Backups](#10-backups).
- Secret fields are write-only: the pages show `***Secure***` when a value is stored, and you can replace it but
  never read it back.
- **Docker secret files.** The single sign-on provider page (*Admin > Single sign-on > provider*) can take
  `file:/run/secrets/<name>` instead of a client secret; HomePort then reads the file each time and stores nothing.
  To use it, uncomment the `secrets:` blocks in the compose file, put the secret in
  `/path/to/homeport/secrets/<name>`, `sudo chown 1654:1654` and `sudo chmod 400` it. The email page's SMTP
  password (*Admin > System > Email*, see [email-and-self-service.md](email-and-self-service.md)) takes one too, and
  so do the Jellyfin and Seerr API keys and the Seerr fallback password (*Admin > App sign-on*) and the SHIP card's
  metrics token (*Admin > Homepage > SHIP*). Other settings don't take file references yet.

  HomePort only reads such files in `/run/secrets`, up to 64 KB each. If yours are mounted somewhere else, name that
  folder with `HomePort__SecretFileFolder` (one folder, in the compose file; it isn't in the UI). A whole disk (`/`), the data folder, a folder in it and a folder that contains
  it are ignored: HomePort says so in the log and on those pages, and keeps to `/run/secrets`. Links are followed as
  long as they stay in the folder, so Kubernetes secrets work. Paths with `..`, network and device paths and anything in
  HomePort's data folder are never read. A setting that names another file stays as it
  is but counts as a missing file: its page and the log say which folder is allowed.

  Like a stored secret, a file's secret only goes to the address it was set for. To change the address (or weaken the
  certificate check), clear the file reference and save, then set it again. The audit log names the new address and the
  file, never what's in it.
- **Entra without a client secret.** The Entra provider page can make a certificate instead (kept in `/config/keys`,
  valid two years); upload the public `.cer` to the app registration under *Certificates & secrets*. Then there's no
  client secret to store at all.
- **Public clients.** A provider whose client is registered as public (PKCE only, no secret) is set to *Nothing: a
  public client* under *HomePort proves itself with*. HomePort then never sends a client secret to it. A provider set
  to *A client secret* is treated as a confidential client: while its secret (stored or in its file) can't be read,
  its links don't count as a way in when someone removes another sign-in method. Until an Admin chooses (an imported
  provider, say), HomePort sends the secret if there is one and nothing otherwise; for that check such a provider counts
  like one with a client secret, because without one only the provider knows whether the client is registered as
  public. Choose *Nothing: a public client* to make its links count without a secret.

## 7. Import from Organizr

A fresh HomePort has no accounts. Coming from Organizr, the way in is the import: it brings over Organizr's users
(with their passwords), groups, tabs, categories, homepage and sign-in settings, and it refuses to finish if that would
leave no Admin who can sign in. The import page in the UI needs an Admin, so the first import runs from the command
line. Afterwards the [admin command](#first-admin-sign-in) makes sure an imported Admin can actually sign in. The
details of what's imported, and the report, are in [import.md](import.md). With nothing to import, create the first
Admin with the admin command instead ([A fresh install](#a-fresh-install-without-organizr)) and skip this section.

**Never point it at the live files.** Work from copies:

1. Stop Organizr for a minute so its database is quiet, copy the files, start it again. HomePort needs:
   - `organizr.db` (Organizr's SQLite database; if an `organizr.db-wal` file sits next to it, copy that too),
   - `config.php` (from Organizr's `data/config/` folder),
   - optionally your uploaded tab images (`data/userTabs/`) and synced avatars (`plugins/images/userAvatars/`).

   Keep Organizr's folder layout so the importer finds the images:

   ```text
   /path/to/homeport/import/
   ├── organizr.db
   ├── data/config/config.php
   ├── data/userTabs/...
   └── plugins/images/userAvatars/...
   ```

   ```bash
   sudo chown -R 1654:1654 /path/to/homeport/import
   sudo chmod -R u+rwX,go-rwx /path/to/homeport/import
   ```

   `config.php` holds secrets: keep the folder owner-only and delete it when you're done.

2. Uncomment the `/import` line under `volumes:` in `docker-compose.yml` and recreate: `sudo docker compose up -d`.
   The mount is read-write on purpose: if Organizr's database is in SQLite's WAL mode, SQLite has to create
   `organizr.db-shm` next to it even to read it, which fails on a read-only mount. That's safe because the folder
   holds only your copies (owned by 1654, owner-only): what's imported is the copy, never Organizr's live file. Never
   mount Organizr's own folder here. (The importer itself also works from a private snapshot of that copy.)

3. **Dry run** (writes nothing, prints the report):

   ```bash
   sudo docker exec homeport dotnet HomePort.Web.dll import \
     --db /import/organizr.db --config /import/data/config/config.php --webroot /import
   ```

   Read the warnings: users skipped, settings weaker than HomePort's defaults, secrets that didn't decrypt.

4. **Apply**:

   ```bash
   sudo docker exec homeport dotnet HomePort.Web.dll import \
     --db /import/organizr.db --config /import/data/config/config.php --webroot /import --apply
   ```

   Options: `--skip-secrets` (enter passwords and API keys again yourself) and `--include-sessions` (carry over
   Organizr's sign-ins; off by default, so everyone signs in once after the switch, which is the safer choice). If the
   dry run says people would get into groups you set up in HomePort, name each with `--let-people-join <group>` to agree.

5. Comment the `/import` line out again, `sudo docker compose up -d`, and delete `/path/to/homeport/import`.

The import can be repeated: it updates what it imported before instead of duplicating it. Run it once to test, and
once more right before the switch to pick up changes made in Organizr meanwhile. Later imports can also be done in
the browser (*Admin > System > Backup & restore*, then *Import from Organizr*).

### First admin sign-in

The admin command runs inside the container against the same data folder and keys, needs no account (having the
server is the proof) and can run while HomePort is up. Everything it does is in the audit log as `command line`. All
commands and details: [admin-cli.md](admin-cli.md).

1. See which Admin and Co-Admin accounts there are and whether each can sign in right now:

   ```bash
   sudo docker exec homeport dotnet HomePort.Web.dll admin list-admins
   ```

   Each line ends with `can sign in yes` or `no`.

2. Fix the one you'll use, depending on how it should sign in:

   ```bash
   # A HomePort password (asked twice, not echoed; never put it on the command line)
   sudo docker exec -it homeport dotnet HomePort.Web.dll admin set-password <user>

   # AD: link the account to the imported directory under its own user name
   sudo docker exec homeport dotnet HomePort.Web.dll admin link-ldap <user>

   # Entra: link the account to the user's Object ID (Entra admin center > Users > the user > Overview)
   sudo docker exec homeport dotnet HomePort.Web.dll admin link-oidc <user> entra <object id>

   # Lost authenticator app: turn two-factor sign-in off for the account
   sudo docker exec homeport dotnet HomePort.Web.dll admin reset-2fa <user>
   ```

   Admin accounts aren't linked to single sign-on automatically (unless the provider allows it, see
   [sso.md](sso.md)), so Entra needs `link-oidc` (or linking it from
   *Admin > Sign-in > Single sign-on* after signing in another way). With LDAP in `external` mode HomePort never
   checks local passwords; `set-password` reminds you.

3. Sign in on the test host in a private window. If the sign-in page sends you straight to a provider, open
   `/signin#local` for the password form. Run `list-admins` again to confirm.

### A fresh install without Organizr

The easiest way: open HomePort in a browser on your home network. With no accounts yet, it shows **Finish setting up
HomePort** instead of a sign-in form. Paste the [setup token](#ai-agents) (the card shows the
command or the file to get it from), pick a user name and password, and you're signed in as the first Admin. The card only
takes the token from this machine or a private network address, and never makes an Admin without it.

The card also asks **How will you use HomePort?**: the full portal (a homepage with your apps and widgets), or the
[front door only](#front-door-only). You can switch later on *Admin > Portal > Portal settings*.

### Front door only

Some people, often small businesses, only want HomePort in front of their apps: one sign-in, the gate's access rules,
and a home for docked apps like SHIP (people and identity) and Rigging (wiring), without a homepage. Choose **Front
door only** on the first-run card, in Rigging's install wizard (the setup call's [`portalMode`](admin-api.md#setup-token)),
or later under *How HomePort is used* on *Admin > Portal > Portal settings* (Admins only). Then:

- After signing in, people land on a page with their docked apps and the apps behind the gate as large tiles, plus
  their Account. Co-Admins and Admins also see the front door's status: how many apps are behind the gate, how people
  sign in, and links to the gate and the docking page. An app without a tab shows once **Show on the start page** is on
  for it on *Admin > Gate* ([more](gate.md#on-the-start-page)).
- The homepage, its widgets, announcements, categories and every other tab are hidden from the menu, Ctrl K search,
  the app launcher and the HomePort bar on gated apps. The launcher lists the docked apps and gated apps only.
- The admin menu leaves out Homepage and Announcements (with the widget settings pages). They still open by address.
- The Organizr-compatible homepage routes still answer, as if every widget were switched off
  (`409 "<item> module is not enabled"`), so an API client sees an empty homepage.
- Sign-in, the gate, forward auth, Dock and the admin API work exactly as in the full portal.

Nothing is deleted. Switch back to **Full portal** and the homepage, widgets, tabs, categories and announcements are
all as you left them.

Or create the first Admin on the server with `create-admin` (a local account in the Admin group; the password
is asked twice and not echoed, never put it on the command line):

```bash
sudo docker exec -it homeport dotnet HomePort.Web.dll admin create-admin <user> --email <email>
```

It prints the next steps: sign in at `/signin?local=1` (the password form, even when single sign-on redirects
automatically), turn on two-factor sign-in at `/account/security`, then set up the directory or single sign-on. An
Organizr import later leaves this account as it is. Details: [admin-cli.md](admin-cli.md#a-fresh-install).

### AI agents

To have an AI agent (Claude Code, Copilot, ...) do the setup for you, give it the **setup token**. On a fresh install
with no Admin, HomePort prints one in the container log and writes it to `/config/setup-token` (mode 600):

```bash
sudo docker logs homeport 2>&1 | grep 'Setup token'
```

It's `hps_` and 43 more characters, works for 60 minutes, and only once: the agent calls
`POST /api/admin/v1/setup` with it to create your Admin account and, if asked, an agent token for itself. Put your
password in a Docker secret (`passwordFile: /run/secrets/...`) so it never passes through the agent. Only calls from
this machine or the local network are accepted, and as soon as any Admin exists the token is dead. A restart while there's
still no Admin makes a new one. The setup call carries the token and its answer the agent's new token, so let the agent
use HTTPS through your reverse proxy, or run it on the NAS itself against `http://localhost:8080`. Then tell the agent
something like: "HomePort is at https://homeport.example.com; the setup token is in the log. Set it up with docs/admin-api.md, make me the Admin from /run/secrets/homeport_admin_pw, and keep
the agent token in ~/.homeport/token."

Already set up? Make a token on *Admin > API tokens > For an AI agent*, or on the server with
`docker exec homeport dotnet HomePort.Web.dll admin create-token --for <you> --agent "<what runs it>"`. Details, scopes
and what an agent can never do: [admin-api.md](admin-api.md). `HomePort__Setup__Enabled=false` turns the setup token off.

## 8. Cutover

Run HomePort next to Organizr on its own host name, check it, then move the portal's host name over. Organizr keeps
running untouched until then, and going back is one switch. The full runbook, with backups, how to read the import
report, the checks, moving to the built-in gate later, rollback and a checklist, is [cutover.md](cutover.md); the
steps below are the short version.

1. **Side by side.** HomePort on `homeport-test.example.com` (steps 1 to 5), with `HOMEPORT_PUBLIC_URL` set to that
   name and **`HOMEPORT_COOKIE_DOMAIN` empty**. After an import, HomePort writes its Organizr-compatible session cookie
   under the same name Organizr uses; with a shared cookie domain the test instance would overwrite Organizr's
   cookie for every app under the domain. Host-only cookies keep the two apart. (This also means the gate and the
   Jellyfin/Seerr SSO cookies can only be tested after the switch.)
2. **Import** (step 7) and look through the result: tabs, categories, groups, homepage widgets. Then make sure an
   Admin can sign in ([First admin sign-in](#first-admin-sign-in)).
3. **Test sign-in** on the test host:
   - a local account and an AD account (user name and password),
   - Entra (and Synology, if used): add the test host's redirect URI to the app registration first, see
     [Single sign-on redirect URIs](#9-single-sign-on-redirect-uris),
   - an Admin account can open the admin pages (this also proves the WebSocket header works).

   If AD sign-in uses LDAPS or StartTLS with a certificate from your own CA, HomePort has to trust that CA, and the
   server name in the LDAP settings must match the certificate (not an IP address); on Linux the "don't check the
   certificate" switch has no effect. Put the CA in place **before the first sign-in**: as PEM (certificates only) at
   `/path/to/homeport/config/certs/ldap-ca.pem`, the folder and file owned by `1654:1654` (folder 700, file 600),
   the same file *Upload CA certificate* on `/admin/signin` writes. HomePort picks it up at the next directory
   connection. With LDAP in `external` mode this is required when no Admin has working single sign-on: that mode never
   checks local passwords, so neither `set-password` nor `/signin?local=1` gets an Admin in to reach the upload page.
   If Organizr's server field is an IP address, put the server's name in your copy of `config.php`
   (`authBackendHost`) before importing. Details: [cutover.md](cutover.md#directory-over-ldaps-or-starttls-trust-its-ca-before-the-first-sign-in),
   [import.md](import.md#ldap). If AD sign-in still fails with a TLS or certificate error here, stop and sort that out
   before switching.
4. **Final re-import** right before the switch (step 7 again) if Organizr changed meanwhile. A re-import overwrites
   what the admin command fixed for imported accounts: their password hash goes back to Organizr's and their imported
   two-factor secret comes back. So after it, **repeat the [first admin sign-in](#first-admin-sign-in) steps**
   (`list-admins`, then `set-password`, `reset-2fa` and so on as needed) and sign in again in a fresh private window
   before going on.
5. **Gate check (if you use `organizr-gate`).** Once HomePort has the shared cookie domain, it writes its own
   `organizr_token_<uuid>` cookie over Organizr's, and a gate still asking Organizr would turn everyone away. So the
   gate has to move to HomePort in the same step as the switch, and HomePort has to answer the gate's route first.
   From the NAS:

   ```bash
   curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:8090/api/v2/auth/0
   ```

   It must print `401`. A `404` means this build doesn't have forward-auth yet: **don't switch at all** while the
   gate is in use, and leave `HOMEPORT_COOKIE_DOMAIN` empty. If it prints `401`, prepare the gate now (this changes
   nothing yet): attach it to HomePort's network, `sudo docker network connect homeport organizr-gate` (or, in the
   gate's compose file, add the network `homeport` with `external: true`). The gate can't reach `127.0.0.1:8090` from
   inside its own container; on that network HomePort is `http://homeport:8080`. Give it a fixed address on the network
   (`docker network connect --ip 10.250.80.10 homeport organizr-gate`, or `ipv4_address` in its compose file) and trust
   that one address too: `HomePort__TrustedProxyNetworks__1: 10.250.80.10/32` in HomePort's compose file. A gate with host networking
   (`docker inspect organizr-gate --format '{{.HostConfig.NetworkMode}}'` prints `host`; it reaches Organizr at
   `127.0.0.1:<port>`) can't join a network: it reaches HomePort at `http://127.0.0.1:8090` instead, and HomePort sees
   it from the trusted network's gateway, which needs nothing more.
6. **Switch**, in this order and in one go. From here on, stop using the test host name.
   1. In DSM's reverse proxy, open the existing `homepage.example.com` rule (the one pointing at Organizr) and
      **write down its current destination protocol, hostname and port**; the rollback needs them.
   2. In `.env` set `HOMEPORT_PUBLIC_URL=https://homepage.example.com` and
      `HOMEPORT_COOKIE_DOMAIN=.example.com`, then `sudo docker compose up -d`.
   3. **Gate:** point the address its `auth_request` location proxies to at `http://homeport:8080` (or
      `http://127.0.0.1:8090` for a gate with host networking). Keep the path
      (`/api/v2/auth/<group>`) and the forwarded `Cookie` header as they are, and restart the gate. HomePort answers
      that route the way Organizr did and reads the same `organizr_token_<uuid>` cookie. The gate's address is trusted
      (its own `/32`, or the gateway for host networking), so HomePort uses the client address the gate sends in
      `X-Forwarded-For` (which the IP allow-list forms of the route depend on).
   4. **DSM rule:** set the destination to `HTTP` / `localhost` / `8090`. HomePort's port is published on
      `127.0.0.1` only, so the NAS's LAN address or another host name won't reach it. Make sure the rule has the
      WebSocket custom header. Keep the test rule until the switch has succeeded; the rollback uses it.
   5. Everyone signs in once (unless sessions were imported). Gated apps send people to the portal to do that.
7. **Afterwards**, once the switch has succeeded: remove the test host's redirect URI from the Entra app registration
   and the test reverse proxy rule; keep Organizr stopped but in place for a while.

**Rollback:** if Organizr was stopped (step 7), start it first and check it answers on its original address. Then set
the `homepage.example.com` rule's destination back to the protocol, hostname and port you wrote down (all three, not
just the port), and the gate's upstream back to Organizr, then restart the gate. If HomePort
keeps running for another try on the test host, put both settings in `.env` back together, then
`sudo docker compose up -d`:

```text
HOMEPORT_PUBLIC_URL=https://homeport-test.example.com
HOMEPORT_COOKIE_DOMAIN=
```

The empty cookie domain stops HomePort writing over Organizr's cookie, and the public URL matters because single
sign-on builds its redirect URI from it: left on the production name, Entra sign-in on the test host would send
people back to Organizr. That's also why the test host's redirect URI stays registered in Entra (and the test
reverse proxy rule stays in place) until the switch has succeeded. Nothing was changed in Organizr. People sign in
to Organizr again (HomePort wrote over its cookie). HomePort's data stays in `/config` for the next attempt.

## 9. Single sign-on redirect URIs

The redirect URI to register at the identity provider is

```text
<HomePort__PublicUrl>/api/v2/oidc/<provider>/callback
```

so for Entra after the switch it stays `https://homepage.example.com/api/v2/oidc/entra/callback`, the same path
Organizr used. For Synology it's `.../api/v2/oidc/synology/callback`. HomePort's provider page shows the exact value
(*Admin > Single sign-on > provider*, "Redirect URI to register at the provider").

For the side-by-side test, add `https://homeport-test.example.com/api/v2/oidc/entra/callback` as a second redirect
URI in the Entra admin center (App registrations > your app > Authentication > Web > Redirect URIs). Keep it until the
switch has succeeded (a rollback goes back to the test host), then remove it. The production URI stays registered the
whole time, so Organizr keeps working.

## 10. Backups

Everything is in `/path/to/homeport/config`:

| Path | What it is | Back up? |
| --- | --- | --- |
| `homeport.db` (and `homeport.db-wal`, `homeport.db-shm` when present) | The database: users, tabs, settings, encrypted secrets. | Yes |
| `keys/` | Data Protection keys (and the Entra certificate). **Without them every stored secret is unreadable** and sign-in cookies stop working; secrets then have to be entered again. | Yes, always together with the database |
| `backups/` | Automatic database copies made before each upgrade's migrations and before a restore, scheduled ones, and the ones Admins make on *Backup & restore* or with `POST /api/v2/backup`. | Yes |
| `images/` | Uploaded and imported tab images and avatars. | Yes |
| `certs/` | The custom CA uploaded on the Homepage admin page. | Yes |
| `tls/` | The private keys of the certificates on the [Certificates](certificates.md) page, encrypted with `keys/`. A copy of both can be decrypted, so keep this one out. After moving to a new NAS, add the certificates again. | **No** |
| `cache/` | Homepage artwork cache. Rebuilt on demand. | No |
| `import/` | Temporary import copies, deleted after each import. | No |
| `backup-work/`, `restore-pending/` | Exports waiting to be downloaded, archives being checked, a restore staged for the next start. Short-lived. | No |
| `restore-previous/` | What the last three restores replaced (database, images, certificates). | Optional |

Without a shell, *Admin › System › Backup & restore* makes scheduled copies of the database and encrypted exports
(with the keys, if you choose) you can download and restore, see [backup.md](backup.md).

The simplest consistent backup: stop the container, copy or Hyper Backup the folder, start it again.

```bash
cd /path/to/homeport
sudo docker compose stop
sudo sh -c 'umask 077; tar -C /path/to/homeport -czf /path/to/your/backups/homeport-$(date +%Y%m%d).tar.gz --exclude=config/tls config'
sudo docker compose start
```

With Hyper Backup, leave out `config/tls` too, and nothing else: without `config/keys` every stored secret is lost.
Snapshots of the folder can't leave it out, so they also keep the keys of certificates you removed since.

`umask 077` makes the archive owner-only (root) from the moment it's created. Treat the backup like a password store:
the database alone holds password hashes and user data, the keys alone recover the Entra credential, and together
they decrypt every stored secret. Keep it off shared folders that others can read, and if you copy it elsewhere,
`chmod 600` it there too.

**Docker secret files** (`/path/to/homeport/secrets/`, if you use them, see [Secrets](#6-secrets)) are
outside `/config` and not in the database, so the archive above doesn't have them. Back them up separately, the same
way:

```bash
sudo sh -c 'umask 077; tar -C /path/to/homeport -czf /path/to/your/backups/homeport-secrets-$(date +%Y%m%d).tar.gz secrets'
```

Restore: stop the container, put `config` back and `sudo chown -R 1654:1654 config`. If you use secret files, put
`secrets` back too, `sudo chown -R 1654:1654 secrets` and `sudo chmod 400` the files in it, **before** starting the
container (on a new NAS the `secrets:` entries in the compose file fail without them). Then start it.

**Database-only backups over the API.** Admins (or a script with the API key) can make a copy of the live database
without stopping anything: `POST /api/v2/backup` writes `config/backups/homeport-<yyyyMMddHHmmss>.db` (owner-only),
`GET /api/v2/backup` lists them and `DELETE /api/v2/backup/<name>` removes one; making and removing are in the audit
log. Unlike Organizr, on purpose, the API doesn't hand out the file: an Admin downloads it on *Backup & restore* after
confirming it's them, and a script on the server copies it from `config/backups/`. Such a copy holds everything the database does: password hashes, user data and
the stored secrets, which stay encrypted with the keys in `config/keys`. The keys aren't in it, so keep a copy of
`keys/` with it (and both as safe as the archive above), or the secrets have to be entered again after a restore.
Restore it like the upgrade backups below.

## 11. Upgrades

Before upgrading, note the exact image you're running now, so you can go back to it:

```bash
sudo docker image inspect --format '{{index .RepoDigests 0}}' "$(sudo docker inspect --format '{{.Image}}' homeport)"
# joshlove007/homeport@sha256:...
```

```bash
cd /path/to/homeport
sudo docker compose pull
sudo docker compose up -d
sudo docker logs homeport
```

Apps behind the gate can't be reached from the moment the old container stops until the new one answers. Pull first, as
above, so that the download isn't part of it. What happens to open connections: [gate.md](gate.md#updates-and-restarts).

If you also take a newer `compose.synology.yml`: it no longer assumes a data folder, and doesn't start until
`HOMEPORT_CONFIG` is set in `.env`. Point it at the folder you already use, or HomePort starts empty in a new one.
`docker inspect homeport` shows the current folder under `Mounts`.

At startup HomePort copies the database to `config/backups/homeport-<yyyyMMddHHmmss>.db` (UTC) before applying
schema changes, and logs "Backed up the database to ...". Old copies are only removed by the retention set on
*Backup & restore* ("keep the newest"); otherwise delete the ones you no longer need.

To go back to the previous version after an upgrade that changed the database: stop the container, copy the backup
over `config/homeport.db` (remove any `homeport.db-wal` and `homeport.db-shm` next to it), set the `image:` line in
`docker-compose.yml` to the digest you noted (`image: joshlove007/homeport@sha256:...`) and
`sudo docker compose up -d`. An older version can't be expected to work on a newer database.

### Pinning a version

Images are published from `main` as `latest` and as `sha-<first 7 characters of the commit>`. A `sha-` tag pins the
**source revision**, not the exact image: the weekly CI rebuild (for base image security updates) can push a new
image under the same tag. To pin or roll back to an exact build, use the image digest instead of a tag:

```bash
sudo docker image inspect --format '{{index .RepoDigests 0}}' joshlove007/homeport:latest
# joshlove007/homeport@sha256:...
```

and put it in `docker-compose.yml` in place of the tag:

```yaml
    image: joshlove007/homeport@sha256:...
```

`HOMEPORT_TAG` is then unused. A digest never changes, so a pinned install gets no security updates until you
change it; go back to `joshlove007/homeport:${HOMEPORT_TAG:-latest}` to follow `latest` again.

There are no version-number tags yet. `latest` is rebuilt every week for base image security updates, so pull
regularly. The admin Overview's *Version* line says when a newer HomePort (new code on `main`) is out, see
[Update notices](#update-notices).

## 12. Monitoring and reminders

### Health and readiness

| Endpoint | Answers | Use it for |
| --- | --- | --- |
| `GET /healthz` | `Healthy` while the process runs. Never touches the database. | The container healthcheck (restart when it fails). |
| `GET /healthz/ready` | `Healthy` when the database answers a query, else `Unhealthy` with status `503`. | Uptime Kuma, a load balancer, an orchestrator's readiness probe. |

Both say only `Healthy` or `Unhealthy`, never why; the reason goes to HomePort's log. Both work on any host name
(an internal one such as `homeport:8080` too), like the [unknown hosts](gate.md#unknown-hosts) exceptions.

### Prometheus metrics

`GET /metrics` returns HomePort's own metrics in Prometheus' text format: readiness, accounts by state, active
sessions, enabled tabs and gated apps, active API tokens, credentials due for renewal, failing homepage widgets,
security alerts waiting to go out, whether an update is available, the database size, memory and CPU time. Counts
only: no names, addresses or settings.

It needs an API token with the `metrics:read` scope (*Admin > API tokens*, under *HomePort itself*); without one the
answer is `401`, with a token that lacks the scope `403`. Give the token an *Only from* limit for the
Prometheus host, and keep it in a file Prometheus reads:

```yaml
scrape_configs:
  - job_name: homeport
    scheme: http
    static_configs:
      - targets: ["homeport:8080"]
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/homeport-token
```

A token works for at most a year; the reminders below say when it's about to end.

### Update notices

Once a day HomePort asks Docker Hub about two tags: `sha-<its commit>` and `latest`. When `latest` is the image of
newer code, the admin Overview's *Version* line says so, with a *What's new* link to the changes on GitHub, and
`homeport_update_available` is `1`. Nothing about your install is sent besides those tag names. A build that wasn't
published by CI (a local build) never shows a notice. The weekly rebuild of the same code (base image security
updates) moves both tags at once, so it shows no notice: keep pulling `latest` regularly. To turn the check off, set `HomePort__UpdateCheck=false` in
the compose file's `environment:`.

### Credential reminders

HomePort looks twice a day for its own credentials that are due:

- API tokens that end within 14 days (not AI agent tokens, and not tokens made to last 14 days or less: those are
  meant to end);
- stored API keys, tokens and passwords that haven't changed in a year: the homepage cards' keys and passwords,
  app sign-on keys (Jellyfin, Seerr), the email (SMTP) password, the directory's bind password, the
  Organizr-compatible API key and the security alerts' webhook secret and ntfy token.

Each one shows on the admin Overview (*Stored credentials*, each with a link to the page that replaces it), is written
once to the audit log and raises a *Credential due* security alert (switch it off on *Admin > Security alerts*).
Single sign-on client secrets and certificates have their own expiry warnings on the provider pages. Settings that
read a Docker secret file aren't tracked: rotate the file and HomePort reads the new value at its next use.

### Rotating credentials

1. Make the new credential where it comes from: a new API key in the app, an app password from your mail provider,
   a new password for the directory's service account.
2. Enter it in HomePort on the page the Overview links (the secret field shows `***Secure***`; type over it and
   save). Use the card's or page's *Test* button where there is one.
3. Revoke or delete the old one at the source.

For an API token, make a new token on *Admin > API tokens* with the same scopes, update the script or Prometheus
with it, then revoke the old one. A script can rotate widget keys and client secrets itself with a `config:write`
token ([api-tokens.md](api-tokens.md#example-rotating-the-entra-client-secret)).

## Troubleshooting

| Symptom | Likely cause |
| --- | --- |
| No Admin can sign in after the import | Run `admin list-admins` and fix the account, see [First admin sign-in](#first-admin-sign-in). |
| Container restarts, log mentions access to `/config` denied | `config` isn't owned by uid 1654: `sudo chown -R 1654:1654 /path/to/homeport/config`. |
| `PublicUrl must be an absolute http(s) URL` | Fix `HOMEPORT_PUBLIC_URL` in `.env`. |
| Admin pages load but buttons do nothing, or "reconnecting" | The reverse proxy rule lacks the WebSocket custom header. Or the log says "Refused a live page connection": HomePort was opened at an address it doesn't know as its own, so set `HOMEPORT_PUBLIC_URL` to it or have the proxy pass the browser's `Host` on with its port. |
| Log says "Ignored X-Forwarded-* headers from ..." | The proxy's address isn't in the trusted network, see [step 4](#4-trusted-proxy-network). |
| Entra says the redirect URI doesn't match | Register exactly the value the provider page shows; check `HOMEPORT_PUBLIC_URL`. |
| Gate lets nobody in after the switch | `HOMEPORT_COOKIE_DOMAIN` isn't set, or the gate can't reach `http://homeport:8080` (network not attached). |
| "Secret ... can't be decrypted" in the log | `config/keys` was lost or replaced. Restore it from the same backup as the database, or enter the secrets again. |
