# Moving from Organizr to HomePort

A step-by-step runbook for replacing a running Organizr with HomePort behind a reverse proxy, without breaking the apps
around it: the forward-auth gate, single sign-on into Jellyfin and Seerr, and the people who sign in every day. It
ties together the reference pages ([deploy.md](deploy.md), [import.md](import.md), [admin-cli.md](admin-cli.md),
[forward-auth.md](forward-auth.md), [gate.md](gate.md), [sso.md](sso.md)) in the order you need them, and adds the
checks and the way back.

The examples use `homepage.example.com` for the portal (today Organizr, afterwards HomePort),
`homeport-test.example.com` for the side-by-side test, `.example.com` as the parent domain and port `8090` for
HomePort on the reverse proxy's machine. Organizr's address on that machine is written `<organizr address>`.

## The plan in short

| Phase | What changes for users | Way back |
| --- | --- | --- |
| 1. Backups, then HomePort on a test host name with host-only cookies | Nothing | Delete the test container |
| 2. Dry-run import, real import, checks on the test host | Nothing | Delete HomePort's `/config` and start over |
| 3. The switch: the portal's host name and the existing gate's auth check move to HomePort | Everyone signs in once | Two settings back, see [Rollback](#rollback) |
| 4. Later: the gated apps move from the nginx gate to HomePort's built-in gate, one host at a time | Denied people see HomePort's sign-in or a 403 page instead of a bare redirect | One reverse proxy rule per host |

Organizr is never changed. It keeps running untouched until phase 3 has worked for a while.

## 1. Before you start

You need:

- Shell access to the machine that runs Organizr and the reverse proxy, with permission to run Docker.
- Admin access to the reverse proxy (DSM's *Login Portal > Advanced > Reverse Proxy* in the examples).
- If Organizr uses single sign-on: admin access to the identity provider's app registration (Entra admin center,
  Synology SSO Server, ...) to add a second redirect URI.
- If Organizr signs people in through Active Directory or LDAP over LDAPS or StartTLS: the directory's CA certificate
  as PEM (root and intermediates; public, no private key) and the directory server's name as its certificate names it.
  Organizr never checked the directory's certificate; HomePort does, and needs both before the first sign-in, see
  [step 6](#directory-over-ldaps-or-starttls-trust-its-ca-before-the-first-sign-in).
- A DNS name for the test host that resolves to the reverse proxy, and a certificate that covers it (a wildcard
  certificate covers both names).
- A sign-in you can fall back on that doesn't depend on single sign-on: an Admin account with a password Organizr
  knows, or a directory account. You'll also want your authenticator app if that account uses two-factor sign-in.
- A quiet time window. Everyone has to sign in again after the switch.

Write down, before touching anything:

1. The reverse proxy rule for `homepage.example.com`: destination **protocol, host name and port**. The rollback needs
   all three.
2. Where your forward-auth gate (if you have one) sends its `auth_request`, for example
   `http://127.0.0.1:<organizr port>/api/v2/auth/$group`, and whether the gate container uses host networking
   (`docker inspect <gate> --format '{{.HostConfig.NetworkMode}}'` prints `host`) or a bridge network.
3. Every redirect URI registered for Organizr at each identity provider.
4. Anything else that talks to Organizr directly: scripts that call its API or edit its `config.php` (secret rotation
   jobs, for example), monitoring, bookmarks to `<organizr address>`. Search your scripts and compose files for
   Organizr's port and container name.
5. Organizr features that are on and that HomePort doesn't have, see [Reading the report](#reading-the-report)
   ("Kept in the unmapped settings bag").

## 2. Back up Organizr and what's around it

Take these before the first import and keep them until long after the switch. They hold password hashes and secrets:
create them owner-only (`umask 077`) and keep them off shared folders.

```bash
B=/path/to/backups/$(date +%Y%m%d-%H%M%S)-homeport-cutover
sudo mkdir -p "$B" && sudo chmod 700 "$B"

# Organizr: stop it so its database is quiet, archive its whole folder, start it again.
sudo docker stop organizr
sudo sh -c "umask 077; tar -C /path/to/docker -czf '$B/organizr.tar.gz' organizr"
sudo docker start organizr

# The gate's config and the compose files.
sudo sh -c "umask 077; tar -C /path/to/docker -czf '$B/organizr-gate.tar.gz' organizr-gate"
```

Also save the reverse proxy's rules (a screenshot, or DSM's `SYNO.Core.AppPortal.ReverseProxy` `list` call as JSON)
and the identity providers' redirect URI lists in the same folder.

Check the archives open (`tar -tzf "$B/organizr.tar.gz" | head`) before going on.

## 3. Run HomePort side by side

Follow [deploy.md](deploy.md) steps 1 to 5 with:

- `HOMEPORT_PUBLIC_URL=https://homeport-test.example.com`
- `HOMEPORT_COOKIE_DOMAIN=` **empty**. After the import HomePort writes the Organizr-compatible cookie under Organizr's
  name; on the shared domain it would sign everyone out of Organizr.
- A reverse proxy rule `homeport-test.example.com` to `HTTP localhost 8090` with the WebSocket custom header.
- Optionally an access control profile on that rule that only lets your home network in, so the test portal (which will
  hold your real users) isn't public while you test.

Checks: `https://homeport-test.example.com/healthz` says `Healthy`, the sign-in page loads, and `docker logs homeport`
has no "Ignored X-Forwarded" line.

## 4. Dry-run import

Copy Organizr's files as [deploy.md step 7](deploy.md#7-import-from-organizr) describes (never mount Organizr's own
folder), then run the dry run. It writes nothing; it does the whole import in a transaction and rolls it back, so its
report is exactly what applying would do.

