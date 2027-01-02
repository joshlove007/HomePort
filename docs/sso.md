# Single sign-on into other apps

How HomePort signs people in to the apps behind its tabs. Signing in to HomePort itself (passwords, LDAP, OpenID
Connect) is in [spec/auth-and-sso.md](spec/auth-and-sso.md) §2 and §6; the identity provider extras HomePort adds on
top (signing-key pins, two-factor, signing out together, re-checks) are at the end of this page, under
[Signing in to HomePort with an identity provider](#signing-in-to-homeport-with-an-identity-provider). Setting up SHIP
as that provider is under [Sign in with SHIP](#sign-in-with-ship).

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
only ever continues to a page on HomePort (anything else, the API included, goes to `/`); the sign-in flows check the return URL as before.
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
  The gate's hand-off itself stays host-only. The web page may be under a base path such as `/jellyfin/web/`;
  plain HTTP LAN navigations also work when the browser omits Fetch Metadata.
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

The plugin is the owner's [jellyfin-plugin-homeport-sso](https://github.com/joshlove007/jellyfin-plugin-homeport-sso). It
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

## Sign in with SHIP

### Connect SHIP: one approval in each app

A SHIP that can connect in one go sets up its tab, signing in and its people together, with nothing to copy. SHIP
says in its Dock manifest whether it can, and only then HomePort shows **Connect SHIP**: in the tab editor once you entered
SHIP's address and chose **Docked**, and on **Set up SHIP sign-in** after **Check SHIP**. With any other SHIP, use the steps further down.

1. Check SHIP's address, leave **Everything in HomePort** and **People and groups** ticked or not, and press
   **Continue to SHIP**. HomePort asks you to confirm it's you.
2. SHIP's own page opens. A SHIP admin chooses **Allow** there.
3. You come back to HomePort, which finishes by itself and shows three results: SHIP in HomePort, sign in with SHIP, and
   people and groups. Each stands alone: what works stays when another one doesn't. **Try again** repeats only what
   HomePort can do by itself; **Ask SHIP again** needs a new Allow.
4. **Link my account to SHIP** links your own account, and **See who changes** shows what following SHIP's people would do.
   Nothing about people changes before you turn that on there.

It needs https on both sides, two names under one domain of your own (`home.example.com` and `ship.example.com`), and
HomePort open at its public address. HomePort connects to one SHIP at a time. Nobody becomes an Admin or Co-Admin by
connecting: group mappings that would do that are held back. HomePort shows each one with the people in the group, on the
result page, under Groups and on the SHIP and single sign-on pages, and it counts only once you tick it and choose **Allow**.
Changing the mapping or saving the provider doesn't let it go, and a new mapping for the same group written another way
(`/Crew` next to `Crew`) is held back too, also when an import from Organizr brings it: its report names it. Someone whose group both the held-back mapping and another one find gets nothing
through the other one either until you allow it. Until then it gives nobody its level, and whoever is an
Admin or Co-Admin already stays what they are. HomePort needs SHIP's people for that list, so connect with **People and
groups**. Your other ways to sign in stay as they are.

For now every such mapping stays held back, and the page says why: SHIP's list has each group's name, but not the text it
sends for the group at sign-in, which can also be the group's path in the directory. HomePort doesn't guess who is meant. A
later SHIP will say it. Until then, give people their level under Users, or take people from SHIP and choose the group
there. It also stays held back when HomePort reads groups from another claim than `groups`.

A held-back mapping belongs to the SHIP you connected. It stays with a new client at the same SHIP. When you
point the provider at another address, HomePort names the groups and the level each gives, and asks whether they may count
there. Only what it named counts after your yes. A held-back name that no mapping uses any more is forgotten then. If the address was changed another way, the button next to the mapping asks.
If someone changes the settings behind that question before your yes, such as whether people's groups are updated at
sign-in, nothing is saved and HomePort asks again.

When HomePort is shown inside another page, **Connect SHIP** goes on in a tab of its own, because SHIP's approval has to be
there.

The approval holds for 2 minutes and works once. HomePort's server must be able to open SHIP's address, on your
home network or outside, and not through a redirect to another address. When another
SHIP answers, when SHIP's answer doesn't match what HomePort asked for, or when SHIP says the approval was used before,
HomePort connects nothing, docking included. Start again then. A SHIP tab you had before stays. The first and the last
also raise a security alert. An answer HomePort can't read in full counts as one that doesn't match. After another refusal,
or an answer that got lost, docking goes on. If HomePort itself fails while it saves sign-in, **Try again** repeats only
that, and nobody has to allow anything again. If it lost SHIP's answer, that counts as an answer that got lost. When SHIP's
sign-in details aren't complete, the page says what's missing, docking goes on, and **Try again** reads only them again.
If they name another address by then, or none, HomePort throws the secret away, doesn't set up sign-in, and raises a
security alert. The SHIP tab stays as an ordinary docked app. When this attempt added it, and nobody changed it since,
**Remove this tab** on the page deletes it, as **Delete** under Tabs does.

Only SHIP can be connected here. For another app's address the page says that it isn't a SHIP, and asks it for nothing more.

While HomePort can't read settings that connecting goes by, such as single sign-on, what's saved about following SHIP, which
apps are docked, the gate, or recovery and sign-up, **Connect SHIP** changes nothing and says which of them it is. When that
happens halfway, **Try again** goes on once they're repaired. If HomePort noticed before it asked SHIP for the sign-in
details, **Try again** only docks SHIP, and sign-in needs a new **Allow** (**Ask SHIP again**).

Connecting again repairs a SHIP sign-in whose secret is missing or refused. For the same SHIP and the same client, the group
mappings you had count again as they did before, and the page names each one that gives Admin or Co-Admin, with the people in
it when HomePort can tell. A mapping that was held back stays held back.

If HomePort's public address changes in between, SHIP's admin has to allow it again. When signing in with SHIP works
already, HomePort keeps it as it is, unless you ask for a new one. A new one means a new secret in SHIP, so the old one stops. If that goes wrong halfway, signing in with SHIP may
stop until you connect again. Other ways to sign in aren't affected.

When SHIP later refuses the secret it gave, because somebody changed or removed HomePort there, you get one security alert
and an entry in the audit log (`oidc.connect-secret-refused`). Connect SHIP again to fix it. Nobody's account or level changes, and
a SHIP that's only away or busy doesn't alert. A client secret you entered yourself has no such alert. When HomePort can't read the
secret it stored, for example after a restore, it asks SHIP nothing and says so itself. Connecting again fixes that too.

**To undo it,** there's no single button yet. The result page lists these steps too, under **How to undo this**, and only the ones
there's something to undo for:

1. Make sure an Admin can sign in without SHIP, for example with the
   Local account (**Admin → Sign-in → Single sign-on → Local account**). HomePort refuses to turn SHIP's sign-in off when no Admin
   could sign in any more.
2. If HomePort follows SHIP's people, choose **Turn off** under **Users and groups from SHIP**. **Put back as before** also
   undoes what following changed about people.
3. On SHIP's page under **Single sign-on**, switch off **Show this provider on the sign-in page** and save. Whoever only has SHIP
   to sign in with can't get in any more.
4. Under **Tabs**, choose **Delete…** in the menu of SHIP's tab.

SHIP keeps its side until an admin removes HomePort there.

### Set it up by hand

SHIP 1.4 and later is an OpenID Connect provider ([SHIP's guide](https://github.com/joshlove007/SHIP/blob/main/docs/oidc-provider.md);
it needs the SHIP broker). **Admin → Sign-in → Single sign-on → SHIP → Set up SHIP sign-in** sets HomePort up from
SHIP's address:

1. **Where SHIP is.** Filled in from what HomePort already knows: the password portal (when it's SHIP), a docked SHIP
   tab or the SHIP widget. **Check SHIP** reads `<address>/.well-known/openid-configuration` and compares SHIP's issuer
   with the address, which must be the same.
2. **Register HomePort in SHIP**, under **Settings, Apps (sign in with SHIP)**: set the issuer if the provider is off,
   then add an app with client ID `homeport`, the redirect URI the page shows
   (`https://<homeport>/api/v2/oidc/ship/callback`), **Who may sign in**, the **Scopes** `openid`, `profile` and `email`
   and, to use group mappings, `groups` with **Groups the app may see** (SHIP requires it with `groups`; list the groups
   your mappings use). Tick **Home portal**, save, and use **New secret** to get the client secret.
3. **Paste the client ID and secret** and turn it on. This also switches single sign-on on. SHIP gets its own provider
   entry (`oidc.ship`); everything else is on that provider's page, as for any provider.

The setup page also offers, both on for a new setup:

- **Link people to the HomePort account with their user name** (`trustUsernames`). SHIP's user names are your
  directory's, so family members land in the account they already have on their first sign-in. Turn it off if SHIP lets
  people register themselves. Only accounts whose name HomePort trusts (directory, import, admin-made) are linked, and
  never Admins or Co-Admins unless the provider may link them (below).
- **Admins and Co-Admins need a second step** (`twoFactor: admins`, with `twoFactorAcr: mfa`, which HomePort asks SHIP
  for).

On the sign-in page, **Sign in with SHIP** is the first, filled button. With the default layout (single sign-on first)
the password form is behind a link below it; with **Password form first** SHIP's button is below the form. Password
sign-in always stays available, also at `/signin#local`.

**Link your own account.** Admin accounts are linked automatically only when the provider has **Link Admin and Co-Admin
accounts automatically** turned on (below). Otherwise sign in as you do today, then use **Link my account to SHIP** on
Admin → Single sign-on (or on the setup page right after turning it on).

**Anyone can link their own**, with any provider that's on: *Account > Security > Linked sign-ins* shows what's linked,
with **Link my account** and **Unlink**. The buttons on the admin pages lead there too.

- **Everybody confirms it's them first**, since a linked sign-in keeps working after a password change: with their
  HomePort two-factor code, or their password (HomePort's or the directory's), or a fresh sign-in at a provider that was
  linked before this session. An Admin or Co-Admin whose single sign-on confirms sensitive actions needs that, with its
  second step, or a HomePort code; a password alone isn't enough. Someone with none of these (Plex only) signs out and in
  again and has 10 minutes. A code or a fresh sign-in at a provider counts for one
  link or unlink. **Confirm it's you** (Admin > Sign-in) doesn't turn this off, and its hours don't count here.
- **HomePort asks the provider which account to use** (`prompt=select_account`, else `login`) and then shows the name and
  address it found. Nothing is linked before **Link this account**. A provider may ignore the prompt and use the account
  the browser is signed in with; then cancel, sign out there and start again.
- **The owner gets an email** about each new link, also one HomePort made by itself on a first sign-in, when email is set
  up. It's in the audit log as `oidc.link`, and for an Admin or Co-Admin it raises a security alert. The link that
  everybody's first sign-in makes while HomePort [follows SHIP](#users-and-groups-from-ship) is only in the audit log.
- **Unlinking ends the sessions signed in with it**, this one too if it was. The page says how many before the click. It's
  refused when it's the person's only way to sign in, and HomePort doesn't link an unlinked sign-in again by itself.
- **After a password change or reset** linked sign-ins stay. HomePort lists them and says how to remove them: to the
  person, to an Admin in *Reset password* (with a button that removes them), and in the output of `admin set-password`.

**Linking admins automatically** (`linkAdmins`, any provider, off by default, Admins only). With it on, an Admin or
Co-Admin's first sign-in with that provider links the account matched like anyone's (a trusted user name, or a verified
email on exactly one account whose names HomePort trusts), even when the account already uses another provider. The link
is saved only once any second step passes, and an admin with a HomePort two-factor code is asked for it on that sign-in
unless the provider proved a second step. Turning
it on raises a security alert, and each such link is in the audit log. Whoever controls a matching account at the
provider then gets that admin account, so leave it off where people can register themselves.

**Using HomePort counts as using SHIP.** SHIP signs people out after a while without use (30 minutes by default). When
somebody who signed in with SHIP clicks or types in HomePort, HomePort tells SHIP so, at most once a minute, and that
wait starts again. There's nothing to turn on in HomePort; an admin turns on **Keep SHIP sign-ins alive while people
use this app** for the HomePort app in SHIP, under **Settings, Apps (sign in with SHIP)**, and SHIP's page under
Single sign-on says whether it's on. An open page that nobody touches doesn't count, nor does anything on the lock
screen. After SHIP's address or the client ID changes, it starts again for each person at their next sign-in. SHIP
still ends the session at its full length (8 hours by default), and sensitive changes still ask to confirm.

**Already set up by hand?** A provider (usually *Other OpenID Connect*) whose discovery URL is on SHIP's address, or
that's named SHIP, is recognised: the SHIP card shows it, its button becomes *Sign in with SHIP* (unless you named it
something else) and comes first, and its links and redirect URI stay as they are. The setup page doesn't make a second
one.

## Users and groups from SHIP

**Admin → Single sign-on → Users and groups from SHIP** (Admins only) lets SHIP manage people and groups, and HomePort
follows. It's off until an Admin turns it on, and nothing changes before that. You can turn it off again.

### Turn it on

![The checklist before HomePort follows SHIP](screenshots/admin-ship-checklist-light.png)

The page shows what's left to do, with a button for each step:

1. **Sign in with SHIP.** Set up SHIP sign-in (above).
2. **SHIP shares its people with HomePort.** In SHIP, open **Settings, Apps** and turn on **Directory feed (read-only)**
   for the HomePort app. HomePort uses the same client ID and secret as for sign-in.
3. **Choose which group gives which level.** When someone is in several, the best level counts, and groups inside groups
   count too. HomePort suggests groups with obvious names, but never one for Admins. The page warns when a group holds
   everybody or nearly everybody, as Domain Users does. Never use such a group for Admin or Co-Admin.
4. **Make the Local account.** It's the way in when SHIP is down: it signs in at `/signin/local` with its own password
   and a code. SHIP never changes it.
5. **Sort out who can't be matched,** and tick the Admins and Co-Admins that are only matched by user name. The page shows
   what HomePort knows about the account and what SHIP knows about the person.
6. **At least one Admin can sign in with SHIP.** Somebody who is locked or disabled doesn't count. The page names every
   Admin who would stop being one. If you're locked in SHIP yourself, it warns you, and you tick that you know.

Accounts that are blocked when you turn it on **stay blocked**, whatever blocked them. The page names the ones SHIP would
let in, and you tick who may come back.

**For you** on that page says whether you stay signed in and how you sign in next time. If you've never signed in with
SHIP, **Link my account to SHIP** tries it out first.

Then read through **What would change** and choose **Turn on**. Right above the last button you see once more who loses
access, who gets another level and who is new. HomePort makes a backup, reads SHIP once more and checks everything again.
If anything is different from what you saw, or something goes wrong, nothing changes. It can't be turned on while an
import from Organizr runs.

Everybody who isn't signed in with SHIP has to sign in again. Only the Local account and the Admin who turns it on stay
signed in, the Admin for a day at most.

### While it's on

HomePort reads SHIP every minute, when somebody signs in, and when you come back from
[SHIP's pages](#ships-pages-and-cards-in-homeport). New people get an account, and levels, names and
email addresses follow. People who have no access any more are disabled, never deleted, and their sessions, API tokens
and open connections stop. HomePort passwords no longer work, except for the Local account.

**When many people lose something,** that looks like a mistake in SHIP, so the changes wait for an Admin, with an alert.
That happens with more than:

| Within | People who lose access or a level | Or this share of the accounts, if that's more |
| --- | --- | --- |
| an hour | 2 | a fifth |
| a day | 4 | a third |
| a week | 8 | half |

The last Admin from SHIP never stops being one without an Admin's yes either. Each change waits on its own under
**Waiting for you** and never holds up later ones. If it was a mistake, put it right in SHIP, and it leaves the list.

- Somebody **disabled or deleted in SHIP** is out at once, also while the change waits.
- Everybody else who waits keeps what they have. That includes people SHIP **no longer shares** with HomePort, because one
  wrong choice in SHIP would otherwise shut everybody out. To shut somebody out at once, disable them in SHIP.

**Somebody who was shut out and comes back** gets what SHIP gives them now, not what they had.

**An account you disable by hand** stays disabled, whatever SHIP says. When SHIP disables or deletes them too, their
sessions end, and it can only be enabled again once SHIP lets them in. **Enabling** goes by what SHIP last said, and says no,
with the reason, when that isn't clear: SHIP gives them no access, only the user name ties them to somebody there, or a
linked group is missing. They sign in again, with SHIP's level if it's lower now. A better level and new names come with the
next read. **An old account that was nobody's in SHIP** may
have been somebody else's, so when somebody with the same user name appears there, an Admin has to say that it's the same
person. Until then nobody gets in with it. **A disabled account** that only its user name ties to somebody in SHIP is
listed there too. Ticking it only links the two: it stays disabled, with the level it has, until you enable it. A
tick stands for the account and the SHIP person shown with it. When somebody on the list changed in SHIP meanwhile, HomePort
asks you to look again.

### SHIP's pages and cards in HomePort

While HomePort takes its people from SHIP, **Admin → Users** and **Admin → Groups** stay the place to look, and what you
do there happens in SHIP:

- Click a person to reset their password, disable, enable or unlock them, or reset their authenticator, in SHIP's own
  card right on the page. The menu has the same. This needs SHIP docked with its **User editor card**.
- SHIP and HomePort each have a lock of their own. The menu's **Unlock…** takes away SHIP's, and **Unlock in HomePort…** and
  **Enable in HomePort…** take away what an Admin set in HomePort; they show only when there's something to take away.
  Without SHIP the menu has them too, as **Unlock…** and **Enable…**. Somebody SHIP gives no
  access, or no clear answer about, can't be enabled in HomePort, whichever of the two disabled them first, and also not
  while SHIP is down. The menu says why.
- Press a SHIP group's name to see it in SHIP's card. This needs the **Group editor card** (SHIP 1.5.5 or newer).
- **Edit**, **Add user**, a group's **Edit and members** and **Add a group of people** open SHIP's own page in its tab, with
  a way back to the same place in the list. When SHIP isn't docked they open SHIP's address in a new window.
- People in SHIP who have no HomePort account are listed below the accounts (**People without a HomePort account**), and
  SHIP's groups with their members below HomePort's own (**Groups of people**).
- Somebody without these buttons gets a quiet line instead that says where it's done, and what to do to get them.
- Everybody's own **Account** page shows SHIP's profile and password cards, always with a link to the whole page (**View
  your full profile**, **Open the full password page**). When SHIP's admin hasn't allowed **Account and password pages**
  in HomePort, passwords are changed in SHIP's own window.

When you come back, HomePort asks SHIP again at once and once more after about 10 seconds, because SHIP keeps an answer
for that long. You only see **Checking for changes** when SHIP takes longer than a second to answer. A newer SHIP that
may tell HomePort about changes (**News of changes** when you dock it) makes HomePort ask right after something was
saved there. While SHIP can't be reached the lists stay as they were, and HomePort tries again after longer and longer
waits, or when an admin comes back to the page. The reason is above the list until a read works again (on a phone,
**More** shows all of it).

Who sees what:

| | People without an account, SHIP's groups and members | SHIP's buttons |
| --- | --- | --- |
| HomePort Admin | Yes | When SHIP calls them an admin |
| Co-Admin whom SHIP calls an admin | Yes | Yes |
| Any other Co-Admin | No, only HomePort's own accounts and groups | No |

SHIP says who its admins are when they sign in, and only the SHIP that HomePort follows counts. If you just became one, or
HomePort was just switched to SHIP, sign in with SHIP again. Somebody who stops being one in SHIP keeps this view until
HomePort checks their sign-in again or they sign in again. They can't change anything with it: SHIP checks everybody
itself.

When SHIP is docked, its buttons are only for people who can open its tab. When it isn't, the buttons can take a moment to
appear after HomePort has started, because the page doesn't wait for SHIP. An older SHIP says less about its pages, and
HomePort then leaves those buttons out. If SHIP was docked before it had these pages, open its tab in **Admin → Tabs** and press **Check for updates**.

### Turn it off

HomePort manages its own people again, and HomePort passwords work again. Choose what happens to the accounts:

- **Keep everyone as they are now.** Accounts that came from SHIP have no password, so they keep signing in with SHIP.
- **Put back as before.** Levels, names and accounts go back to what they were, and accounts that came from SHIP are
  disabled. The page lists all of it first. People SHIP disabled stay disabled unless you tick them.

Single sign-on's own group mappings count again from then on. When they give people admin rights, HomePort says who and asks first.

If you turn it on again, whoever was blocked only by "Put back as before" is listed separately, with one button that ticks
them all.

### How it works

**Who is who.** An account that has signed in with SHIP, or that came from the same directory, is matched by its id
there, also when SHIP's address has changed since. Any other account is matched by its user name, if HomePort trusts
that name. Admins and Co-Admins matched that way are marked, so you can check them. A matching email address is only a
hint. If SHIP gives an old user name to somebody new, the preview shows it as something to sort out, and the new
person never gets the old account. If none of the ids HomePort knows is in SHIP's answer, SHIP is probably connected
to a different directory, and the page says so.

**What SHIP decides.** Someone disabled in SHIP loses access; a lockout there only blocks new sign-ins. Someone in none
of the linked groups gets no access, shown as **Not in a linked group**. A user name changed in SHIP
changes in HomePort too, so apps that know people by user name may see a new person. If somebody else in HomePort
already has the new name, or it's longer than 100 characters, the old one stays and the preview shows it as something
to sort out. That only stops the rename: someone who is disabled in SHIP or loses a level still does. The same goes
for an account that's tied to two people: it never keeps more than the better of the two would have.

**The list** starts with what matters most: people who would lose access or get a lower level, then new Admins and
Co-Admins, Admins and Co-Admins matched by user name, blocked accounts with the same user name as somebody in SHIP,
and what needs sorting out. Search finds people by
their name in HomePort and in SHIP.

**When a group is missing.** If SHIP no longer lists a level's group, or a group that was inside it when you saved the
levels, the page says so. People who could lose a level because of that are shown under **Can't tell yet** and keep
it. Fix the group in SHIP, or tick that you took it out on purpose and save. The tick only covers the groups it names:
if another one goes missing before you save, you have to look again. HomePort only knows about groups that were inside
when you last saved.

**Service accounts.** If SHIP lets everyone use HomePort, that includes service accounts (older SHIPs also send Windows'
own Administrator and Guest). Anyone new without an email address is listed first and marked, so you can spot them. To
keep them out, take them out of the linked groups in SHIP.

**Older versions of SHIP** can leave people out without saying so, when a group in SHIP's settings for HomePort was
renamed. The page says when SHIP needs an update for that.

**When SHIP can't be read,** can't find one of the groups in its settings for HomePort, or its answer is incomplete,
HomePort throws the whole answer away, says what to fix and which person or group it's about, and keeps what it knew.
Nobody loses access because of it. After 15 minutes there's an alert. If something changes while HomePort is reading, it
reads again, up to three times.

**What's different while HomePort follows SHIP:**

- People sign in with SHIP only. HomePort passwords, the directory and other providers are refused, on the sign-in page
  and in `POST /api/v2/login`. Apps that send HomePort a password, or that HomePort signs people in to with the password
  they typed, stop working for them. The Local account keeps its own page.
- SHIP's id decides whose account it is, never a name, an email address or a group in the sign-in. HomePort asks SHIP
  for news first, so a new person gets in at once. If SHIP doesn't answer, or HomePort can't use or save the answer, the
  last good copy decides. Before there is one, only the Local account gets in. An account that's tied to two people
  signs neither in until an Admin sorts it out.
- Only the SHIP at the saved address counts, compared exactly. A provider that's called SHIP but has another address
  signs nobody in, and neither does its second step count. Sessions from another provider end when it's turned on.
- A second step done at SHIP is enough, so HomePort's own code isn't asked as well, whatever **Trust the provider's
  two-factor** says. When somebody needs one and SHIP didn't confirm it, whoever has a HomePort code is asked for that.
  Somebody who lost their authenticator app can choose **Use SHIP's second step instead** there: SHIP asks them to sign
  in again with it, and only that same person with a second step gets in. Everybody else goes back to SHIP once. HomePort always asks SHIP for `mfa`, its own word, whatever acr value is saved.
  Somebody who has no second step in SHIP either gets a page with two buttons: **Set it up in SHIP** opens their profile
  on SHIP's saved address in a new tab (by itself, so "Always open SHIP inside HomePort" doesn't send them back), and
  **Sign in again** goes on to the page they were after.
- When SHIP can't be reached, can't reach its directory or doesn't accept HomePort, the page says so and links to the
  Local account.
- A SHIP that's too old can't be asked for a second step (`mfa` isn't in its `acr_values_supported`). The checklist then
  names everybody who needs one and has no HomePort code. If that leaves no Admin who gets in, it can't be turned on.
- When single sign-on or the SHIP provider is switched off, only the Local account gets in, and **Users** says so.
- *Account > Security > Linked sign-ins* only offers that SHIP. Confirming it's you there takes a HomePort code or a fresh
  sign-in with SHIP, not a password or another provider. A link by hand is checked against SHIP's ids when SHIP answers
  and again when it's saved.
- The commands go by the same rules: `list-admins` and `unlink` count SHIP as the way in, `link-oidc` refuses a second
  account for a person, and `create-admin` is refused. To get in without SHIP, use the Local account.
- User name, display name, email address and level are read-only in HomePort, on its pages and in its APIs. Other email
  addresses, the profile picture and blocking somebody by hand still work here.
- Adding users, invites, self-registration, password reset by email and importing are off, and links already sent don't
  work. What was set up for them is kept. An account SHIP blocks can't be turned on here, and somebody SHIP still gives
  access can't be deleted here. API tokens keep working while their owner is an active Admin.

The page also lists what would stop working, such as signing in with a HomePort password and API tokens whose owner
would no longer be an Admin. Saving the levels writes each level and its group, before and after, to the audit log.

### The Local account

One emergency Admin that can always sign in, also when SHIP is down or set up wrong. Set it up under **Admin → Single
sign-on → Local account** (Admins only): pick a user name nobody has in SHIP, a password, and scan the code with an
authenticator app. Keep the recovery codes and the address somewhere you can reach without HomePort. The page says how
many codes are left, and makes new ones once you confirm it's you; the password and the authenticator stay.

- It signs in only at `/signin/local`, with the password and a code together. Everywhere else its name is unknown:
  the normal sign-in page, the API, the directory, single sign-on and password reset by email.
- Every sign-in sends a security alert, whatever the alert switches say. So does a right password with a code that's wrong or was used already.
- Each address gets 10 tries in 15 minutes. The account itself is never locked, since anyone could then shut it out;
  tries only get a few seconds slower while they keep failing. Too many wrong codes after the right password do pause
  it, for up to 15 minutes, but that takes knowing the password. Setting it up again ends that pause.
- Nobody can disable, lock or demote it, link it to anything, or turn off its two-factor sign-in. Its user name and
  password can't be changed on the Users page or through the API. An Admin can set it up again or delete it on its own
  page, after confirming it's them. Signed in with it, you can also change its password on **Account → Security**, with
  the current one. Each of these sends a security alert, whatever the alert switches say.
- Lost the phone or the password? **Set it up again** on the same page, or run
  [`admin local-account`](admin-cli.md#commands) on the server when nobody can sign in.

## Signing in to HomePort with an identity provider

These settings are per provider, on the provider's admin page (**Admin → Sign-in → Single sign-on → the provider**).
Every one of them is off, or keeps today's behaviour, until an Admin changes it, and none needs anything special from
the provider beyond standard OpenID Connect. They work with Microsoft Entra ID, Synology SSO Server, Authentik,
Keycloak and any other provider that follows the standards. All of them are stored in the provider's settings section
(`oidc.<id>`, for example `oidc.keycloak`): `pinnedKeys`, `twoFactor`, `trustProviderTwoFactor`, `twoFactorAcr`, `signOutAtProvider`,
`backChannelLogout`, `frontChannelLogout` and `recheckHours`.

### The last way in stays

HomePort doesn't save a change to single sign-on, a provider, the directory or how passwords are checked when no Admin could sign in
after it, while one could before. That goes for the pages and for `PUT /api/v2/config`. Set up
[the Local account](#the-local-account) first, or give an Admin another way in that stays on.

Only what HomePort knows itself counts: accounts that aren't locked or disabled, with a password (and a code they can
still give, if two-factor sign-in is on), a directory link while the directory is used, or a link to a provider that's on and
completely set up. It never asks the provider or the directory, so an outage doesn't stop you from repairing the settings.
It also can't see a wrong address or client id: test those before you turn the other ways off.

#### When stored settings can't be read

After an edit of the database by hand, say. Text that isn't JSON can't be read, and neither can an empty value (`null` or `{}`), a `null` where a value must be, or a word HomePort doesn't know for how passwords are checked or who needs a second step. Settings from an older HomePort, an import or the config API may lack fields; those have their defaults. While the directory is off, any word for how passwords are checked will do: HomePort checks its own.

HomePort then uses strict settings for that part and writes which one to its log. Who still gets in depends on the part:

| Settings that can't be read | Who still gets in |
| --- | --- |
| The directory (`ldap`) | With a password one way only: the [Local account](#the-local-account), at `/signin/local`. Without one, the Admins with a HomePort password of their own, so not one known to be the directory's. Everybody else reads that an admin has to repair the settings. Single sign-on goes on working. |
| Taking people from SHIP (`shipDirectory`) | Only the Local account. Nobody's level changes, and nobody is enabled or added. Following SHIP needs a Local account, which can't be deleted meanwhile, so without one HomePort can't have followed it and everybody signs in as usual. |
| Single sign-on, or one provider (`oidc`, `oidc.<provider>`) | Everybody with a HomePort or directory password. That provider is off, and still counts as the second step of the people linked to it, also when only whether it's on is missing. |
| "Confirm it's you" (`stepup`) | Everybody. Every sensitive change asks, and single sign-on's second step counts. |
| Password reset and registration (`signin.selfservice`), email (`mail`) | Everybody. Reset by email and registration are off. |
| The Sign-in page's other settings | Everybody. |
| Plex, Jellyfin or Seerr sign-on (`sso.plex`, `sso.jellyfin`, `sso.seerr`) | Everybody. That app's sign-on is off, so people sign in there themselves. |
| The portal (`portal`) | Everybody. Only the tabs' own addresses can be shown in a frame, and apps set to **Compatible** are opened as **Strict**: no new windows, downloads, alert boxes, clipboard or leaving HomePort. Docked apps and tabs set to Recommended, Strict or Custom open as usual. |

**To repair them**, sign in (if you still are, stay signed in until it's done) and open that settings page: Sign-in (the directory is there too), Single sign-on, the provider's page, Email, Password reset, Portal settings or App sign-on. A bar says that they can't be read and names them, and **Save** works without changing anything. Check everything first: the page shows what could still be read and strict settings for the rest, also for what's missing. A provider is shown as off when anything but its name or the secret's expiry date is gone, and so is single sign-on as a whole when it's how people get their group: switch it on once you've checked it, which the bar says too. A repair of the directory, single sign-on or a provider always leaves an Admin who can sign in: otherwise it isn't saved, and the page says to switch on what your Admins sign in with, or to set up the [Local account](#the-local-account) first. When both single sign-on and its provider have to be repaired, either page can go first. When it's the directory and single sign-on, start with the one your Admins use. A provider that couldn't be read may ask everybody for a second step again, so choose there who needs one. The accounts from the directory stay linked to it when the repair gives it another port or other TLS. With other servers or another base DN it may be another directory, where the same names are other people, so nobody is moved there and the page says so: Admins and Co-Admins can't sign in with it, and when nobody else could repair it either, it isn't saved. If the directory has really moved, save it with the address it had first, and change it after that. LDAPS is switched on when nobody can tell whether the directory's connection was encrypted, and the bar says so. What a page doesn't show is kept too. Each repair is in the audit log (`settings.repair`), with the names of what couldn't be read. Jellyfin and Seerr sign-on have a button **Set it up again** instead, which starts the same way. A saved key or password is only kept when everything that says where and how it's sent could be read and is still the same. Otherwise type it again, also with the same address. For Jellyfin and Seerr that clears the address too. Only Admins can do any of this; a Co-Admin is told that one has to. On the Sign-in page, choose again how passwords are checked if there's no Local account: with "directory only" and no server nobody could sign in, so that isn't saved. Until an Admin has done this, a Co-Admin's changes there and the config API's are refused. When the
directory groups can't be read either, set them again on **Directory groups** first; the bar says so. Until then the directory signs in nobody they don't name, and a default group of Admin or Co-Admin doesn't count (single sign-on's doesn't either, when its mappings can't be read), and the Sign-in page isn't saved while that would leave no Admin a way in. Nobody is signed out over it. For any of them, and for the parts without a page here, restoring a backup from before works too and keeps everything. A backup with settings that can't be read isn't restored, and an Organizr import leaves such settings as they are, whichever part they belong to, with the passwords and keys that go with them. It says so in its check and report. The config API leaves the sign-in settings, email and the portal alone too. Anything else an Admin can repair with it, when all of that part can be read afterwards; otherwise it answers `409`. That goes for every page too: only an Admin writes over settings that can't be read, never a Co-Admin or a limited API token, and the audit log says so. Send the key or password again when the address is what couldn't be read.
When nobody can sign in, [`admin local-account`](admin-cli.md#commands) on the server makes the Local account.

### Signing-key pins

HomePort checks every ID token's signature against the keys the provider publishes (its `jwks_uri`). For Entra ID set
up by tenant id, HomePort adds `?appid=<client id>` to Microsoft's discovery address, so an app with its own signing key
(claims mapping or a custom certificate) checks too. A **Discovery URL** you type yourself is used as it is. If the provider's
website were taken over, it could publish a key of its own and sign tokens for anyone. Pinning closes that gap:

- The **Signing keys** card lists each key the provider publishes now: its key id, algorithm and RFC 7638 thumbprint
  (SHA-256, base64url), each with **Pin**. Compare the thumbprint with the one the provider shows before pinning.
- With one or more keys pinned, HomePort only checks signatures with those keys. A token signed by any other key is
  refused, even when the provider's key list names it. Logout tokens (below) follow the same pins.
- With pins, HomePort also stops asking the provider's userinfo endpoint and reads names, email and groups from the
  signed ID token alone, since a userinfo answer isn't signed. Make sure the provider puts the claims you map (groups,
  `email`, `preferred_username`) in the ID token. The exceptions are Microsoft Entra ID's group overage (too many
  groups for the token) and, when other addresses are read, its `otherMails`: those come from Microsoft Graph, whose
  address is fixed in HomePort (`https://graph.microsoft.com`) rather than read from the provider's website, so a
  taken-over discovery document can't redirect them.
- For Entra, **Use only the signed ID token (never ask Microsoft Graph)** removes those exceptions too: other addresses
  come from the token's claims like any provider's, and someone whose token reports a group overage can't sign in
  (their groups can't be known). Set the app registration's token configuration to send only *Groups assigned to the
  application* so the token always lists them. Off by default.
- Several keys can be pinned, for rotation. When the provider publishes a key that isn't pinned, the card warns: *Your
  provider announced a new key: pin it before it starts signing.* Pin the new key, and remove the old pin once the
  provider has stopped using it. A key the provider shows you before publishing it can be pinned by typing its
  thumbprint.
- The thumbprint is always computed from the key that checks the signature. A published key whose certificate (`x5c`)
  holds a different key than its `n` and `e` can't be pinned.
- If the provider switches to a key nobody pinned, sign-ins with it fail with a message that says so. Sign in with a
  password (local or LDAP) and pin the new key. An empty list (the default) accepts any key the provider publishes, as
  before.

### Two-factor from the provider

HomePort records how the provider says someone signed in. Each single sign-on session stores the ID token's `amr`
(RFC 8176 methods), `acr`, `auth_time` and the provider's session id `sid` (one longer than 200 characters as
`sha256:` and its hash, which logout requests are matched against too).

The second step counts as proved when `amr` contains `mfa`, or a password (`pwd`) together with `otp`, `hwk`, `swk`,
`fido` or `sms`, or when `acr` equals the **acr value that means multi-factor** set on the page (optional).

**Two-factor from this provider** can be:

- **Not required** (the default);
- **Required for Admins and Co-Admins**;
- **Required for everyone**.

"Admins" means the HomePort group the person lands in after group mapping, so someone mapped into Admins by a group
claim is held to the admin rule at that very sign-in (the last active Admin, whom a mapping never moves, stays an
Admin for this too). The new group is only saved once the sign-in has passed its second step, so a refused sign-in
leaves the account, and its other sessions, where they were. Likewise a first sign-in makes its new account only once
it has passed its second step: one refused or sent back to the provider leaves no account behind (the audit log's
`signin.oidc-refused` then says no account was made). When the second step is required and wasn't proved:

1. If an acr value is set (and the provider's discovery document doesn't rule it out), HomePort asks the provider once
   more with `acr_values` and `prompt=login` (left out when the provider's `prompt_values_supported` lacks `login`).
2. Otherwise, or if the second answer still proves nothing, HomePort asks for the person's own HomePort two-factor code
   if they set one up (Account › Security).
3. Otherwise the sign-in is refused with a message saying what to do, with a link to SHIP's security page when it was
   SHIP. No session is created. The audit log records
   `signin.oidc-refused`.

**Trust the provider's two-factor** (on by default): when the provider proved a second step, HomePort doesn't ask for
its own code for that sign-in. When it's off, only HomePort's own code counts, and people who set one up are asked for
it after every sign-in with that provider. Before this setting existed, HomePort never asked for its own code after a
single sign-on; with the defaults it still doesn't.

**With another address, tenant or client** for a provider, HomePort switches off what you trusted the old one with: this
switch, linking admins automatically, linking people by user name, and the `acr` value that means multi-factor (SHIP's `mfa`
stays). The page says so before and after saving; a change through `PUT /api/v2/config` names it in the audit log, and an Organizr
import in its report. Turn them on again if you trust the new one too. Pinned keys stay. Another way
to write the same address isn't a move, and neither is a first setup, from no address or no client ID. When that
second step is the only thing that lets any Admin in, the move is refused until there's another way, such as the Local account.
Somebody who is halfway through signing in when it changes signs in again.

When the provider did the second step, **Account › Security** says *Two-step verification: done at {provider}* for
that session.

A link to a provider only counts as a way into the account (when removing another link, a password or the directory
link would leave none) while its two-factor rule can be met for the account's group: nothing is required, the person
has a HomePort two-factor code, or the provider's own second step is trusted and it has proved one for this person
before (a session of theirs says so).

Provider notes:

- **Microsoft Entra ID** puts `mfa` in `amr` once the person did multi-factor authentication. For v2.0 app
  registrations, add `amr` (and `auth_time`) as optional claims of the ID token under **Token configuration**. Entra
  doesn't take `acr_values`, so leave the acr value empty and require MFA with Conditional Access: with **Required**,
  sign-ins that come back without `mfa` then fall back to HomePort's code or are refused.
- **Synology SSO Server**: its public documentation doesn't say whether it reports `amr` or `acr`. Check the claims
  of one of its ID tokens before choosing **Required**; without them, people are asked for their HomePort code, or
  refused if they have none.
- **Keycloak**, **Authentik** and similar providers can report `acr` and `amr`, depending on their version and
  configuration (claim mappers, authentication flows). Set the acr value your multi-factor flow reports, if any.

## Confirming sensitive actions

**Admin > Sign-in > Confirm it's you** (Admins only) decides when HomePort asks a signed-in Admin or Co-Admin to confirm
it's them. It's one setting for the whole install:

- **Confirm it's you before sensitive changes** (on by default). On, you confirm once and then not again for 8 hours. Set
  the hours from 1 to 24. They count from that moment and using HomePort doesn't make them longer. Off, HomePort never asks:
  **anybody using a browser where an Admin is signed in can then change everything, including making new Admins.**
- **What asks**: each group of changes [below](#what-else-asks-for-it) has its own choice. **Follow the setting** is the
  default. **Every time** asks each time, also within the hours; *API tokens that may do a lot* and *Changes other apps ask
  for* start there. **Don't ask** never asks for that group.
- **A password isn't enough for what can do most** (on by default): addresses, https, certificates, API tokens that may do
  a lot and High-risk plans then take a HomePort code or single sign-on with a second step.
- **Single sign-on's second step counts, instead of a HomePort code** (on by default).

After an update from a version without this setting it's on, every 8 hours, with each group at its default.

**The question is a box on the page.** You give your code or password there, or confirm at your provider in a small
window, and what you were doing goes on by itself. Nothing you typed is lost, and several steps in a row ask once. If the
window is blocked or scripts are off, HomePort's own page (`/account/confirm`) does the same.

**The hours belong to one session** and are kept on the server. They end when you sign out or are signed out, when your
password or second factor changes, when your level changes, and when you're locked or disabled: let back in, you confirm
again. Another browser asks for itself. What you confirmed with your password still counts after you save a provider, also when the password wouldn't be offered any
more: otherwise an Admin who mistyped something in their only provider couldn't put it right. API tokens and the Organizr
API key never have them.

**Signing in with a second step counts as confirming**, from the moment of that sign-in: a HomePort code you entered, or a
provider that says it asked for one. A password alone doesn't, nor does a remembered device that skipped the code.

What the setting never changes: the second factor at sign-in, who may do what, and the audit log.

A provider's second step counts only when all of these hold:

- the session is live and yours, and its second step was done at the provider (at sign-in, or confirmed since);
- the provider is enabled, has **Trust the provider's two-factor** on, its settings haven't been saved since the session
  began (sign out and back in after changing them), and your identity there was linked before the session began;
- HomePort knows that your link there is to this provider as it's set up now. It remembers who the provider is, so an outage
  doesn't matter unless its address, tenant or client was changed just before;
- the provider says so itself: `mfa` in the ID token's `amr`, or the **acr value** set on the provider's page. For signing in
  HomePort also takes `pwd` with `otp`, `hwk`, `swk`, `fido` or `sms` as a second step, but not here. When a provider only
  sends that, the box says so and offers a HomePort code (set one up at Account > Security). While that
  provider is your only second step, it offers your password too. Setting up the code always works there: for your own account,
  a sign-in at that provider is enough;
- you signed in there within the hours, by the ID token's `auth_time`. A sign-in without a time doesn't start them.

While a provider's second step can't be used (it, or whether it counts, was changed or switched off after you signed in, or it can't be reached or doesn't answer as it should), it's still your second
step: an Admin or Co-Admin isn't offered the password instead. HomePort asks the providers all at the same time and waits 3 seconds at most. One that didn't answer
is asked again after 2 minutes, or at once after a save of its settings or a sign-in there. With a HomePort code nobody waits for a provider. That goes for a linked provider whose second
step wasn't trusted too, because HomePort can't tell afterwards: after saving one, Admins and Co-Admins linked to it sign in again. HomePort says what helps: signing out and in again, or
trying again later. A HomePort code, a recovery code and the Local account always work.

**Confirm with {provider}** in the box sends you there with `prompt=login` and `max_age=0` (and the acr value, if one is
set). Only this session is updated, only when the answer is for an identity already yours and (when the provider reports
`auth_time`) is from this sign-in. It never signs anyone in, links an account or changes groups. It's recorded as
`stepup.confirm`. You have 10 minutes; after that, start again. Confirming to link or unlink a sign-in, or for new recovery
codes, is separate: what you confirm for an admin page doesn't count there.
Up to four can be waiting in one browser, sign-ins and links included; a fifth takes the oldest one's place.

`auth_time` is asked for but not required, because not every provider sends it (Entra only as an optional claim, and
Microsoft doesn't promise it for `max_age`). HomePort also asks for it in the `claims` parameter when the provider's
discovery document says it reads that. Without it HomePort can't tell a new sign-in from one the provider still
remembered, so someone at your unlocked browser could confirm without your password. The audit log then says the
provider didn't say when they signed in. To close that gap, make the provider send `auth_time`.
A time more than 60 seconds in the future counts as none, because then one of the two clocks is wrong.
While HomePort follows SHIP it is required: SHIP always sends it, so an answer without it confirms nothing.

**Loosening the setting** (off, more hours, a group that asks less, a password where a second step was needed) and
changing whether single sign-on's second step counts, on or off, always ask once, also within the hours. You confirm with what
counted before the change. It's recorded as `stepup.weaken` and raises a security alert. Only
an Admin in a session can: tokens and the Organizr-compatible API can't. Restoring a backup keeps the stronger of the
backup's choices and this install's, and says so. On the server, `admin approve-plan` can't use single sign-on: it takes a
code, unless the setting is off, plans are set to **Don't ask**, or a password is enough for what can do most.

### When a provider doesn't say when people signed in

Once a provider answered a confirmation without `auth_time`, its page under **Single sign-on** tells Admins so. The
confirmation still counts (not while HomePort follows SHIP), but HomePort can't tell whether it's fresh. What to do:

- **Microsoft Entra:** open HomePort's app registration, choose **Token configuration › Add optional claim › ID**, tick
  `auth_time` and choose **Add**.
- **Google:** HomePort can't get the time from Google, so a confirmation there may go through without a new password.
  Confirming with a HomePort code is the surer way.
- **Another provider:** if it can, have it put `auth_time` in its ID tokens. SHIP always does.

When the time is there but more than 60 seconds ahead of HomePort's clock, the page says that instead, and so does the
audit log. The same when a confirmation was refused because the provider's clock is more than 2 minutes behind (not for
Entra, which can date its tokens five minutes back). Check the clock on both servers: HomePort can't know which one is
wrong. A provider that's behind can't confirm anything until that's put right. While HomePort follows SHIP, that goes for
a SHIP that's ahead too, and for its second step in place of a HomePort code.

The note about a missing time goes away at the next sign-in or confirmation that has it, the one about the clocks only
at the next confirmation that works. Both go when you set the provider up with another address or client id, and neither
is shown while the provider is switched off.

### What else asks for it

You confirm with:

- a HomePort code if you have one (a recovery code works too, but not for new recovery codes), or single sign-on with a
  second step that counts;
- else your password (HomePort's or the directory's) or a fresh sign-in at a provider that was linked before this session;
- with none of these (you only ever signed in with Plex, say), a sign-in of the last 10 minutes does for the settings pages while
  **A password isn't enough for what can do most** is off. Otherwise HomePort refuses the change. Set up a HomePort code
  at Account › Security, or use the
  [`admin` command](admin-cli.md) on the server.

In the APIs a session's call sends `currentPassword` or `code` along when it has to confirm. A code works once.

While HomePort follows SHIP, only SHIP counts, not a password. The [Local account](#the-local-account) uses its HomePort
code. When the directory that checks your password doesn't answer, HomePort says so: a HomePort code or a sign-in at a
linked provider still works, and so does the [`admin` command](admin-cli.md) on the server.

The page lists what's in each group. In more detail:

- **Saving a sign-in provider**: any change to its settings or client secret, SHIP setup included. Saving it unchanged
  asks for nothing. HomePort tries an enabled provider right after saving and says so when it can't be used: if that's how
  you sign in, correct it while your confirmation still counts. Without one, `admin set-password` on the server lets you in.
- **Who single sign-on lets in**: turning it on or off, new accounts, linking existing accounts, the default group and
  the group mappings. A save that changes none of these (only the auto-redirect, say) leaves them as they're saved now,
  so a page opened before someone else's change doesn't undo it.
- **Loosening these settings**, SHIP's groups for HomePort's levels, and starting or stopping to follow SHIP.
- **A directory group mapping** that changes who becomes an Admin or Co-Admin (after the "Give admin rights?" question).
- **Admin › Sign-in**: how passwords are checked, the directory, its lookup password and CA certificate, how long sessions
  last and which hosts people may return to. Where the sign-in page's links lead (**Forgot password**, **Forgot username**,
  **Create account**) asks too, and only an Admin may change it; what the page says doesn't ask. `PUT /api/v2/config`
  with a session asks for the same as `current_password` or `code`, and for every key but the portal's and the homepage's.
  When a single sign-on key gives people admin rights, it says who and wants `giveAdminRights: true` with it.
- **Admin › App sign-on** for Jellyfin and Seerr, which get people's passwords when they sign in.
- **Where things go that people type or send**: a new gate app, another host or address for one (also through its tab's app
  address, an import of gate rules and an agent's plan), passing the Organizr-compatible cookie or more cookies to it, sending
  it the identity headers, accepting any certificate from it, or any change to its header rules (a new one, one changed,
  taken away or moved). Its name, icon, order and which
  people or groups get in don't ask, nor does turning something off.
- **Who opens a gate app without signing in**: any change after which somebody at home or away opens it, or one of
  its paths, without signing in who couldn't before (taking a *Sign in* rule away counts, and so does turning on an app that
  somebody opens without signing in). Letting people away from home reach an app or a path that only opened at home asks
  too, also when they have to sign in, and so do more LAN networks of its own where something goes by the LAN, or taking its list away when
  the gate's list has more. Turning such an app off asks as well: [another proxy](forward-auth.md#one-apps-rules) that asks HomePort with
  `app=auto` may then let in people from anywhere. Making an app stricter doesn't ask (sign-in instead of public, fewer LAN networks),
  but a change that's stricter in one place and less strict in another does. Where paths are written with different
  capitals (`/app/a` and `/App/b`) or have letters outside a to z, HomePort can't tell, so any change to them asks. The box
  says what opens. That goes for Admin › Gate, the tab editor, the API, an import and a
  plan. It's a group of its own, *Who opens an app without signing in*.
- **A tab that leads to a new site**, for a Co-Admin too: on Admin › Tabs, its import (once for all, with the new sites
  listed) and in both APIs. A site is the scheme, host and port together, so another port asks and so does `http` instead
  of `https`. HomePort's own address, a gated app's and what another tab already leads to don't ask, whatever the path. A
  [variable](spec/api/tabs.md#url-variables) in the host part always asks, and an address with a user name in it
  (`https://name@host`) is refused. A token that may write tabs isn't asked, and the sites it adds count as known:
  whoever gave it that right decided it. HomePort looks at the address only. It can't tell when a page on a known site
  sends people on, or when many people share one host.
- **Connecting an app through the Dock**, and **Approve again**, before the app is asked; and taking an update that moves
  the app's page. **Check for updates** doesn't ask.
- **SHIP's homepage card**: another SHIP URL, another metrics token or another file it's read from. **Test connection** asks
  too when the form's URL or token file isn't the saved one. The link and the refresh time don't ask.
- **The email server** when it moves or its password changes, **User attributes**, a new host or sign-in address for
  **Forward auth**, another **LAN network** for the gate (who's on it gets in without signing in), a **CA certificate** for the homepage apps, and **another site the portal may show in a frame**.
- **Recovery & sign-up** when it lets more people do something, and **Admin or Co-Admin as the group new accounts start in**.
- **What's written down**: a shorter time to keep the audit log or the Logbook, a later warning about a silent Logbook
  source, turning off a security alert or where alerts go, sending them to another webhook or ntfy address, another
  webhook signing secret or ntfy token, and turning off **Allow LAN addresses**.
- **Linking a sign-in to an Admin or Co-Admin account.** The page checks it. Every link carries a one-time ticket for this
  session and provider, good for 5 minutes. If the provider can't be reached, the ticket isn't used up: **Try again**
  on the error page repeats the link.

**Accounts and tokens:**

- **Making someone an Admin or Co-Admin** on the Users page (adding them as one, or moving them up). While **A
  password isn't enough for what can do most** is on, a session through the admin API or the Organizr-compatible API is refused for this and told to use
  the Users page; tokens still need [`admin:high`](admin-api.md#adminhigh).
- **An Admin's or Co-Admin's user name, email addresses or principal name**, your own included, and **setting another
  one's password, resetting their two-factor sign-in or removing their sign-ins** (single sign-on or the directory). Helping anyone else asks for nothing more.
- **Taking another Admin's or Co-Admin's level away**, locking, disabling or deleting them, letting them back in, and ending
  their sessions, on the Users page, the sessions page and in both APIs. What SHIP or the directory changes by itself, and
  the [`admin` command](admin-cli.md), never ask. In the
  [admin API](admin-api.md#people-and-groups) and the Organizr-compatible one, a session sends its password or code along.
- **The [Local account](#the-local-account)**: making, changing or deleting it, and its new recovery codes.
- **Linking an Admin or Co-Admin to the directory** on the Users page.
- **A new Organizr API key** on Admin › Sign-in.
- **Backup & restore**: downloading a backup, making an export and restoring one.
- **Import from Organizr**, when it's applied. An import that stops with something to agree to doesn't ask for a password twice.
- **An [API token](api-tokens.md)**: making one, extending it, or giving it more permissions or networks. `admin:high`,
  `certificates:write`, `signin:write`, never expiring and Apply without approval are a group of their own, which asks
  every time unless you change that. `signin:write` needs you to have a second step in any case.
- **How people sign in through the [admin API](admin-api.md#how-people-sign-in)**: the same changes as on the pages. A session
  sends its password or code along, a token needs `admin:high`. This setting itself can't be changed there.
  Revoking a token or taking something away never asks.
- **Setting up a HomePort two-factor code**, for everyone: you confirm it's you first on Account › Security, whatever
  **Confirm it's you** says. With your password (HomePort's or the directory's) or a fresh sign-in at a provider
  that was linked before this session (**Confirm with {provider}**). An Admin or Co-Admin whose single sign-on confirms
  sensitive actions needs that, with its second step. Someone with neither a password nor a linked provider signs out and
  in again and has 10 minutes. While HomePort follows SHIP, only SHIP counts here.

- **New recovery codes**, for everyone with a HomePort code: Account › Security says how many are left and makes ten new
  ones. That takes the current code from the authenticator app, or a sign-in at a provider that confirms sensitive actions,
  never a recovery code. The old ones stop working at once, the new ones are shown once (**Copy** or **Download** them), and
  you get an email. When the app's codes can't be checked any more, an Admin resets two-factor sign-in instead.

The sign-in settings are recorded in the audit log like this. All but `oidc.global` also raise a security alert:

| Audit action | When |
|---|---|
| `oidc.provider` | A provider's settings or client secret were saved. Names the old and new address and the secret's file when they changed. |
| `oidc.global` | Who may sign in with single sign-on, or which group they get, changed. |
| `oidc.admin-groups` | Single sign-on may now make people Admins or Co-Admins in a new way. |
| `oidc.link` | A sign-in was linked to an account (the alert is only for Admins and Co-Admins). |
| `oidc.connect-secret-refused` | SHIP refuses the secret that Connect SHIP got. Once, until it has worked again. |
| `user.2fa.on` | An Admin or Co-Admin set up a HomePort code (the alert is only for them). |
| `user.2fa.codes` | Someone made new recovery codes (the alert is only for an Admin's or Co-Admin's). |

Someone who holds an admin session but can't pass the check can no longer point a provider at their own server, link
their own identity or make a second admin to get past it.

### Signing out together with the provider

All three are off by default, except with SHIP ([below](#signing-out-with-ship)), where the first two are on.

**Sign out at the provider too.** When someone whose session came from this provider signs out of HomePort, HomePort
ends its own session first, then sends the browser to the provider's `end_session_endpoint` (from its discovery
document) with `id_token_hint`, `client_id` and `post_logout_redirect_uri`. The ID token for the hint is kept on the
session only while this (also by default, with SHIP) or re-checking is on, encrypted with HomePort's data protection keys. Register the **post-logout redirect
URI** the card shows (`https://<homeport>/signed-out`) at the provider; it leads to HomePort's sign-in page. The audit
log records `signout.oidc-provider`. The Organizr-compatible logout API (`/api/v2/logout`) only ends the HomePort
session.

**Back-channel logout** (OpenID Connect Back-Channel Logout 1.0). The provider POSTs a signed `logout_token` to
`https://<homeport>/api/v2/oidc/<provider>/backchannel-logout` (register this address at the provider). HomePort
checks:

- the signature, with the provider's keys and pins;
- `iss` (the provider's issuer) and `aud` (HomePort's client id, among others or alone; an `azp`, when there is one,
  must be HomePort's client id too);
- `iat` within the last five minutes (two minutes of clock skew allowed), and `exp` when present;
- `events` holds `http://schemas.openid.net/event/backchannel-logout`;
- there's no `nonce`, so an ID token can't be passed off as a logout token;
- `sid` and/or `sub` are present;
- the `jti` hasn't been used before (remembered for as long as the token could be accepted). A token whose logout
  couldn't be saved (the database was busy) isn't counted as used, so the provider's retry still works.

It then ends this provider's sessions with that `sid`, or all of that person's sessions from this provider when only
`sub` is sent, or the one session that matches both. It answers `200` (also when no session matched), `400` with an
`error` for a token that fails a check, `404` while back-channel logout is off for the provider, `429` over the rate
limit (below), and `503` when the provider's keys can't be read. Every answer has `Cache-Control: no-store`. It needs no cookie and no antiforgery token:
the signature is the proof. The audit log records `signout.oidc-backchannel` per session, and once when nothing
matched.

**Front-channel logout** (OpenID Connect Front-Channel Logout 1.0). The provider loads
`https://<homeport>/api/v2/oidc/<provider>/frontchannel-logout?iss=…&sid=…` in a hidden frame of its sign-out page.
HomePort ends this provider's sessions with that `sid`. `sid` is required, and `iss`, when sent, must be the provider's
issuer. Only the provider's own origin may frame the answer (`frame-ancestors` on that response only). The audit log
records `signout.oidc-frontchannel` for each session it ends; a request that ends nothing isn't recorded, since nothing
proves where it came from.

Both logout endpoints turn away an address (an IPv6 /64 counts as one) for the rest of the minute once it sent 30
requests that were refused, ended nothing or found the provider unreachable. Valid logouts never count, so noise from
elsewhere can't hold up the provider's own requests. Behind a reverse proxy, set `HomePort__TrustedProxyNetworks` so
HomePort sees the real addresses. A logout token that doesn't name the provider's issuer and HomePort's client id is
refused before any signature work, and a token naming an unknown key makes HomePort read the provider's key list again
at most once a minute while it can be read, and at most once every 15 seconds while it can't.

Provider notes:

- **Microsoft Entra ID** uses front-channel logout, not back-channel. Under **Authentication**, set **Front-channel
  logout URL** to the address the card shows, and add the post-logout redirect URI as a **Web redirect URI** (Entra
  only returns to registered redirect URIs). Add `sid` as an optional claim of the ID token so HomePort knows which
  session to end. Entra sends both `iss` and `sid`.
- **Synology SSO Server**: its public documentation doesn't describe signing out. The provider's page shows a warning
  when its discovery document has no `end_session_endpoint`, and says when it announces that it doesn't send
  back-channel logouts.
- **Keycloak** and **Authentik** document RP-initiated and back-channel logout; register the addresses in the client's
  logout settings.

#### Signing out with SHIP

Signing out covers both apps. When sign-in goes through SHIP, **Sign out at the provider too** and **back-channel
logout** are on until an Admin uses the switch, on installs from before this too. (An older HomePort saved "off" the same
way whether somebody chose it or not, so turn it off once more if you want it off.)

- Signing out of HomePort ends HomePort's session first, whatever SHIP does. Then HomePort's server asks SHIP's sign-out
  address whether it would send the browser back to `https://<homeport>/signed-out`, and only then sends the browser
  there. If SHIP is down, takes longer than a few seconds or doesn't know that address, the sign-in page says that you may
  still be signed in to SHIP, with a link to it, and the log names the address to register. A SHIP that's paired with
  HomePort and up to date registers both addresses by itself.
- Signing out from behind the lock screen asks once, then ends the locked session and SHIP's the same way.
- HomePort's server can't see who is signed in to SHIP in the browser. If that's somebody else than the person who signed
  in to HomePort, an older SHIP answers with one line of text and no way back: open HomePort again, which is signed out.
  SHIP versions that send back-channel logouts ask "Sign out of SHIP?" there instead.
- A session from before this has no ID token to send. An up-to-date SHIP then asks "Sign out of SHIP?"; with an older one
  the sign-in page shows the note above. Signing in once more fixes it.
- Somebody who signed in to HomePort with a password or the Local account may have SHIP open too. HomePort has nothing to
  end that with, so after signing out the sign-in page shows the same note.
- After a sign-out, however they had signed in, the next **Sign in with SHIP** in that browser asks SHIP to show who's
  signing in (`prompt=select_account`), also when SHIP couldn't be reached while signing out. The same goes after an
  Admin ended the session, after "sign out everywhere" and behind the lock screen, but not after a session that only timed
  out. An older SHIP without that page asks for the password instead. The browser keeps a cookie for this,
  `homeport_sso_choose`: which session was last here, encrypted, sent only to the sign-in addresses. A session that
  began any other way than with SHIP has one of its own, `homeport_sso_choose_other`.
- The Organizr-compatible logout API and a sign-out inside a frame only end HomePort's session.

### Re-checking sign-ins

**Re-check sign-in every N hours** (0, the default, is off; 4 is a good start). On the first top-level page load of a
HomePort page after N hours, HomePort sends the browser to the provider with `prompt=none` (and, as `id_token_hint`,
the ID token of the sign-in, which SHIP requires) and straight back. A session started before re-checks (or signing
out at the provider too) were on has no ID token kept: with SHIP, which refuses `prompt=none` without one, that session ends at its first re-check and the person
signs in again.

- the provider still knows the person: the session goes on, with a fresh `auth_time`, and the group mapping is applied
  again as at sign-in (when the provider updates groups at sign-in). If the group they now land in needs a second step
  (**Two-factor from this provider**) that this session never had, the answer has to prove one, or the session ends
  and they sign in again;
- the provider answers `login_required`, `interaction_required`, `consent_required` or another error, the account can't
  sign in any more, or a different person comes back: the HomePort session ends, and the sign-in page says *You were
  signed out because your identity provider asked you to sign in again.* The audit log records `signout.oidc-recheck`;
- the provider can't be reached, answers `server_error` or `temporarily_unavailable`, or gives no verdict (an empty answer, say): the session goes on, and the
  check is tried again 15 minutes later.

The trade-off of the last case: while the provider is down, a session it would refuse keeps working. Being locked out
of HomePort whenever the provider has an outage seemed worse.

Only page loads of HomePort's own pages trigger it (a `GET` for HTML that the browser marks as a top-level
navigation), never API calls, fetches, frames, Blazor's live connection or the sign-in pages. The page asked for is
where the browser ends up afterwards, and only HomePort paths are accepted there.

### Directory object ids

When someone signs in with LDAP or Active Directory, the same search that reads their name and email (bound as that
person, so no extra traffic and no lookup account) also reads the entry's own id: Active Directory's `objectGUID`, or
OpenLDAP's and FreeIPA's `entryUUID`. HomePort stores it on the account (`DirectoryObjectId`, unique), and shows it
read-only as **Directory object ID** in the account's details on **Admin → Users**. It survives renames and moves, so a
later link to an identity provider that uses it as `sub` can be certain. An id another account already holds isn't
stored again; the log says so. Nor is one from a sign-in during which the account changed (a password reset or "sign
out everywhere" took effect meanwhile, giving it a new security stamp).
