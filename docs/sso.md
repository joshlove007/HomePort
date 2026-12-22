# Single sign-on into other apps

How HomePort signs people in to the apps behind its tabs. Signing in to HomePort itself (passwords, LDAP, OpenID
Connect) is in [spec/auth-and-sso.md](spec/auth-and-sso.md) §2 and §6.

## Plex

Admin page: **Admin → Sign-in → App sign-on**, the Plex card (`/admin/sso/apps#plex`; the old `/admin/sso/plex` redirects there). Settings section `sso.plex` (`enabled`, imported
from Organizr's `ssoPlex`). Only Admins can switch it; Co-Admins see it.

### Linking a Plex account

Organizr only had a Plex token when someone signed in *with* Plex, so with LDAP or Entra sign-in its Plex SSO never ran
([spec README](spec/README.md), open question 1). HomePort instead lets each person link their Plex account once:

1. On their account page (`/account/security`, section "Plex") they choose **Link Plex account**.
2. HomePort asks plex.tv for a PIN (`POST https://plex.tv/api/v2/pins`, Plex's public PIN sign-in) and sends the browser
   to Plex's approval page (`https://app.plex.tv/auth#?...`).
3. They sign in to Plex there and approve "HomePort". Plex sends them back to `/account/plex/callback`, which reads the
   token from the PIN (`GET https://plex.tv/api/v2/pins/<id>`) and stores it encrypted in the secret store as
   `users.<id>.plexToken` (the same name the importer uses for Organizr's `plex_token`).

**Unlink Plex account** deletes the stored token and the `mpt` cookie. It doesn't revoke the token at Plex: to do that,
remove "HomePort" under *Authorized Devices* in the Plex account. Deleting a HomePort user deletes their token too.

Details:

- Plex knows the install by its client identifier, which is the install `uuid` (the one in the compat session cookie
  name, `organizr_token_<uuid>`), as Organizr did.
- The PIN's id and code are enough to collect the token once it's approved, so between the two steps they travel only
  in an encrypted, HttpOnly cookie (`homeport_plex_pin`, path `/account`, 15 minutes), bound to the person and the
  session that started linking. Another session, or another person, presenting it gets "start again".
- plex.tv is called with a 10 second timeout, without following redirects, and answers over 64 KB are refused. A token
  that isn't a short URL-safe string is never stored.
- Plex returns the browser to `PublicUrl` + `/account/plex/callback` when `HomePort__PublicUrl` is set, otherwise to the
  address the browser used.
- Linking is only offered while Plex SSO is on. Someone with a linked token always sees the section, so they can unlink.

### What happens at sign-in

While Plex SSO is on, every sign-in (password, LDAP, OpenID Connect) of someone with a linked token sets the cookie
`mpt` to their Plex token: script-readable, `path=/`, expiring with the HomePort session. Without `HomePort__CookieDomain`
it is host-only; with it, it's written on that domain and the host, like Organizr's cookies (spec §4.1). Signing out
deletes it, as Organizr's logout does. It is also deleted when a sign-in finds no linked token (so an earlier person's
token never carries over), and on the next request after the session ends any other way (revoked, expired, account
locked or disabled) or once Plex SSO is turned off.

Portal pages for a signed-in person, while Plex SSO is on, copy `mpt` into `localStorage.myPlexAccessToken`
(`wwwroot/js/plex-sso.js`, enabled by the `data-plex-sso` flag on its script tag), the value Plex Web reads. The layout
loads that script as a blocking script before the portal markup, so the token is in place before any tab iframe starts
loading. Otherwise the script removes its copy again, but only while `myPlexAccessToken` still holds the exact token it
wrote, so a Plex Web sign-in made on its own since then stays. If storing the new token or its marker fails (storage
full), the script removes both and any token it wrote earlier, so the previous person's never survives.

Once Plex SSO has ever been configured (its `sso.plex` settings section exists, whether it's on or off now), every
sign-in that returns to a HomePort path (`?rd=/plex/web/`) goes through `/sso/plex/continue` first: a portal page, so
the script hands over the new token, or removes one it stored for an earlier person (whose `mpt` may be long gone),
before Plex Web loads, and then goes on to that path. With Plex SSO off the portal script only removes what it stored.
A HomePort that never had Plex SSO configured never stored a token, so its sign-ins go straight on. It
only ever continues to a path on HomePort (anything else goes to `/`); the sign-in flows check the return URL as before.
Every return goes through it, `/signin/continue` included (that page redirects local targets without rendering);
only a redirect to exactly `/sso/plex/continue` is left as it is.

The link callback re-checks the session and stores the token in one serialized transaction, so an account deleted
while plex.tv was being asked never gets `users.<id>.plexToken` back.

The sign-in hook deletes an `mpt` the browser still has before it looks anything up, so a failing lookup can't leave an
earlier person's token in place.

### The limitation, honestly

A browser keeps `localStorage` per origin (scheme, host and port). Plex Web reads `myPlexAccessToken` from **its own**
origin's storage, and has no hook that reads a cookie or a parent-domain value. So this only signs Plex Web in when Plex
is served under HomePort's own origin, for example `https://homepage.example.com/plex/web/` through a reverse proxy
path. Plex on its own host name (`https://plex.example.com`), `app.plex.tv` and the Plex apps still ask people to sign
in. Sharing the cookie with `CookieDomain` doesn't change that; it only helps if you run your own bridge script on
Plex's origin that reads `mpt`.

The token is a full credential for the person's Plex account. While Plex SSO is on it is readable by scripts on
HomePort's pages, and with `CookieDomain` it is also sent to every app under that domain. Turn it on only if you serve
Plex under HomePort's origin and trust the apps on the shared domain.

### Differences from Organizr

| Organizr | HomePort | Why |
| --- | --- | --- |
| `mpt` only after a Plex sign-in (Plex backend or Plex OAuth). | `mpt` after any sign-in, from the token the person linked. | The design decision "each user links their Plex account once". LDAP and OIDC sign-ins never produce a Plex token. |
| `mpt` lasts `rememberMeDays`. | `mpt` expires with the HomePort session. | The token shouldn't outlive the sign-in it belongs to. |
| `mpt` always on the parent domain and the host. | Host-only unless `HomePort__CookieDomain` is set. | Same rule as every cookie HomePort shares (spec §9 item 10). |
| `users.plex_token` updated at each Plex sign-in. | Changed only by linking, unlinking or an import. | There is no Plex sign-in to read it from. |

## Jellyfin's cookie

Jellyfin single sign-on (**Admin → Single sign-on → Jellyfin**) signs people in to Jellyfin at HomePort sign-in and
hands the session to Jellyfin's web client through the `jellyfin_credentials` cookie, which the HomePort SSO plugin
reads on Jellyfin's own host with `document.cookie` (Jellyfin keeps its session in its own `localStorage`, so the
plugin needs a script-readable value; the cookie can't be HttpOnly). Like every cookie HomePort shares, it needs
`HomePort__CookieDomain`.

- **Jellyfin behind the built-in gate** (its public address is a gated app on the default port, usually in open mode):
  HomePort's session never goes to Jellyfin's host. When a browser opens Jellyfin's web page without
  `jellyfin_credentials`, the gate makes a quick round trip to HomePort, which hands back the credentials of the
  person's sign-in (kept encrypted on HomePort's own host) as a host-only `jellyfin_credentials` on Jellyfin's host.
  Someone not signed in to HomePort comes straight back to Jellyfin's own sign-in, apps are never redirected, and a
  `jellyfin_credentials` the browser already has is kept. The gate takes the handed-over copy back once that HomePort
  session ends, someone else signs in to HomePort in that browser, or SSO is turned off
  ([gate.md](gate.md#jellyfins-hand-off)). Saving the Jellyfin settings reloads the
  gate, which needs to know Jellyfin's host.
- **Jellyfin reached directly** (no gate in front of it, or a gate app that isn't routed to yet): `jellyfin_credentials`
  is written on the cookie domain and HomePort's host at every sign-in, as Organizr does, whether or not Jellyfin also
  has a gate app. **The risk you accept:** any page on any sibling subdomain, and so any XSS in any app under that
  domain, can read the Jellyfin token. Put Jellyfin behind the gate and give the cookie a short *Shared cookie lifetime*
  if the other apps aren't all trusted; the other mitigations (a narrower cookie domain, and *Shared cookie lifetime*
  on the Jellyfin card, `cookieMinutes` in `sso.jellyfin`,
  which limits how long the cookie sits on the parent domain; it isn't a Jellyfin session timeout, since the plugin
  only checks the cookie when a Jellyfin page loads) are in
  [forward-auth.md](forward-auth.md#jellyfins-cookie-without-the-built-in-gate).

### Jellyfin versions

Checked against real servers (Jellyfin 10.8.13 and 12.4.0, December 2026):

- **Password sign-ins** work on both.
- **Single sign-on users** (Quick Connect approved with the API key) need **Jellyfin 10.9 or newer**. Jellyfin 10.8
  only approves a Quick Connect code for the account whose token asks, so it refuses HomePort's approval for someone
  else. The Jellyfin card's *Test saved settings* says so, and each such sign-in logs why Jellyfin (and Seerr, which
  goes through the same approval) was skipped. People can still sign in to Jellyfin themselves.
- **The HomePort SSO plugin** (and so the hand-off through the gate) is built for **Jellyfin 10.11 and newer**. On an
  older Jellyfin the install finds no release it can use and says so instead of only reporting Jellyfin's 404.

### The HomePort SSO plugin

The plugin is Josh's [jellyfin-plugin-homeport-sso](https://github.com/joshlove007/jellyfin-plugin-homeport-sso). It
was called **Organizr SSO** (repository `jellyfin-plugin-organizr-sso`) until 1.1.0.0, still works with Organizr, and
kept its GUID `00f007bb-3e0e-4c7b-a3b1-b7f1dd19e0c0`, so Jellyfin offers the renamed version as an update to an
existing install.

- **Install**: the *HomePort SSO plugin* box on the Jellyfin card (`POST /api/v2/sso/jellyfin/plugin`) adds the
  *Plugin repository* to Jellyfin if it isn't listed, installs the plugin and restarts Jellyfin unless someone is
  watching. The repository defaults to
  `https://raw.githubusercontent.com/joshlove007/jellyfin-plugin-homeport-sso/manifest/manifest.json`. A saved or
  imported `pluginRepository` that still names the old `jellyfin-plugin-organizr-sso` manifest is used as the new
  one.
- **Check** (`GET /api/v2/sso/jellyfin/plugin`) finds the plugin by its GUID, so an install that is still called
  Organizr SSO counts. The message uses the name Jellyfin reports (`Organizr SSO 1.0.0.0 is installed (Active)` until
  it updates); Organizr always says `Organizr SSO`. The repository HomePort adds is named `HomePort SSO`.
- **After the update** Jellyfin keeps the old `Organizr SSO_1.0.0.0` folder in its plugins directory, marked as
  superseded and no longer loaded, because it only cleans up old folders of a plugin with the same name. Delete it
  whenever you like. Jellyfin installs that list the old repository URL keep working while GitHub redirects it, but
  switch them to the new URL under **Dashboard → Plugins → Repositories**.

## Seerr with a linked Plex account

When Seerr SSO is on, Seerr uses Plex (its public settings say `mediaServerType` 1 and `initialized` true) and the
sign-in setting is `auto` or `local`, someone with a linked Plex token is signed in to Seerr with Seerr's Plex sign-in
(`POST /api/v1/auth/plex` with `{"authToken": <their token>}`, spec §7.3), whichever way they signed in to HomePort:
password, LDAP or OpenID Connect. Seerr checks the token with plex.tv itself. If Seerr refuses it, the fallback account
is used when one is set. People without a linked token get the password sign-in as before.

The token goes only to the Seerr URL the admin configured, from HomePort's server, never to the browser. HomePort doesn't
send it to a Seerr that hasn't finished its setup, because Seerr makes the first person who signs in with Plex there its
admin.