```bash
sudo docker exec homeport dotnet HomePort.Web.dll import \
  --db /import/organizr.db --config /import/data/config/config.php --webroot /import
```

Save the output somewhere owner-only: it names users and groups (never secret values).

### Reading the report

**Counts** (`Read`, `Create`, `Update`, `Skip` per kind):

| Row | What's normal | Look closer when |
| --- | --- | --- |
| Groups | `Update` for HomePort's built-in groups (Admin, Co-Admin, ... take Organizr's names), `Create` for your own | Never skipped. |
| Users | All `Create` on a first import, `Update` on a re-import | Any `Skip`: the user name is already taken by another HomePort account, which stays as it is. Rename one and import again. |
| Sessions | All `Skip` without `--include-sessions` (everyone signs in once) | You opted in. Don't, if the old server may have been compromised. |
| Categories, Tabs | Same numbers as in Organizr | Fewer than you expect. |
| Bookmark categories, Bookmarks | `Skip` when Organizr's Bookmarks plugin is off | You use bookmarks but the plugin is off: turn it on in Organizr, copy and import again. |
| Homepage widgets | One row per widget Organizr has a switch for, **on or off** | Use the homepage itself to see which are on. |
| Settings sections | Dozens | Never zero. |

**Warnings**, and what to do:

| Warning | Do |
| --- | --- |
| Tab '...' opens an Organizr page HomePort doesn't have; it's imported disabled | Usually Organizr's own login or settings pages. Delete the tab after the import, or point it somewhere else. |
| `<section>`: TLS certificate checks are off | Upload the app's CA on *Admin > Homepage* (`/admin/homepage`) and turn the check on, or accept it knowingly. |
| Organizr's bundled images aren't carried over | Cosmetic. Pick icons for the listed groups, users or tabs afterwards. |
| ldap: passwords go to the directory without TLS | Switch the directory to LDAPS or StartTLS before or after the switch. |
| signin: "remember me" ... / failed sign-ins allowed ... | Tighten on *Admin > Sign-in* (`/admin/signin`). |
| oidc.entra: the client secret expires on ... | Renew it first, or use Entra's certificate credential in HomePort. |
| `<key>` couldn't be decrypted with organizrHash, so it was imported as written | Check that the feature works; re-enter the secret on its admin page if not. |
| A section kept HomePort's saved address | Only on re-imports with `--skip-secrets` or secret files. Enter the credential again if you want Organizr's address. |
| Organizr sent email without encryption / from its placeholder sender address | Set up email at `/admin/email` (only when PHP Mailer was on). |
| Applying would fail: After this import no account in the Admin group could sign in | The apply refuses. Give an Admin in Organizr a password or directory account, copy and run the dry run again; after the import, [First admin sign-in](#6-first-admin-sign-in). |

**Notes** tell you how many users keep their Organizr password hash (replaced at their next sign-in), how many have
two-factor sign-in (their authenticator apps keep working), which directory links were kept or made, how many
images will be copied, and that admins aren't linked to single sign-on automatically.

**Secrets stored** lists names only. Anything named `unmapped.<key>` belongs to a feature HomePort doesn't use (an
identity provider you never turned on, an old weather API token), and the report also lists these under "kept but
unused". They stay encrypted; after the import an Admin can delete them by name on *Admin > Import > Unused secrets*,
or you can remove them from Organizr before the final import.

**Before you switch** (warnings, see [import.md](import.md#before-you-switch)) flags what behaves differently in
HomePort: a directory on LDAPS or StartTLS (HomePort checks its certificate, so upload or provision its CA, and a
server given as an IP address fails the name check), app addresses on `localhost` or `127.x` (inside a container they
point at HomePort itself; health check items and iCal feeds included, the feeds named by host only), and Organizr
features that were switched on but that HomePort doesn't act on. Homepage
widgets are counted as on and off.

**Kept in the unmapped settings bag** lists the other Organizr keys HomePort keeps but doesn't act on; the ones that
matter if they were on are flagged in the warnings above: `blacklisted` (IP block list),
`localIPList` and `bypassLoginForLocal` (local network rules), `authProxyEnabled` (header sign-in), `lockoutSystem`
(idle lock screen), `customCss`/`customJava`/theme colours, `ssoTautulli`, `ssoOmbi`, `ssoKomga`, `ssoPetio`, and the
`PHPMAILER-*` keys while the PHP Mailer plugin is off (HomePort's email stays unset; password reset by email doesn't
work until you set it up at `/admin/email`).

## 5. Import

```bash
sudo docker exec homeport dotnet HomePort.Web.dll import \
  --db /import/organizr.db --config /import/data/config/config.php --webroot /import --apply
```

Leave `--include-sessions` off. Then take the `/import` mount out again (deploy.md step 7.5) but keep your copies until
the final re-import.

## 6. First admin sign-in

```bash
sudo docker exec homeport dotnet HomePort.Web.dll admin list-admins
```

Every Admin line ends with `can sign in yes` or `no`.

### Directory over LDAPS or StartTLS: trust its CA before the first sign-in

HomePort checks the directory's certificate (Organizr never did): it must chain to the CA HomePort trusts, and the
server name in the LDAP settings must match the certificate (an IP address fails unless the certificate lists it).
Set this up **before anyone signs in**. In `external` mode it's the only way in for an Admin without working single
sign-on: that mode checks the directory and nothing else, so neither `admin set-password` nor the password form at
`/signin?local=1` gets past a directory HomePort refuses, and the CA upload page needs a signed-in Admin.

1. Install the directory's CA (root and any intermediates, PEM or DER, certificates only, no private key, at most
   64 KB) with the admin command, piping it in from the host:

   ```bash
   sudo docker exec -i homeport dotnet HomePort.Web.dll admin set-ldap-ca - < /path/to/directory-root-ca.pem
   ```

   It runs the same checks as *Upload CA certificate* on `/admin/signin` and stores the file where that does,
   `config/certs/ldap-ca.pem`, owned by the container's user (so leave out `-u root`). It prints the certificates it
   installed. HomePort reads it at the next directory connection (no restart) and builds `certs/ldap-ca.d/` next to
   it. While the file is there, only it is trusted for the directory; replace or remove it on `/admin/signin` later.

   Placing the file by hand works too, as long as uid 1654 can read the file and write the folder:

   ```bash
   sudo mkdir -p /path/to/homeport/config/certs
   sudo cp /path/to/directory-root-ca.pem /path/to/homeport/config/certs/ldap-ca.pem
   sudo chown -R 1654:1654 /path/to/homeport/config/certs
   sudo chmod 700 /path/to/homeport/config/certs
   sudo chmod 600 /path/to/homeport/config/certs/ldap-ca.pem
   ```
2. The server name has to be one the certificate names. If Organizr's host field holds an IP address, in `external`
   mode change `authBackendHost` in **your copy** of `config.php` to the directory server's name before importing
   (Organizr's own file stays as it is), and again before the final re-import. In `both` mode you can instead change it
   on `/admin/signin` after signing in; that asks for the bind password again and moves the directory links with it.

Then sign in with a directory account (below) and press *Test LDAP* on `/admin/signin`. A
`certificate verify failed` there means the CA or the name is wrong.

### Fix the account and sign in

Fix the account you'll use ([admin-cli.md](admin-cli.md#cutover-signing-in-as-an-imported-admin)):
`link-ldap` for a directory account without a link, `set-password` for a local one (typed at the prompt, never on the
command line; not used in `external` mode), `link-oidc <user> entra <object id>` to use Entra (admins are linked
automatically only if the provider allows it), and `reset-2fa` only if the authenticator app is gone.

Sign in on the test host in a private window. If the sign-in page jumps straight to a provider, use
`/signin?local=1`. Then turn on two-factor sign-in for that account if it doesn't have it (`/account/security`).

## 7. Check everything on the test host

Work through these signed in as an Admin, then again in another private window as an ordinary user.

**Tabs and categories** (`/admin/tabs`, `/admin/categories`): same tabs, same order, same group ranges. Open each
iframe tab: imported tabs use the *Recommended* iframe security, which can differ from Organizr's sandbox list. An app
that refuses to be framed shows HomePort's "can't be shown here" panel; make it a new-window tab or, later, use the
built-in gate's framing option.

**Users and groups** (`/admin/users`, `/admin/groups`): every user, in the right group, none locked or disabled by
surprise. Group icons from Organizr's bundled set are empty; pick new ones.

**Sign-in** (`/admin/signin`, `/admin/oidc`):

- A directory user signs in with their directory password. (`both` mode tries the directory; the account's own
  HomePort password, which starts as the imported Organizr hash, then only signs a directory user in while the
  directory can't be reached, unless someone set it on purpose:
  [auth-and-sso.md §9 item 20](spec/auth-and-sso.md#9-deliberate-divergences-recommended-for-homeport-security).)
- Single sign-on: add `https://homeport-test.example.com/api/v2/oidc/<provider>/callback` as an extra redirect URI at
  each provider first ([deploy.md §9](deploy.md#9-single-sign-on-redirect-uris)). Then an Entra (or Synology, ...)
  user signs in and lands in the group the mappings give. A first SSO sign-in links an existing account by email once,
  never an Admin's.
- Two-factor sign-in still asks the people who had it.
- The reset and register links on the sign-in page go where Organizr's did.

**Homepage widgets** (`/admin/homepage`, then `/homepage`): each widget you had on shows data, for the groups that
should see it. Widgets reach apps from inside the HomePort container: an app address like `http://localhost:8989` that
worked for Organizr's container may need the host's LAN address now.

**Single sign-on into apps** (`/admin/sso/apps`): Jellyfin, Seerr and Plex settings are there and their tests pass.
For the Jellyfin "HomePort SSO" plugin (called "Organizr SSO" before 1.1.0.0; either name counts), open
`https://homeport-test.example.com/api/v2/sso/jellyfin/plugin` as an Admin: `installed` should be `true`. If Jellyfin's
plugin repositories still list the old `jellyfin-plugin-organizr-sso` manifest, switch it to the new one
([sso.md](sso.md#the-homeport-sso-plugin)). The cookies themselves (`jellyfin_credentials`, `connect.sid`) can only be
checked after the switch, because the test host's cookies are host-only.

**Forward auth answers.** In the browser signed in on the test host, open
`https://homeport-test.example.com/api/v2/auth/4`: `200` with your user in the JSON. As a user in group 4, `/api/v2/auth/0`
must be `401`. From the server, without a cookie:

```bash
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:8090/api/v2/auth/0     # must print 401
```

A `404` means the build has no forward auth: don't switch while a gate depends on it.

**Admin pages respond** (buttons work, no "reconnecting"): proves the WebSocket header.

### Forward auth, the gate and app sign-on before the switch

`HOMEPORT_COOKIE_DOMAIN` stays empty for as long as Organizr runs on the same parent domain: HomePort writes cookies
under the names Organizr uses, so on the shared domain it would sign people out of Organizr, or into Jellyfin and
Seerr as the wrong person ([why](forward-auth.md#trying-it-next-to-organizr)). Without it HomePort's cookies stay on
the test host, which decides what you can try now:

- **Forward auth.** The gate's hosts can't see HomePort's session yet, so ask HomePort directly in the browser signed
  in on the test host: `https://homeport-test.example.com/auth/check?group=0` answers `200` for an Admin and `403` for
  anyone else signed in, `/api/v2/auth/4` `200` for a User (and `401` signed out, in a private window). The gate's
  config change itself waits for the switch (step 9).
- **The built-in gate, on a test name per app.** Give one app a second name for the test (`sonarr-test.example.com`:
  DNS, a certificate that covers it and a reverse proxy rule to `localhost:8090`), turn the gate on at `/admin/gate`
  and add the app for that name with **Host-only cookie** on: without the shared domain that's how the app's host gets
  a session (a short handshake through the test portal). Use the mode, group and path rules you plan, then check it
  as in [step 11](#11-later-homeports-own-gate-instead-of-nginx), at home and from outside, signed out, as Admin and as
  a low group. Organizr's gate keeps serving the real name meanwhile. Afterwards delete the test app and rule, or
  rename the app to the real host when its turn comes.
- **Jellyfin and Seerr sign-on.** HomePort only signs people in to them when it can write the shared cookies, so with
  the cookie domain empty nothing happens at sign-in. Check what doesn't need it: *Test saved settings* on each card
  at `/admin/sso/apps`, the plugin (`/api/v2/sso/jellyfin/plugin`), that Quick Connect is on in Jellyfin for single
  sign-on users, and that people's Jellyfin accounts have their HomePort user names (password sign-ins send both to
  Jellyfin). The cookies themselves are checked after the switch (step 10).
- **A full rehearsal, optional,** needs a domain that isn't under Organizr's: a second domain you own
  (`example.net`), never a subdomain such as `test.example.com`, whose hosts would still get Organizr's `.example.com`
  cookies (two `organizr_token_<uuid>` and two `jellyfin_credentials` with the same names). Run the test portal as
  `https://homeport.example.net` with `HOMEPORT_COOKIE_DOMAIN=.example.net`, add reverse proxy names for Jellyfin and
  Seerr there (`jellyfin.example.net`, `seerr.example.net`), set Jellyfin's public URL on `/admin/sso/apps` to the
  test name and register the test host's redirect URIs at the identity providers. Browsers keep the two domains'
  cookies apart, and Jellyfin keeps its session per address, so nothing reaches Organizr or the real Jellyfin
  session. Before the switch, put the public URL, cookie domain and Jellyfin's public URL back to the real names.

## 8. Final re-import

Right before the switch, if anything changed in Organizr since the first import: copy the files again (stop Organizr
briefly), run the dry run, read it, then `--apply`. A re-import updates by Organizr's ids instead of duplicating. It
also puts back Organizr's password hash and two-factor secret for imported accounts, so **repeat
[First admin sign-in](#6-first-admin-sign-in)** afterwards and sign in again in a fresh private window.

Then delete the copies (`/path/to/homeport/import` in deploy.md) and take the `/import` mount out.

## 9. Switch

Do these in one go, in this order. From here on, stop using the test host name.

1. **Prepare the gate's route to HomePort** (if you have a forward-auth gate). It depends on how the gate container
   is networked (step 1, item 2):
   - **Host networking** (it reached Organizr at `127.0.0.1:<port>`): it reaches HomePort at
     `http://127.0.0.1:8090`. Nothing to connect. HomePort sees it as the `homeport` network's gateway, which is the
     trusted address (`HOMEPORT_TRUSTED_PROXY`).
   - **Bridge network**: `sudo docker network connect --ip 10.250.80.10 homeport <gate>` (or add the external network
     `homeport` with a fixed `ipv4_address` to its compose file). It reaches HomePort at `http://homeport:8080`. Trust
     that one address as well, `HomePort__TrustedProxyNetworks__1: 10.250.80.10/32` in HomePort's compose file, so
     HomePort believes the client address it forwards.
2. **HomePort**: in `.env` set `HOMEPORT_PUBLIC_URL=https://homepage.example.com` and
   `HOMEPORT_COOKIE_DOMAIN=.example.com`, then `sudo docker compose up -d` and wait for `healthy`.
3. **Gate**: change only the upstream of its `auth_request` location to the address from item 1. Keep the path
   (`/api/v2/auth/<group>`), the forwarded `Cookie` header and everything else. If the config is generated (a script
   that writes the nginx file), change the generator, not just its output. Test and reload:
   `sudo docker exec <gate> nginx -t && sudo docker exec <gate> nginx -s reload`.
4. **Reverse proxy**: set the `homepage.example.com` rule's destination to `HTTP` / `localhost` / `8090` and add the
   WebSocket custom header. Keep the test rule for now.
5. **Sign in** at `https://homepage.example.com` in a fresh private window.

HomePort answers `/api/v2/auth/<group>` from the same `organizr_token_<uuid>` cookie name Organizr used (the import
kept the install's `uuid`), so the gate's config needs no other change. Its LAN bypass (`satisfy any`) stays in nginx.

## 10. Check after the switch

- Sign-in with each method you use (password, directory, each SSO provider) and two-factor sign-in.
- **Gate**: from outside your home network (a phone on mobile data), open a gated app. Signed out you're sent to the
  portal; signed in with a high enough group the app opens; with too low a group you're sent to the portal again. On
  the home network the app opens without signing in, as before. On the server, `docker logs homeport` has no
  "Ignored X-Forwarded" line and the gate's error log has no `auth request unexpected status`.
- **Cookies**: in the browser's developer tools on `homepage.example.com`, `organizr_token_<uuid>` is on `.example.com`
  and `__Host-homeport_session` on `homepage.example.com` only (HomePort's session never goes on the parent domain).
- **Jellyfin plugin**: sign out of HomePort and in again (the hand-off happens at sign-in), then open the Jellyfin host:
  you're signed in as yourself. `jellyfin_credentials` is on `.example.com`. Sign out of HomePort, reload Jellyfin:
  signed out. Entra sign-ins reach Jellyfin through Quick Connect, so Quick Connect must be on in Jellyfin. That
  cookie is readable by the scripts of every app under `.example.com`, as it was with Organizr; put Jellyfin behind
  the built-in gate (step 11) and give the cookie a short *Shared cookie lifetime*, or see the
  [other mitigations](forward-auth.md#jellyfins-cookie-without-the-built-in-gate).
- **Seerr**: opens signed in (`connect.sid` on `.example.com`).
- **Plex**: people link their Plex account once on `/account/security`; see [sso.md](sso.md#plex) for what that can and
  can't do.
- **Scripts** you found in step 1 item 4 now talk to HomePort (same host name, same API key), or are changed.
- **Homepage**, tabs and the admin pages work on the production name.

When all of this holds for a day or two: remove the test host's redirect URIs at the identity providers and the test
reverse proxy rule, stop Organizr (`docker stop organizr`) and keep it and the backups in place for a while.

## 11. Later: HomePort's own gate instead of nginx

Once the switch is settled you can retire the nginx gate, one host at a time, with HomePort's built-in gate
([gate.md](gate.md)). Or keep nginx and move its `auth_request` from `/api/v2/auth/<group>` to `/auth/check?group=<n>`
([forward-auth.md](forward-auth.md#nginx)), which sends people back to the page they asked for after signing in.

For the built-in gate:

1. **Turn the gate on.** On *Admin > Gate* (`/admin/gate`) switch on *Proxy the hosts below*, fill in *LAN networks*,
   and save with the bar at the bottom of the page. The gate is off by default, and saving an app doesn't turn it on:
   while it's off nothing is proxied, so a host you point at HomePort gets HomePort's own pages instead of the app.
2. **Add the app** for one host, mapping the nginx rule. New apps start open to anyone signed in, so set *Who gets
   in* to the old threshold (the form says who the chosen group lets in):

   | nginx gate | Built-in gate |
   | --- | --- |
   | Whole host behind `auth_request`, home network let in by `satisfy any` | *Sign-in*: **No sign-in at home, sign-in from outside**, *Who gets in* = the old threshold |
   | Whole host behind `auth_request`, no LAN bypass | *Sign-in*: **Everyone signs in**, *Who gets in* = the old threshold |
   | Home network only, nobody from outside | *Sign-in*: **Only from home, no sign-in** |
   | Public app with protected paths (`/admin`) | *Sign-in*: **Sign-in only on some paths**, *Who gets in* = the old threshold. The listed paths need sign-in for everyone, home network included. |
   | Public app with its own sign-in and its own phone and TV apps (Jellyfin) | *Sign-in*: **Anyone on the internet, no sign-in**. For Jellyfin, single sign-on into the web page keeps working ([Jellyfin's hand-off](gate.md#jellyfins-hand-off)); check it signed in to HomePort, signed out, and from a phone or TV app. |

   **Where the app listens** must be reachable **from inside the HomePort container**: `127.0.0.1` is the container itself.
   Use the host's LAN address, or the `homeport` network's gateway (`10.250.80.1` with the default subnet) for an app on
   host networking. An app published only on the host's `127.0.0.1` can't be reached from the container at all.
3. Point that host's reverse proxy rule at `HTTP` / `localhost` / `8090` (with the WebSocket header if the app needs
   it). HomePort picks the app by host name.
4. Check, by what you chose for *Sign-in* (*Admin > Gate* should also show the app as up). Everywhere, "denied" means: signed out,
   HomePort's sign-in page and back to the page afterwards; signed in with a group above the threshold, a 403 page.

   | Sign-in | At home | From outside |
   | --- | --- | --- |
   | **No sign-in at home, sign-in from outside** | Opens without signing in | Denied unless signed in at or below the threshold |
   | **Everyone signs in** | Denied unless signed in at or below the threshold (no home bypass) | Same |
   | **Only from home, no sign-in** | Opens without signing in | A 403 page, signed in or not |
   | **Sign-in only on some paths** | Other paths open signed out; the protected paths are denied unless signed in at or below the threshold | Same |
   | **Anyone on the internet, no sign-in** | Opens without HomePort asking; the app's own sign-in decides | Same |

5. Next host. When none is left on nginx, stop the gate container.

Rolling one host back is pointing its rule at the nginx gate again. Leave the app on in *Admin > Gate*, or delete it there.
Don't turn it off: the menu would then show it greyed out as off, though it works through the nginx gate.

## Rollback

**Before the switch**: nothing to undo for users. Stop HomePort; delete its `/config` to start over.

**After the switch** (steps in this order):

1. If Organizr was stopped, `sudo docker start organizr` and check it answers on `<organizr address>`.
2. Reverse proxy: set the `homepage.example.com` rule back to the protocol, host name and port you wrote down.
3. Gate: set the `auth_request` upstream back to Organizr (in the generator too), `nginx -t`, reload.
4. HomePort: in `.env` put back **both** `HOMEPORT_PUBLIC_URL=https://homeport-test.example.com` and
   `HOMEPORT_COOKIE_DOMAIN=` (empty), `sudo docker compose up -d`. The empty cookie domain stops HomePort writing over
   Organizr's cookie; the public URL keeps single sign-on on the test host from sending people to the production name.
5. Everyone signs in to Organizr again.

Changes made in HomePort since the switch (new users, tabs, settings) don't go back to Organizr. If a secret was
rotated while HomePort was live (an Entra client secret, say), put the new value into Organizr too, or its sign-in
fails.

**After moving hosts to the built-in gate**: point each host's rule back at the nginx gate, which must still be running
with its old config.

**Restore from backup**, if something went wrong with Organizr's own files: stop Organizr, unpack `organizr.tar.gz`
over its folder, start it.

## Verification checklist

Before the switch:

- [ ] Backups of Organizr, the gate config and the reverse proxy rules exist, are owner-only and open.
- [ ] Old destination of the portal rule and the gate's upstream are written down.
- [ ] Scripts and jobs that call or edit Organizr are known.
- [ ] HomePort is healthy on the test host, no "Ignored X-Forwarded" warning, admin pages respond.
- [ ] Dry-run report read: no skipped users, every warning handled or accepted, unmapped features checked.
- [ ] `admin list-admins` shows the Admin you'll use with `can sign in yes`, and you signed in with it.
- [ ] LDAPS/StartTLS: CA installed (`admin set-ldap-ca`, or `config/certs/ldap-ca.pem`) before the first sign-in, server name matches the certificate,
      *Test LDAP* passes, a directory user can sign in.
- [ ] Each SSO provider works on the test host (extra redirect URI registered).
- [ ] Tabs, categories, groups, users and homepage widgets match Organizr.
- [ ] `/api/v2/auth/0` without a cookie answers `401`; signed in, `/api/v2/auth/<your group>` answers `200`.
- [ ] `/api/v2/sso/jellyfin/plugin` says the plugin is installed (if you use it).
- [ ] Final re-import done and the Admin sign-in fixed again after it.

After the switch:

- [ ] `https://homepage.example.com` is HomePort; sign-in with every method works.
- [ ] The Organizr cookie is on the parent domain; HomePort's own session cookie is on its host only.
- [ ] Gated apps: signed out redirects, signed in opens, low group refused, home network bypass unchanged.
- [ ] Jellyfin opens signed in after a HomePort sign-in, and signed out after a HomePort sign-out.
- [ ] Seerr opens signed in.
- [ ] Scripts that used Organizr work against HomePort.
- [ ] A backup of HomePort's `/config` (database and keys together, [deploy.md §10](deploy.md#10-backups)) exists.
- [ ] Test redirect URIs and test proxy rule removed; Organizr stopped but kept.
