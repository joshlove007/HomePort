# Importing from Organizr

HomePort can take over an existing Organizr install: groups, users, categories, tabs, bookmarks, homepage widgets,
sign-in and SSO settings and their secrets. It reads a copy of Organizr's SQLite database and its `config.php`. The
PHP file is parsed as data (a small parser for the array literal it contains) and never run; anything other than
literal values stops the import with the line and column (the message never quotes the file, since any part of it
could be a secret). Arrays nested deeper than 32 levels are refused the same way.

The importer is `src/HomePort.Import`. It is written only from [docs/spec](spec), mainly
[data-model.md](spec/data-model.md) and the checklist in [compatibility.md §D](spec/compatibility.md#d-importer-checklist).

## Running it

**In the browser:** *Admin > System > Backup & restore > Import from Organizr* (`/admin/import`, Admin group only; also linked from the Overview and found with Ctrl K). Upload the database
(up to 256 MB) and `config.php` (up to 1 MB), and optionally your own images, tab images and avatars in separate fields (see [Images](#images)). *Check what
would be imported* runs a dry run and shows the report; tick the confirmation, choose *Import* and confirm it's you to apply it: it
brings accounts, passwords and sign-in settings. The uploads
live in an owner-only folder `<data folder>/import/upload-*` only while the page is open and are deleted after the import (folders left by
a closed page are removed an hour later).

**On the command line,** against a copy or the live install:

```bash
dotnet HomePort.Web.dll import --db /path/to/organizr.db --config /path/to/config.php            # dry run
dotnet HomePort.Web.dll import --db /path/to/organizr.db --config /path/to/config.php --apply    # import
```

| Option | Meaning |
| --- | --- |
| `--apply` | Write the import. Without it nothing is written. |
| `--include-sessions` | Carry over Organizr's unexpired sessions (see [Sessions](#sessions)). |
| `--skip-secrets` | Don't import passwords, tokens and API keys; enter them again in HomePort. A URL a stored credential is sent to keeps its saved value ([Secrets](#secrets)). |
| `--webroot <dir>` | Organizr's web root, for copying images. By default it's worked out from `config.php`'s location (`<web root>/data/config/` or `api/config/`). |
| `--let-people-join <group>` | Let people from Organizr into this group set up in HomePort, by its name; once for each group. An import that would do that without it stops, see [HomePort's own rows](#homeports-own-rows). |

The command uses the same data folder (`HomePort__DataPath`) and Data Protection keys as the web app, so stop
HomePort or point both at the same folder. In the container:
`docker exec -it homeport dotnet HomePort.Web.dll import --db /import/organizr.db --config /import/config.php`.

The database is never read in place: SQLite's online backup API copies it into an owner-only folder under `<data folder>/import/`
first (safe even while Organizr is running) and the folder is deleted afterwards.

To check that the imported admins can sign in, and fix it if not (set a password, link the directory or single
sign-on, reset two-factor sign-in), use the [admin command](admin-cli.md#cutover-signing-in-as-an-imported-admin).
For the whole switch from a running Organizr (backups, checks, the reverse proxy and gate, rollback), see
[cutover.md](cutover.md).

## Dry run and report

Every run, dry or not, does the whole import inside one database transaction. A dry run rolls it back, so its
report shows exactly what applying would do, conflicts included. Applying commits it in one go (and writes an
`import.organizr` audit entry). Image files are copied to a staging folder first and moved into place only after the
commit, so a failed apply leaves the image folders as they were. The report lists:

- counts per kind: read, new, updated, skipped, and HomePort's own rows that were kept (homepage widgets in two rows,
  those on and those off after the import);
- the settings, homepage cards and stored secrets that were already set up here and are replaced, by name;
- what maps where (Organizr table or config key to HomePort table, setting or secret);
- warnings: rows changed or skipped (orphans, name clashes, unknown formats), secrets that wouldn't decrypt,
  settings weaker than HomePort's defaults (TLS checks off, LDAP without TLS, very long "remember me", lax lockout,
  an Entra client secret about to expire), and what behaves differently after the switch (see
  [Before you switch](#before-you-switch));
- the names (never the values) of the secrets stored, of those kept but unused, and the config keys kept in the
  unmapped bag.

Only one import runs at a time (an exclusive lock file, `<data folder>/import/.lock`); a second one, from the wizard
or the command, stops at once with "Another import is running". HomePort can't be set to follow SHIP while an import runs, and nothing
is imported while it does. An import that would leave no Admin who can sign in is refused
(a dry run lists it as a warning). "Can sign in" follows sign-in's own rules: an enabled, unlocked account in the Admin
group with an SSO link, or, by the imported LDAP mode, an explicit directory link (below; `both` and `external`) or a password
HomePort can check (`both` and `internal`; in `external` mode only an explicitly local-only account's password counts). The wizard checks again before every upload and run that
the caller's session is still active and they're still in the Admin group.

If the import fails for any reason, the transaction rolls back and nothing is written. Unexpected errors are shown
with a fixed message (the wizard logs the details; the command writes no log output at all, only the
report or that message).

Running the import again updates the rows it made before instead of duplicating them, so it can be repeated right
before the switch. What people changed on those rows in HomePort is replaced with what Organizr has.

### Before you switch

The report flags what would surprise an admin moving from Organizr:

- **LDAPS and StartTLS.** When the imported directory sign-in uses LDAPS (`ldapSSL`, or `ldaps://` on the first usable
  server, as the directory client reads it) or StartTLS, the report says that HomePort checks the directory's certificate, unlike Organizr, and that a directory
  with its own CA needs that CA uploaded on *Admin > Sign-in* (or installed with `admin set-ldap-ca`) first ([`ldap`](#ldap)). Each server given as an IP
  address gets its own warning: the certificate's names are checked, so it fails unless the certificate lists that
  address. These warnings, and the one about a bind without TLS, look at the `ldap` section as the import leaves it:
  when a stored bind password makes the import keep HomePort's saved servers or TLS options ([Secrets](#secrets)),
  those are what count. A saved `verifyCertificate` of `false` drops the CA warnings only when the import runs on
  Windows, the one platform where the directory client can skip the check; on Linux (the container) OpenLDAP checks
  the certificate whatever that setting says, so the warnings stay. Run the dry run where HomePort will run.
- **Addresses on the loopback.** Each imported address HomePort's server actually calls that is `localhost`, in
  127.0.0.0/8 or `::1` is listed: inside a container that is HomePort itself. Which address that is comes from the
  same targets the credential rule compares (`CredentialBindings.ServerAddressesForImport`): an app's, widget's or
  single sign-on app's `url`, but rTorrent's `urlOverride` when it's set and JellyStat's `internalUrl` when it's set
  (and nothing for JellyStat shown as an iframe), each LDAP server, an OIDC discovery URL, the HealthChecks plugin's
  ping URL and the internal and external addresses of its switched-on items, and the PHP Mailer's SMTP host
  (`mail.host`). A list counts only as far as its client reads it: Tautulli and SABnzbd use the first URL only and the
  HealthChecks widget the first five, so the entries after those aren't flagged. The iCal feeds (the secret
  `homepage.calendar.ical`, `calendariCal`) are checked when the import stores them (not with `--skip-secrets`), the
  first 20 as the calendar reads them; the warning names only the feed's host, never the rest of the address, which
  can carry a private key. Links only a browser follows (`tabUrl`, Jellyfin's public URL, the sign-in page links)
  aren't. A stored credential doesn't follow a changed address ([Secrets](#secrets)), so enter the key or password
  again after changing it.
- **Organizr settings HomePort ignores.** These are kept in the unmapped bag but do nothing in HomePort; the report
  lists each one that was on in Organizr (the list is `SettingsMap.Ignored`, from the spec's Later features): the IP
  block list (`blacklisted`), extra local IP ranges (`localIPList`), auth proxy sign-in (`authProxyEnabled`),
  automatic sign-in for local clients (`bypassLoginForLocal`), no two-factor codes for local clients
  (`ignoreTFALocal`), the inactivity lock screen (`lockoutSystem`, `lockScreen`), custom CSS (`customCss`,
  `customThemeCss`) and JavaScript (`customJava`, `customThemeJava`), the local address redirect
  (`enableLocalAddressForward`), single sign-on into Ombi, Tautulli, Petio or Komga (`ssoOmbi`, `ssoTautulli`,
  `ssoPetio`, `ssoKomga`), sending logs to Slack or Discord (`sendLogsToSlack`), scheduled backups
  (`autoBackupCronEnabled`) and scheduled self-update (`autoUpdateCronEnabled`).
- **Secrets kept but unused.** See [Unused secrets](#unused-secrets).

## Tables

| Organizr | HomePort | Notes |
| --- | --- | --- |
| `groups` | `Groups` | `group_id` becomes the id. HomePort's starting groups take Organizr's name and image; a group made or renamed in HomePort keeps its own, and a default group chosen in HomePort stays the default. Exactly one default group is kept (the least privileged if several were flagged). Name clashes get the next free number: `Family (2)`, `Family (3)`, ... (also for categories and tabs). |
| `users` | `Users` | `id` kept, unless HomePort has already used it: then the user gets a new one. `AuthSource` = `import`, unless Organizr signed people in through the directory only (`external`), when imported users become directory accounts. bcrypt hash kept as-is (below). A `group_id` that doesn't exist becomes the default group. Usernames already taken by another HomePort account are skipped, however an accent in them is written. Each imported user gets a provenance record (an `ExternalLogin` with provider `organizr-import`, issuer = the Organizr install's `uuid`, subject = its Organizr id; not a sign-in method). Accounts the import didn't make are never touched, see [HomePort's own accounts](#homeports-own-accounts). Whether a row is "the same person" depends only on that provenance record: re-importing the same person keeps their sessions, links, disabled and locked flags, whatever they or an admin edited meanwhile. Organizr's `users.locked` is its idle lock screen, not a block, so it's never copied: new accounts start unlocked (HomePort's `Locked` is an admin's block), and the report counts how many users had the lock screen on. It doesn't affect the admin check either. Usernames and emails of accounts the import creates count as trusted for single sign-on linking (`IdentifiersTrusted`, auth-and-sso.md §9 item 7); re-importing the same person keeps the account's current trust, so an SSO link someone removed isn't made again automatically. Names are compared like the database does (ASCII letters without case, so `Änne` and `änne` are two people). Usernames and avatar references are HTML-decoded (`O&#039;Connor` becomes `O'Connor`). Admins can reset imported accounts' passwords like local ones. Which imported users become directory accounts: see [Directory accounts](#directory-accounts). |
| `categories` | `Categories` | `category_id` kept (tabs refer to it) unless a HomePort category has it, see [HomePort's own rows](#homeports-own-rows); the row id is HomePort's own. Exactly one default category. Names are HTML-decoded. |
| `tabs` | `Tabs` | `id` kept unless HomePort has used it, see [HomePort's own rows](#homeports-own-rows). Order, group range, type, ping and timeout kept. A missing category becomes 0 (Unsorted). Type 3 becomes new window. Only one start-up tab is kept. New tabs get the Recommended iframe security ([development.md](development.md#iframe-security)); a re-import keeps a tab's current choice. |
| `BOOKMARK-categories`, `BOOKMARK-tabs` | `BookmarkCategories`, `Bookmarks` | Only when `BOOKMARK-enabled` is on. |
| `invites` | `Invites` | Only the code's SHA-256 is kept (matched again on re-import); `valid` = `No` becomes used up; no expiry, one use, the default group (never Admin or Co-Admin). `username`, `email`, `invitedby`, `dateused`, `usedby` and `type` are kept; `ip` is dropped. Redeeming creates a HomePort account; Plex and Emby sharing isn't done ([plugins.md](plugins.md#invites)). |
| `chatroom` | `ChatMessages` | Ids kept unless HomePort has used them; a message with the same time, name and text is the same one. Text and names HTML-decoded (HomePort encodes when it shows them). A message belongs to an account only when its `username` is a user this import brought over. `ip`, `gravatar` and `uid` are dropped. |
| `tokens` | `Sessions` | Only with the opt-in, see [Sessions](#sessions). |
| config `homepage*Enabled/Auth`, `homepageOrder*` | `HomepageItems` | See [Homepage widgets](#homepage-widgets). |

Internal tab URLs become HomePort pages: `api/v2/page/homepage` -> `/homepage`, `api/v2/page/settings` -> `/admin`,
`api/v2/plugins/bookmark/page` -> `/bookmarks`. Any other internal page is imported disabled, with a warning.

### HomePort's own rows

The import never changes a tab, category, bookmark or group it didn't make. The settings section `import.organizr`
records what it made: per Organizr install (`uuid`) and kind, Organizr's id to HomePort's row id. Rows imported before
HomePort kept that record are recognised by the same id and the same name (or, for tabs and bookmarks, address). If
HomePort can't read the record, the import stops before it changes anything, also as a dry run: restore a backup from
before the damage. Other settings HomePort can't read are never changed by an import: the report names each of them once,
also those the import has nothing for. While it can't read which tabs are docked, no tab that's already there is changed.

- **Same id**, or one a deleted row may have had (any up to the highest HomePort has used): Organizr's row gets a new one. Tabs and bookmarks follow their category's new id.
- **Same name:** both stay, and Organizr's is called `Plex (2)`. Two exceptions, where Organizr's tabs or bookmarks go
  into HomePort's own category: `Unsorted` tabs, and a default bookmark category with the same name.
- **Default category, start-up tab, default bookmark category:** HomePort's own stays.
- **An imported tab the gate, Dock or another service uses now** isn't updated any more: its address is theirs.
- **Deleted and made again:** a deleted row is no longer the import's, so what replaces it in HomePort is HomePort's own,
  also with the same name or, for a group, the same level. Without a record, or if an older HomePort was running in
  between, the audit log says what was made or deleted in HomePort. One case can't be told apart: a group deleted and made
  again with exactly the same name while an older HomePort was running, when the audit log no longer goes back that far
  (it keeps a year unless you change that). It still counts as the import's.
- **Groups** can't move, because a group's id is its level. One made or renamed in HomePort keeps its name and image, and
  the people and tabs Organizr has at that level belong to it. The report lists them. When that gives people a group
  they're not in yet, also one with the same name as theirs in Organizr, the import needs a yes for each such group. The check lists
  the group, everyone who'd get in, and the gated apps and tabs it opens. The wizard has a tick for each, and Import stays
  off without it. The command stops, writes nothing and exits with 1 unless `--let-people-join` names the group. The import
  compares the wizard's ticks with what it's about to do, so if the people, the group or what it opens changed since the
  check, it stops and asks again.

[Settings](#settings) and [homepage widgets](#homepage-widgets) are different: there's one of each, so Organizr's
replace what's there. The wizard says so before it runs, and the report names each one that changes.

### HomePort's own accounts

The import never changes an account it didn't make, whichever way it's run. Its password, two-factor sign-in, group,
links and sessions stay. "Didn't make" means there's no provenance record from this Organizr install, so people
imported from another install count too. Where one of them is in an Organizr user's way:

- **Same id** (usually 1, the first admin on both sides): the Organizr user gets a new id, higher than any in use on
  either side, and the report says which. The provenance record keeps the Organizr id, so importing again finds them.
  Their Organizr sessions aren't carried over even with the opt-in, because those tokens name the old id.
- **An id a deleted HomePort account may have had** (any up to the highest HomePort has used): a new id too. HomePort never uses
  an id twice, so nothing that still names the old account (an app's *Also allow these users*, the audit log) can come to mean someone else.
- **Same user name**, or a user name the HomePort account signs in with (its email or principal name): the Organizr
  user is skipped. Rename one and import again to get both.
- **Same email:** the Organizr user is imported without one, since an address two accounts share signs in neither.

The account that runs the wizard also stays as it is when an earlier import made it. Other imported people are
updated from Organizr as usual, password and two-factor sign-in included, except Admins and Co-Admins: they keep the
password and two-factor sign-in they have in HomePort if those may have changed since. A password still stored as
Organizr's hash hasn't, so it follows Organizr. Any other one, and any two-factor sign-in that differs from Organizr's,
stays, and the report names the account. (HomePort can't tell a changed password from one that was only used, because the
first sign-in replaces the hash too.)

If Organizr's settings switch sign-in to the directory only, HomePort's own Admins with a HomePort password become
local accounts (like *Make local* on the Users page), so that password keeps working. The report names the other
accounts whose HomePort password stops working (the first 10).

**Ways to sign in that are in use stay on.** Settings are otherwise replaced, but these sections and their credentials
stay as set up in HomePort, and the report says so:

- `oidc.entra` and `oidc.synology`, when the provider works in HomePort. Organizr's secret for the same client can only be
  the same one or an older one. A provider that's on but misses its secret takes Organizr's settings if they're for the
  same address, tenant and client;
- `oidc`, when a provider is on in HomePort;
- `ldap`, when HomePort signs people in through a directory and Organizr didn't. When both use the same directory and bind
  account, only the bind password stays.

To use Organizr's instead, turn it off in HomePort and import again.

Group mappings from Organizr are held back like those from any other save: one that finds the same people as a mapping that
already waits for an Admin waits too ([sso.md](sso.md#connect-ship-one-approval-in-each-app)), whether single sign-on is on or off
during the import. The report names it and says where to allow it. When HomePort can't read the provider it would wait for, the
import stops and nothing is written.

An import is refused, before anything is written, when no Admin could sign in afterwards or when the Admin running it
couldn't, and the dry run says so. Only ways in that surely still work count. A single sign-on link counts when HomePort
could already use its provider (it's on, with a client id and a secret unless it needs none) and the import leaves it
alone. A directory link counts unless the import changes the settings or bind password HomePort already signed people in
with, because nobody has tried the new ones yet.

A **group** that comes in at the level of a deleted one doesn't get into the apps that still allow the deleted group; the
report says which.

### Passwords

Organizr's hashes are PHP bcrypt (`$2y$10$...`, 60 characters). They're stored unchanged in `User.PasswordHash`;
the hash marks its own format (`OrganizrImport.IsBcryptHash`: `$2a$`, `$2b$`, `$2x$` or `$2y$` and 60 characters,
which HomePort's own PBKDF2 hashes never are). The sign-in flow verifies such a hash with bcrypt on the user's next
sign-in and then replaces it with a HomePort hash. A hash in any other format is dropped (the user needs a reset).

### Directory accounts

With `both`, an imported hash of someone the directory knows counts as a copy of their directory password: it only
signs them in while the directory can't be reached ([auth-and-sso.md §9 item 20](spec/auth-and-sso.md#9-deliberate-divergences-recommended-for-homeport-security)).
Set up the lookup account on *Admin > Sign-in*, with the domain root as the base DN, so HomePort can tell who the
directory knows; otherwise every imported account below Co-Admin is treated that way while the directory answers. That
account must be able to see everyone who can sign in (as any Active Directory account can by default), and the base DN
must be the root of the domain the user prefix or suffix signs into.
Imported Admins' and Co-Admins'
passwords are kept as their own: reset them after the import if they may have come from the directory.

Global LDAP settings say which backend password sign-in may try; they don't say which imported people belong to that
directory. With `both`, new imports therefore keep accounts local (`AuthSource` = `import`, with their password),
without creating directory links. An Admin can explicitly link a real directory account on **Admin > Users > More
actions > Link to directory**. An Admin or Co-Admin needs that explicit link before directory sign-in can reach them
(auth-and-sso.md §9 item 11). An ordinary account may also gain a link after a successful directory sign-in under its
own user name. Such a linked account that isn't a directory account can't be moved up to Co-Admin or Admin until an
Admin chooses **Make local** (then **Link to directory** if it should use the directory), so it's never left without a
way to sign in.

With `external`, Organizr only let people in through the directory, so each imported account is linked by user name and
becomes a directory account.

Re-importing preserves directory links already on the same imported person. If the import changes the directory
servers, those existing links move to the new directory. If HomePort keeps different saved LDAP servers
([Secrets](#secrets)), accounts aren't linked or moved to them. An account an Admin made local-only stays local and
any stale directory link is removed. The `organizr-import` provenance record stays in either case.

Per-user secrets go to the secret store: a TOTP secret (`auth_service` = `google::<secret>`) as
`users.<id>.totpSecret`, and `plex_token` as `users.<id>.plexToken`.

### Sessions

Off by default: everyone signs in once after the switch ([auth-and-sso.md §9 item 8](spec/auth-and-sso.md)). With
the opt-in, each unexpired `tokens` row of a user imported in the same run (not a skipped one, not an account that exists only in
HomePort) becomes a `Sessions` row whose id is `organizr:` followed by the Base64Url SHA-256 of the Organizr token
(`OrganizrImport.ImportedSessionId`; the prefix marks it as imported, HomePort's own ids never contain `:`), keeping its
original created/expiry times, IP and user agent. The token itself isn't stored. Every import ends the sessions an
earlier import carried over for its users that it doesn't carry over itself (gone from Organizr, expired, or sessions
not opted into this time); HomePort's own sessions are never touched. Whatever accepts an Organizr session cookie
hashes the presented token, looks the row up, verifies the JWT with `compat.organizrHash`, and must revoke it if the user's group no longer
matches the token's. Don't opt in if the old server may have been compromised.

### Images

Icon references (`image` columns of tabs, categories, groups, bookmarks and users):

| Organizr | HomePort |
| --- | --- |
| `http(s)://...` | unchanged |
| `url::<url>` | the URL |
| `fontawesome::<name>`, `materialize::<name>` and other `<set>::<name>` | unchanged; shown with HomePort's bundled icon fonts (see [Icon fonts](development.md#icon-fonts)), the generic icon for names they don't have |
| `plugins/images/tabs/<x>.png` (Organizr's bundled tab icons) | `dashboard-icons::<x>` (lowercase, no extension; [homarr-labs/dashboard-icons](https://github.com/homarr-labs/dashboard-icons)) |
| `data/userTabs/<file>` (your uploads) | copied to `<data folder>/images/tabs/<name>`, reference `images/tabs/<name>` |
| `plugins/images/userAvatars/<file>?v=...` (synced avatars) | copied to `<data folder>/images/avatars/<name>`, reference `images/avatars/<name>`, served at `/images/avatars/<name>` to signed-in users |
| any other relative path (Organizr's bundled images) | left empty, listed in one warning |

Organizr's bundled image files are never copied. A reference with `.`, `..` or empty path segments is never followed
(left empty with a warning), and files are only taken from `data/userTabs/` and `plugins/images/userAvatars/` themselves
(no subfolders). Symbolic links (the file, or any folder between it and the web root) are never followed; the file is
checked again right before it's opened and copied from that same handle (on Linux the kernel confirms which file the
handle is). Uploads are looked up under the web root (command line) or among the images uploaded in the wizard (tab
images and avatars kept apart, an upload never replaces another), by file name (case-sensitive,
as on Organizr's server). Only image file types are copied (png, jpg, jpeg, gif, webp, svg, ico). `<name>` is the file
name with anything but ASCII letters, digits, `-` and `_` replaced by `-`; names that would clash without regard to
case get `-2`, `-3`, ... (`App.png` and `app.png` become `App.png` and `app-2.png`). A file already in HomePort's image
folder is never overwritten: if it holds the same bytes (an earlier import) it's reused, so re-imports keep their
names; otherwise the image gets the next free name and the report says so. Both image routes send SVGs with a restrictive `Content-Security-Policy`, since an SVG can carry script.

## Settings

Mapped config keys are stored as JSON settings sections (camelCase properties, read with `SettingsStore`). A key
missing from `config.php` gets Organizr's default (settings.md), so each section holds what Organizr actually ran
with. The importer only sets the properties below and keeps any other property already in a section. Booleans and
numbers stored as strings (`'1'`, `'true'`, `'7'`) are normalised.

#### `ldap`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `authBackend` = `ldap` and `authType` = `both` or `external` | `false` |
| `mode` | string | `authType` (`internal`, `both`, `external`) | `internal` |
| `hosts` | string[] | `authBackendHost` | empty |
| `userPrefix` | string | `authBackendHostPrefix` | empty |
| `userSuffix` | string | `authBackendHostSuffix` | empty |
| `bindUsername` | string | `ldapBindUsername` | empty |
| `useSsl` | bool | `ldapSSL` | `false` |
| `useStartTls` | bool | `ldapTLS` | `false` |
| `baseDn` | string | `authBaseDN` | empty |
| `directoryType` | string | `ldapType`: 1 `activeDirectory`, 2 `openLdap`, 3 `freeIpa` | `activeDirectory` |

**LDAPS and StartTLS after an import.** Organizr never checks the directory's TLS certificate; HomePort does (it must
chain to a trusted CA and name the server in `hosts`), and the import report warns about it, and about each server
given as an IP address ([Before you switch](#before-you-switch)). An Active Directory whose certificate comes from its own
(enterprise) CA therefore stops working over LDAPS or StartTLS after the import until an Admin uploads that CA:
*Admin > Sign-in > Sign-in*, LDAP card, *Upload CA certificate* (PEM or DER, the root and any intermediates, at most
64 KB, no private key), or, before anyone can sign in, installs it with `admin set-ldap-ca` ([admin-cli.md](admin-cli.md#installing-the-directorys-ca)),
which runs the same checks. It is stored as `<DataPath>/certs/ldap-ca.pem` (written to a temporary file and then moved
into place) and, while it's there, the directory's certificate must chain to it and only to it; the host name is still
checked, so use the name in the certificate (for example `ldaps://dc1.corp.example.com`, not an IP address). With several servers, HomePort tries them one at a time in the configured order, checks each certificate against the name of the server it came from, and moves to the next only when one can't be reached or its certificate is refused. *Test
LDAP* shows the library's reason when the check fails (for example `certificate verify failed (unable to get local
issuer certificate)`). This CA is separate from the homepage's custom CA, which doesn't check host names and is never
used for sign-in.

How it's applied: on Linux (the container image) .NET's LDAP library can't call back into HomePort for the
certificate, so HomePort hands the CA to OpenLDAP (`LdapSessionOptions.TrustedCertificatesDirectory`, OpenLDAP's
`LDAP_OPT_X_TLS_CACERTDIR`, in a fresh TLS context per connection), and OpenLDAP checks the chain and the host name.
That folder, `<DataPath>/certs/ldap-ca.d/`, is generated from `ldap-ca.pem` (one file per certificate named by its
OpenSSL subject hash, which both OpenSSL and GnuTLS builds of libldap read); don't edit it. Folders of earlier uploads are removed when HomePort next starts. On Windows HomePort checks
the chain and host name itself in the library's certificate callback. The *check the server certificate* switch can
only turn the check off on Windows; on Linux it's always on, and the page says so. Without an uploaded CA, the
platform's trusted CAs apply (on Windows the machine's trusted roots, in the container image the public CA bundle), so a
directory with a publicly trusted certificate needs no upload. With one uploaded, only it is trusted for the directory
(unless an `/etc/ldap/ldap.conf` or `LDAPTLS_*` variable you add to the container names more CAs). If the uploaded CA is there but can't be read or prepared (permissions, a disk error, a file edited by hand), LDAPS and StartTLS are refused rather than falling back to the platform's CAs, and the settings page says why.

##### Directory group mapping (`groups`)

HomePort's own, never imported (Organizr doesn't use directory groups for LDAP sign-ins, auth-and-sso.md §2.1), so an
import keeps whatever is saved. Edited on *Directory groups*, linked from the directory card of *Admin > Sign-in*
(`/admin/signin/directory-groups`, Admins only), with the same table editor and "Who goes where" list as the single
sign-on group mappings.

| Property | Type | Default | Meaning |
| --- | --- | --- | --- |
| `groups.enabled` | bool | `false` | Apply the mapping at directory sign-ins and in the scheduled directory refresh. |
| `groups.mappings` | object | `{}` | Directory group to HomePort group id, in order: `{"CN=HomePort Admins,OU=Groups,DC=corp,DC=example": 0, "Family": 5}`. |
| `groups.nestedGroups` | bool | `false` | Active Directory only: also count groups people are in through other groups. |
| `groups.defaultGroupId` | int or null | `null` | The group for directory accounts no mapping matches; `null` keeps their group (new accounts get the group marked default). |
| `groups.denyWhenNoMatch` | bool | `false` | Refuse a directory sign-in when no mapping matches (wins over `defaultGroupId`). |

- **Which groups.** At sign-in HomePort reads the person's `memberOf` and searches for groups that list them as a
  member (Active Directory `(&(objectClass=group)(member=<dn>))`; OpenLDAP and FreeIPA `member` or `uniqueMember`), at
  most 1000. Active Directory is searched across the person's domain (the `DC=` part of their DN, with the domain scope
  control so no references to other partitions come back); other directories under the base DN. With nested groups on,
  Active Directory's search uses the in-chain matching rule (`member:1.2.840.113556.1.4.1941:=<dn>`,
  LDAP_MATCHING_RULE_IN_CHAIN), which also finds the groups those groups are in. On Active Directory the primary group
  (`primaryGroupID`, usually Domain Users, which neither `memberOf` nor `member` lists) counts too: its SID is the
  person's `objectSid` with their RID replaced by it, and with nested groups on so do the groups it's in. A `memberOf`
  group the search didn't return (outside the base DN, say) is read by its DN for its names, at most 200 of them. The
  sign-in reads them as the person signing in; the refresh and "Test as user" with the lookup account.
- **Complete or nothing.** The list only counts when it's complete; otherwise nobody's group changes (and with refusal on, a
  first sign-in is refused rather than creating an account): no search base (no base DN, and for Active Directory no `DC=` part),
  a search that fails or that the directory answers with references (referrals aren't followed), a group read without
  any name (missing, or hidden from the lookup account), an Active Directory user whose `primaryGroupID`, `objectSid` or
  primary group can't be read, with nested groups on a `memberOf` group in another domain (its parents there aren't
  searched), a value list Active Directory sends in ranges (`memberOf;range=0-1499`, for very long lists), or more
  groups than the limits.
- **Matching.** A key with `=` is a DN and matches a group's DN (case, spaces around separators, the order inside a
  multi-valued RDN and how a character is escaped don't count; an escaped `+`, `,` or `;` is text, never a separator). Any
  other key is a name and matches the group's common name or its `sAMAccountName`, without case, after a `DOMAIN\`
  prefix. When several mappings match, the most privileged HomePort group (smallest id) wins; on a tie the earlier one.
- **Who changes.** Only directory accounts: those the directory created and those an import made directory accounts
  (`AuthSource` = `ldap` with the primary directory link). A local account that signs in through the directory with the
  same name never changes group and is never refused. A new directory account starts in its mapped group (an Admin
  mapping makes it an Admin right away, without a local password copy, as for every directory Admin).
- **When.** Every directory sign-in (the `external` mode and the directory half of `both`) and the scheduled directory
  refresh on *Profile pictures* (or *Refresh linked accounts now*, which warns when it stopped early on a failed lookup
  bind or changed settings). The refresh never refuses anyone, and looks each
  account up by its whole user name (a directory link keeps only the first 200 characters, which could be another
  entry's name).
- **Guard rails.** When the directory can't be reached (in `both` mode people then sign in with the local copy of their
  password), a search fails, or someone is in more than 1000 groups, nobody's group changes. The last active Admin is
  never demoted, refused or kept from its local password (audited as `ldap.lastAdminKept`); make another account Admin
  or map their group to Admin. While the saved mappings can't be read, the directory signs that Admin in only when they have
  no other way in, such as single sign-on, and nobody loses a session or a password over it. A save that makes people Co-Admins or Admins asks for a confirmation first, naming every
  group and "everyone else" it makes one, whenever anything deciding who that is changed: switching the mapping on, a
  Co-Admin or Admin mapping added, removed, renamed or moved, the nested groups switch, "everyone else" or refusal, and,
  while "everyone else" gets Co-Admin or Admin, any mapping (each one keeps people out of it).
- **Only the account the lookup was for.** A group change, at sign-in or in the refresh, only applies while the account
  still has exactly the directory link (servers, base DN and name) the lookup was for, so an admin removing or moving the
  link meanwhile wins; at sign-in it also needs the account's security stamp to be the one the password was checked
  under, so a password reset or "sign out everywhere" committed meanwhile wins too.
- **Admins keep no directory password.** As for every directory Admin and Co-Admin (auth-and-sso.md §9 item 11), an
  account the mapping moves up to Co-Admin or Admin (at sign-in or in the refresh) loses its local password copy, and its
  security stamp changes and its earlier sessions end; the sign-in that promoted it keeps working. That includes a
  Co-Admin moving up to Admin who still has a password (one made a Co-Admin by hand before this rule). A password HomePort
  knows was set on purpose (with `admin set-password`, say) stays; only the sessions end. A directory account promoted
  to Co-Admin or Admin by hand (the Users page or the users API) is treated the same way, and its entry says
  `local password copy removed` after the group change when one went. A sign-in whose mapping gives Co-Admin or Admin
  doesn't save the copy in the first place. So an old directory password never works as an Admin with `both`, also while
  the directory is down.
- **Refusing sign-in.** "Refuse sign-in" is final for that attempt: `both` doesn't fall back to the local password. A
  refused directory account also loses its local password copy, its security stamp changes and its sessions end, but only
  when it's the account its directory link reaches (enabled, unlocked, and unchanged since the password was checked);
  otherwise the sign-in is just refused and nothing about the account changes. While
  it's on, directory accounts only fall back to their local copy in `both` mode when the directory can't be reached (an
  old password the directory now refuses, or a bind failing for any other reason, gets nobody in). A new account whose
  groups can't be read is refused too.
- **Audit and alerts.** A change is a `user.update` entry in the wording every mapped group change uses (single sign-on
  too, `AdminAudit.MappedGroup`): `User 5 'bob': group 4 to 0, from directory group mapping`, with no acting user
  (HomePort made it); a promotion to Co-Admin or Admin adds `local password copy removed` after the group change. A new
  directory account's `user.create` ends in its group (`User 7 'carol' created at sign-in from the LDAP directory; in
  group 0`, `AdminAudit.CreatedAtSignIn`), so the security alerts raise "is now an Admin" for both. A refused sign-in is `signin.directory-denied`; a saved mapping
  `ldap.groups`; each "Test as user" lookup `ldap.groups-preview`.
- **Test as user.** Type a user name (a principal name or address finds its account as at sign-in, and the directory is
  then asked about that account's own user name) and HomePort looks the person up with the lookup account (no password), lists their
  directory groups (the first 50 by name) with the mapping that counts for each one (the most privileged one that matches,
  as at sign-in), and says which HomePort group they'd get, why, and what happens to their HomePort account, after the
  exemptions (a local account with that name, the last active Admin, a first sign-in refused because their groups can't
  be read). It uses the mapping on the page, saved or not; with the mapping off it says what it would do switched on, and
  the group and account it reports are what sign-in really does. The same is
  `POST /api/directory-groups/preview` with `{"username": "bob"}` (and optionally `"groups": {...}` to try a mapping),
  Admins only, from HomePort's own pages or a script (cross-site requests are refused), at most 10 lookups per admin in
  5 minutes.

#### `oidc`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `oidcEnabled` | `false` |
| `autoRedirect` | bool | `oidcAutoRedirect` | `false` |
| `autoRedirectProvider` | string | `oidcAutoRedirectProvider` | empty |
| `autoRedirectLogoutUrl` | string | `oidcAutoRedirectLogoutUrl` | empty |
| `autoCreateUsers` | bool | `oidcAutoCreateUsers` | `true` |
| `linkExistingUsers` | bool | `oidcLinkExistingUsers` | `true` |
| `defaultGroupId` | int | `oidcDefaultGroupId` | `4` |
| `groupClaim` | string | `oidcGroupClaimName` | `groups` |
| `groupMappings` | object | `oidcGroupMappings` | `{}` |
| `groupMappingMode` | string | `oidcGroupMappingMode` | `first` |
| `updateGroupsOnLogin` | bool | `oidcUpdateGroupsOnLogin` | `false` |

#### `oidc.entra`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `oidcEntraEnabled` | `false` |
| `name` | string | `oidcEntraName` | `Microsoft` |
| `tenantId` | string | `oidcEntraTenantId` | empty |
| `clientId` | string | `oidcEntraClientId` | empty |
| `clientSecretExpires` | string | `oidcEntraClientSecretExpires` | empty |
| `discoveryUrl` | string | `oidcEntraDiscoveryUrl` | empty |
| `scopes` | string[] | `oidcEntraScopes` | `openid,profile,email,User.Read` |
| `groupClaim` | string | `oidcEntraGroupClaim` | empty |
| `groupMappings` | object | `oidcEntraGroupMappings` | empty |
| `updateGroupsOnLogin` | string | `oidcEntraUpdateGroupsOnLogin` | `global` |

#### `oidc.synology`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `oidcSynologyEnabled` | `false` |
| `name` | string | `oidcSynologyName` | `Synology` |
| `clientId` | string | `oidcSynologyClientId` | empty |
| `discoveryUrl` | string | `oidcSynologyDiscoveryUrl` | empty |
| `scopes` | string[] | `oidcSynologyScopes` | `openid,email,groups` |
| `groupClaim` | string | `oidcSynologyGroupClaim` | empty |
| `groupMappings` | object | `oidcSynologyGroupMappings` | empty |
| `updateGroupsOnLogin` | string | `oidcSynologyUpdateGroupsOnLogin` | `global` |

#### `signin`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `layout` | string | `oidcLoginLayout` | `classic` |
| `resetUrl` | string | `loginResetUrl` | empty |
| `resetText` | string | `loginResetText` | empty |
| `forgotUsernameUrl` | string | `loginForgotUsernameUrl` | empty |
| `forgotUsernameText` | string | `loginForgotUsernameText` | empty |
| `registerUrl` | string | `loginRegisterUrl` | empty |
| `registerText` | string | `loginRegisterText` | empty |
| `newTab` | bool | `loginLinksNewTab` | `true` |
| `rememberMeDays` | int | `rememberMeDays` | `7` |
| `rememberMeDefault` | bool | `rememberMe` | `true` |
| `maxLoginAttempts` | int | `loginAttempts` | `5` |
| `lockoutMs` | int | `loginLockout` | `60000` |
| `matchUserAgent` | bool | `matchUserAgents` | `false` |
| `matchUserIp` | bool | `matchUserIP` | `false` |

`forgotUsernameUrl` and `forgotUsernameText` are HomePort's own (Organizr has no such keys, so an import leaves them
empty): an optional "Forgot username?" link on the sign-in page, shown only when the URL is an http(s) address.

#### `signin.selfservice`

Password reset by email and self-registration (*Admin > Recovery & sign-up*).

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `recoveryEnabled` | bool | not `disableRecoverPass` | `true` |
| `registration` | string | `password` when `registrationPassword` is set and `hideRegistration` is off, else `off` (Organizr has no registration without that password) | `off` |
| `recoveryText` | string | `customForgotPassText` | empty |

The registration password itself is the secret `signin.registrationPassword`. HomePort's other self-service options
keep their defaults: registration emails a confirmation link first (so it stays closed until email works) and Admins
can't reset their password by email; the report says so when registration is on. `recoveryEnabled` and
`registration` are worked out by the importer only, so `disableRecoverPass` and `hideRegistration` aren't
[config API](#the-config-api) keys once imported (*Admin > Recovery & sign-up* edits them); `customForgotPassText` and
`registrationPassword` (a secret) are.

#### `mail`

Only while Organizr's PHP Mailer plugin is on (`PHPMAILER-enabled`). With it off, HomePort's email settings are left
as they are and the `PHPMAILER-*` keys stay in the unmapped bag (its password as the secret
`unmapped.PHPMAILER-smtpHostPassword`).

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `host` | string | `PHPMAILER-smtpHost` | empty |
| `security` | string | `PHPMAILER-smtpHostType`: `tls` is `starttls`, `ssl` is `tls`, anything else `none` | `tls` (`starttls`) |
| `port` | int | `PHPMAILER-smtpHostPort`; empty or not a port: 587, 465 or 25 by `security` | empty |
| `username` | string | `PHPMAILER-smtpHostUsername`, empty when `PHPMAILER-smtpHostAuth` is off | empty |
| `fromName` | string | `PHPMAILER-smtpHostSenderName` (left as it is when missing) | `Organizr` |
| `fromAddress` | string | `PHPMAILER-smtpHostSenderEmail` (left as it is when missing, with a warning: Organizr's default isn't a real address) | `no-reply@Organizr.tld` |
| `portalUrl` | string | `PHPMAILER-domain`, when it's an http(s) address, else empty | empty |

The password is the secret `mail.password` (removed when `PHPMAILER-smtpHostAuth` is off or the password is empty).
Like *Admin > Email*, the import never sends a password to a server it wasn't saved for: when Organizr's server
(host, port or security) differs from HomePort's saved one and HomePort's password would still be the one used (it's
read from a file, or secrets are skipped), HomePort keeps its saved server, user name and password and the report
says so. Otherwise Organizr's server and password replace HomePort's, and a full import clears HomePort's password
file reference so it can't win over Organizr's password. `portalUrl` is always set: empty when `PHPMAILER-domain` is
missing or not an http(s) address, so an address from an earlier import doesn't stay.
HomePort always checks the server's certificate, so `PHPMAILER-verifyCert` off only gets a warning, and it never
sends a password unencrypted. `PHPMAILER-debugTesting`, `-template`, `-logo` and the `-emailTemplate...` keys stay in
the unmapped bag: HomePort writes its own plain-text emails. The keys mapped here aren't config API keys once imported
(*Admin > Email* edits the section).

#### `sso.jellyfin`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `ssoJellyfin` | `false` |
| `url` | string | `jellyfinURL` | empty |
| `publicUrl` | string | `jellyfinSSOURL` | empty |
| `quickConnectForOidc` | bool | `jellyfinOIDCQuickConnect` | `true` |
| `disableCertCheck` | bool | `jellyfinDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `jellyfinUseCustomCertificate` | `false` |
| `pluginRepository` | string | `jellyfinPluginRepository` | (left out when missing) |

HomePort's own: `cookieMinutes` (0, the shared `jellyfin_credentials` cookie lives as long as the HomePort session;
see [forward-auth.md](forward-auth.md#jellyfins-cookie-without-the-built-in-gate)).

#### `sso.seerr`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `ssoOverseerr` | `false` |
| `url` | string | `overseerrURL` | empty |
| `authType` | string | `overseerrAuthType` | `auto` |
| `fallbackUser` | string | `overseerrFallbackUser` | empty |
| `disableCertCheck` | bool | `overseerrDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `overseerrUseCustomCertificate` | `false` |

#### `sso.plex`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `ssoPlex` | `false` |

#### `homepage.plex`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `plexURL` | empty |
| `tabUrl` | string | `plexTabURL` | empty |
| `tabName` | string | `plexTabName` | empty |
| `disableCertCheck` | bool | `plexDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `plexUseCustomCertificate` | `false` |
| `streams` | bool | `homepagePlexStreams` | `false` |
| `streamsGroupId` | int | `homepagePlexStreamsAuth` | `1` |
| `streamsExclude` | string | `homepagePlexStreamsExclude` | empty |
| `recent` | bool | `homepagePlexRecent` | `false` |
| `recentGroupId` | int | `homepagePlexRecentAuth` | `1` |
| `recentExclude` | string | `homepagePlexRecentExclude` | empty |
| `playlist` | bool | `homepagePlexPlaylist` | `false` |
| `playlistGroupId` | int | `homepagePlexPlaylistAuth` | `1` |
| `searchExclude` | string | `homepagePlexSearchExclude` (library section ids the search route leaves out) | empty |
| `recentlyAddedMethod` | string | `homepagePlexRecentlyAddedMethod` | `legacy` |
| `streamRefreshMs` | int | `homepageStreamRefresh` | `60000` |
| `recentRefreshMs` | int | `homepageRecentRefresh` | `60000` |
| `recentLimit` | int | `homepageRecentLimit` | `50` |
| `showStreamNames` | bool | `homepageShowStreamNames` | `false` |
| `showStreamNamesGroupId` | int | `homepageShowStreamNamesAuth` | `1` |
| `showStreamNamesWithoutIp` | bool | `homepageShowStreamNamesWithoutIp` | `false` |
| `showStreamNamesWithoutIpGroupId` | int | `homepageShowStreamNamesWithoutIpAuth` | `1` |
| `useCustomStreamNames` | bool | `homepageUseCustomStreamNames` | `false` |
| `cacheImageSize` | int | `cacheImageSize` | `2` |

#### `homepage.speedtest`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `speedtestURL` | empty |
| `header` | string | `speedtestHeader` | `Speedtest` |
| `headerToggle` | bool | `speedtestHeaderToggle` | `true` |
| `disableCertCheck` | bool | `speedtestDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `speedtestUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageSpeedtestRefresh` | `1800000` |

#### `homepage.unifi`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `unifiURL` | empty |
| `username` | string | `unifiUsername` | empty |
| `siteName` | string | `unifiSiteName` | empty |
| `disableCertCheck` | bool | `unifiDisableCertCheck` | `true` |
| `useCustomCertificate` | bool | `unifiUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageUnifiRefresh` | `600000` |

#### `homepage.qbittorrent`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `qBittorrentURL` | empty |
| `username` | string | `qBittorrentUsername` | empty |
| `hideSeeding` | bool | `qBittorrentHideSeeding` | `false` |
| `hideCompleted` | bool | `qBittorrentHideCompleted` | `false` |
| `sortOrder` | string | `qBittorrentSortOrder` | `eta` |
| `reverseSorting` | bool | `qBittorrentReverseSorting` | `false` |
| `combine` | bool | `qBittorrentCombine` | `false` |
| `apiVersion` | string | `qBittorrentApiVersion` | `1` |
| `disableCertCheck` | bool | `qBittorrentDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `qBittorrentUseCustomCertificate` | `false` |
| `refreshMs` | int | `qBittorrentRefresh` | `60000` |
| `socksEnabled` | bool | `qBittorrentSocksEnabled` | `false` |
| `socksGroupId` | int | `qBittorrentSocksAuth` | `999` |

#### `homepage.ombi`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `ombiURL` | empty |
| `alias` | bool | `ombiAlias` | `false` |
| `disableCertCheck` | bool | `ombiDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `ombiUseCustomCertificate` | `false` |
| `requestGroupId` | int | `homepageOmbiRequestAuth` | `1` |
| `limitUser` | bool | `ombiLimitUser` | `false` |
| `refreshMs` | int | `ombiRefresh` | `600000` |
| `tvDefault` | string | `ombiTvDefault` | `all` |
| `limit` | int | `ombiLimit` | `50` |
| `defaultFilterAvailable`, `defaultFilterUnavailable`, `defaultFilterApproved`, `defaultFilterUnapproved`, `defaultFilterDenied` | bool | `ombiDefaultFilterAvailable`, ... `ombiDefaultFilterDenied` | `true` |

#### `homepage.overseerr`

Seerr's (Overseerr's) URL, API key and certificate options are in `sso.seerr`: Organizr uses one `overseerrURL` and
`overseerrToken` for single sign-on and the request widget, and so does HomePort.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `requestGroupId` | int | `homepageOverseerrRequestAuth` | `1` |
| `limitUser` | bool | `overseerrLimitUser` | `false` |
| `refreshMs` | int | `overseerrRefresh` | `600000` |
| `tvDefault` | string | `overseerrTvDefault` | `all` |
| `prefer4k` | bool | `overseerrPrefer4K` | `false` |
| `limit` | int | `overseerrLimit` | `50` |
| `defaultFilterAvailable`, `defaultFilterUnavailable`, `defaultFilterApproved`, `defaultFilterUnapproved`, `defaultFilterDenied` | bool | `overseerrDefaultFilterAvailable`, ... `overseerrDefaultFilterDenied` | `true` |
#### `homepage.jellyfin`

Organizr has one `jellyfinURL`, `jellyfinToken` and pair of `jellyfin*Cert*` keys for single sign-on and the
homepage, so the importer stores them once, in `sso.jellyfin` (and the secret `sso.jellyfin.apiKey`), and the
Jellyfin widget reaches Jellyfin with those (an `apiKeyFile` there counts too). Nothing is copied into this section.
Refresh intervals (`homepageStreamRefresh`, `homepageRecentRefresh`), `homepageRecentLimit`, `cacheImageSize` and the
`homepageShowStreamNames*` keys are shared by Plex, Emby and Jellyfin in Organizr, so all three read them from
`homepage.plex`. `libraryUser` (whose libraries the card shows; empty = the first administrator) is HomePort's own.
It limits the card to the libraries that account can open, grouped views included (checked through each item's parent
folders, failing closed), and to the items it may see there: each item is looked up as that account within its library,
so the account's parental rating and blocked tags apply on Jellyfin 10.8 too. Emby names no parent folders for a music
album, so an album is looked up as that account by type in each library the account can open instead.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `streams` | bool | `homepageJellyfinStreams` | `false` |
| `streamsGroupId` | int | `homepageJellyStreamsAuth` | `1` |
| `recent` | bool | `homepageJellyfinRecent` | `false` |
| `recentGroupId` | int | `homepageJellyfinRecentAuth` | `1` |
| `link` | string | `homepageJellyfinLink` | (left out when missing; empty = HomePort's own link) |
| `tabUrl` | string | `jellyfinTabURL` | (left out when missing) |
| `tabName` | string | `jellyfinTabName` | empty |

#### `homepage.emby`

The shared keys and `libraryUser` work as for `homepage.jellyfin`.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `embyURL` | empty |
| `disableCertCheck` | bool | `embyDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `embyUseCustomCertificate` | `false` |
| `streams` | bool | `homepageEmbyStreams` | `false` |
| `streamsGroupId` | int | `homepageEmbyStreamsAuth` | `1` |
| `recent` | bool | `homepageEmbyRecent` | `false` |
| `recentGroupId` | int | `homepageEmbyRecentAuth` | `1` |
| `link` | string | `homepageEmbyLink` | (left out when missing; empty = HomePort's own link) |
| `tabUrl` | string | `embyTabURL` | empty |
| `tabName` | string | `embyTabName` | empty |

#### `homepage.sonarr`, `homepage.radarr`, `homepage.lidarr`

`url` may list several servers, comma separated; the API key secret then holds one key per URL, in the same order (as
Organizr keeps them). They pair up by position, so an empty place (`,secondKey`) means no key for that server, which
then isn't called. `<app>Icon`, `<app>CalendarLink`, `<app>FrameTarget` and `<app>Socks*` stay in the unmapped bag.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `sonarrURL`, `radarrURL`, `lidarrURL` | empty |
| `unmonitored` | bool | `sonarrUnmonitored`, `radarrUnmonitored` (Lidarr has none) | `false` |
| `physicalRelease` | bool | `radarrPhysicalRelease` (Radarr only) | `true` |
| `digitalRelease` | bool | `radarrDigitalRelease` (Radarr only) | `false` |
| `cinemaRelease` | bool | `radarrCinemaRelease` (Radarr only) | `false` |
| `disableCertCheck` | bool | `<app>DisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `<app>UseCustomCertificate` | `false` |
| `queueRefreshMs` | int | `homepageSonarrQueueRefresh`, `homepageRadarrQueueRefresh` (Lidarr has none) | `60000` |

`calendarRefreshMs` (the upcoming card's refresh, default `60000`) is HomePort's own and has no Organizr key.

#### `homepage.calendar`

The calendar card's settings. The window is shared by every app that feeds a calendar. The iCal feed addresses can hold a
private key, so `calendariCal` is the secret `homepage.calendar.ical` (below), comma separated as Organizr keeps it;
the feeds' names, colours and groups (`icalFeeds`), the source colours and the feeds' certificate options are
HomePort's own. `calendarLocale` stays in the unmapped bag (HomePort uses the visitor's browser language).

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `pastDays` | int | `calendarStart` | `14` |
| `futureDays` | int | `calendarEnd` | `14` |
| `defaultView` | string | `calendarDefault` | `month` |
| `firstDay` | int | `calendarFirstDay` | `1` |
| `timeFormat` | string | `calendarTimeFormat` | `h(:mm)t` |
| `limit` | int | `calendarLimit` | `1000` |
| `refreshMs` | int | `calendarRefresh` | `60000` |

#### `homepage.couchpotato`, `homepage.sickrage`

As for Sonarr: `url` may list several servers, comma separated, and the token secret holds one API key per URL, in the
same order. The calendar window is `homepage.calendar`'s. `refreshMs` (the card's refresh, default `60000`) is HomePort's
own.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `couchpotatoURL`, `sickrageURL` | empty |
| `disableCertCheck` | bool | `couchpotatoDisableCertCheck`, `sickrageDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `couchpotatoUseCustomCertificate`, `sickrageUseCustomCertificate` | `false` |

#### `homepage.trakt`

The client secret and the account's tokens are secrets (below). `redirectUri` (the redirect URI the account was linked
with, used again to renew the tokens) and `refreshMs` (default `600000`) are HomePort's own.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `clientId` | string | `traktClientId` | empty |
| `pastDays` | int | `calendarStartTrakt` | `14` |
| `futureDays` | int | `calendarEndTrakt` | `14` |
| `accessTokenExpires` | string | `traktAccessTokenExpires` (kept as written; HomePort writes an ISO 8601 time and reads that or a Unix time) | empty |

#### `homepage.embylivetvtracker`

The Emby Live TV card uses `homepage.emby`'s server and API key (`embyURL`, `embyToken`). Organizr's
`homepageEmbyLiveTVTrackerRefresh` (default `5`, unit unknown) and `homepageEmbyLiveTVTrackerDebug` stay in the unmapped
bag; the card's `refreshMs` defaults to `60000`.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `daysShown` | int | `homepageEmbyLiveTVTrackerDaysShown` | `7` |
| `compactView` | bool | `homepageEmbyLiveTVTrackerCompactView` | `false` |
| `showDuration` | bool | `homepageEmbyLiveTVTrackerShowDuration` | `true` |
| `showSeriesInfo` | bool | `homepageEmbyLiveTVTrackerShowSeriesInfo` | `true` |
| `showUserInfo` | bool | `homepageEmbyLiveTVTrackerShowUserInfo` (kept; Emby's Live TV answers name no user to show) | `false` |
| `maxItems` | int | `homepageEmbyLiveTVTrackerMaxItems` | `10` |
| `showCompleted` | bool | `homepageEmbyLiveTVTrackerShowCompleted` | `true` |
| `maxCompletedItems` | int | `homepageEmbyLiveTVTrackerMaxCompletedItems` | `5` |

#### `homepage.jellystat`

HomePort's server calls `internalUrl` when it's set, else `url`; the frame (display mode `iframe`) shows `url`. The API
key is bound to both addresses. Organizr's `homepageJellyStatRefresh` (default `5`, unit unknown) stays in the unmapped
bag; the card's `refreshMs` defaults to `300000`.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `jellyStatURL` | empty |
| `internalUrl` | string | `jellyStatInternalURL` | empty |
| `disableCertCheck` | bool | `jellyStatDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `jellyStatUseCustomCertificate` | `false` |
| `displayMode` | string | `homepageJellyStatDisplayMode` (`native` or `iframe`) | `native` |
| `days` | int | `homepageJellyStatDays` | `30` |
| `showLibraries` | bool | `homepageJellyStatShowLibraries` | `true` |
| `showUsers` | bool | `homepageJellyStatShowUsers` | `true` |
| `showMostWatched` | bool | `homepageJellyStatShowMostWatched` | `true` |
| `showRecentActivity` | bool | `homepageJellyStatShowRecentActivity` | `true` |
| `maxItems` | int | `homepageJellyStatMaxItems` | `10` |
| `showMostWatchedMovies` | bool | `homepageJellyStatShowMostWatchedMovies` | `true` |
| `showMostWatchedShows` | bool | `homepageJellyStatShowMostWatchedShows` | `true` |
| `showMostListenedMusic` | bool | `homepageJellyStatShowMostListenedMusic` | `true` |
| `mostWatchedCount` | int | `homepageJellyStatMostWatchedCount` | `10` |
| `iframeHeight` | int | `homepageJellyStatIframeHeight` | `800` |
| `iframeScrolling` | bool | `homepageJellyStatIframeScrolling` | `true` |

#### `homepage.sabnzbd`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `sabnzbdURL` (a comma-separated list is kept as is; the widget uses the first URL and the first API key, and the settings page shows and saves only the first URL) | empty |
| `combine` | bool | `sabnzbdCombine` | `false` |
| `disableCertCheck` | bool | `sabnzbdDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `sabnzbdUseCustomCertificate` | `false` |
| `refreshMs` | int | `sabnzbdRefresh` | `60000` |
| `socksEnabled` | bool | `sabnzbdSocksEnabled` | `false` |
| `socksGroupId` | int | `sabnzbdSocksAuth` | `999` |

#### `homepage.nzbget`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `nzbgetURL` | empty |
| `username` | string | `nzbgetUsername` | empty |
| `combine` | bool | `nzbgetCombine` | `false` |
| `disableCertCheck` | bool | `nzbgetDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `nzbgetUseCustomCertificate` | `true` |
| `refreshMs` | int | `nzbgetRefresh` | `60000` |
| `socksEnabled` | bool | `nzbgetSocksEnabled` | `false` |
| `socksGroupId` | int | `nzbgetSocksAuth` | `999` |

#### `homepage.transmission`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `transmissionURL` | empty |
| `username` | string | `transmissionUsername` | empty |
| `hideSeeding` | bool | `transmissionHideSeeding` | `false` |
| `hideCompleted` | bool | `transmissionHideCompleted` | `false` |
| `combine` | bool | `transmissionCombine` | `false` |
| `disableCertCheck` | bool | `transmissionDisableCertCheck` | `true` |
| `useCustomCertificate` | bool | `transmissionUseCustomCertificate` | `false` |
| `refreshMs` | int | `transmissionRefresh` | `60000` |

#### `homepage.deluge`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `delugeURL` | empty |
| `hideSeeding` | bool | `delugeHideSeeding` | `false` |
| `hideCompleted` | bool | `delugeHideCompleted` | `false` |
| `hideStatus` | bool | `delugeHideStatus` | `true` |
| `combine` | bool | `delugeCombine` | `false` |
| `disableCertCheck` | bool | `delugeDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `delugeUseCustomCertificate` | `false` |
| `refreshMs` | int | `delugeRefresh` | `60000` |

#### `homepage.rtorrent`

`urlOverride`, when set, is the full XML-RPC address the widget calls (and sends the password to), path, trailing
slash and query kept as typed, instead of `<url>/RPC2`. Changing it to any other request URI, even on the same host,
needs the password again. Organizr's other two forms become a full `urlOverride` on import: an `rTorrentURL` ending in
`.php` (ruTorrent's httprpc plugin, which Organizr calls as it is) and an `rTorrentURLOverride` that is only a path
(starting with `/`, which Organizr adds to the URL). When those don't make a usable address the report says so.
`sortOrder` is read case-insensitively; one the settings page doesn't offer sorts (and shows) as `datea`.
`ignoreLabel` may list several labels, comma separated. A `limit` of 0 lists up to 1,000 torrents, as in Organizr.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `rTorrentURL` | empty |
| `urlOverride` | string | `rTorrentURLOverride` | empty |
| `username` | string | `rTorrentUsername` | empty |
| `hideSeeding` | bool | `rTorrentHideSeeding` | `false` |
| `hideCompleted` | bool | `rTorrentHideCompleted` | `false` |
| `sortOrder` | string | `rTorrentSortOrder` | `datea` |
| `reverseSorting` | bool | `rTorrentReverseSorting` | `false` |
| `combine` | bool | `rTorrentCombine` | `false` |
| `ignoreLabel` | string | `rTorrentIgnoreLabel` | empty |
| `disableCertCheck` | bool | `rTorrentDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `rTorrentUseCustomCertificate` | `false` |
| `limit` | int | `rTorrentLimit` | `200` |
| `refreshMs` | int | `rTorrentRefresh` | `60000` |

#### `homepage.utorrent`

`uTorrentToken` and `uTorrentCookie` are Organizr's cached WebUI session; HomePort keeps its own in memory, so they
stay in the unmapped bag (as `unmapped.<key>` secrets).

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `uTorrentURL` | empty |
| `username` | string | `uTorrentUsername` | empty |
| `hideSeeding` | bool | `uTorrentHideSeeding` | `false` |
| `hideCompleted` | bool | `uTorrentHideCompleted` | `false` |
| `combine` | bool | `uTorrentCombine` | `false` |
| `disableCertCheck` | bool | `uTorrentDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `uTorrentUseCustomCertificate` | `false` |
| `refreshMs` | int | `uTorrentRefresh` | `60000` |

#### `homepage.jdownloader`

`url` is the address of a MyJD-API bridge, not of JDownloader; `username` and the password are the bridge's login.
The bridge is asked at `url` exactly as typed (`.../api/myjd` and `.../api/myjd/` are different addresses), and adding
or dropping that trailing slash needs the password again.

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `jdownloaderURL` | empty |
| `username` | string | `jdownloaderUsername` | empty |
| `combine` | bool | `jdownloaderCombine` | `false` |
| `disableCertCheck` | bool | `jdownloaderDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `jdownloaderUseCustomCertificate` | `false` |
| `refreshMs` | int | `jdownloaderRefresh` | `60000` |

#### `homepage.tautulli`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `tautulliURL` (Organizr allows a comma separated list; HomePort uses the first URL and the first key, and the settings page shows and saves only the first URL) | empty |
| `disableCertCheck` | bool | `tautulliDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `tautulliUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageTautulliRefresh` | `60000` |
| `libraryGroupId` | int | `homepageTautulliLibraryAuth` | `1` |
| `libraryStatsExclude` | string | `homepageTautulliLibraryStatsExclude` (library section ids) | empty |
| `viewsGroupId` | int | `homepageTautulliViewsAuth` | `1` |
| `viewingStatsExclude` | string | `homepageTautulliViewingStatsExclude` (library section ids) | empty |
| `miscGroupId` | int | `homepageTautulliMiscAuth` | `1` |
| `libraries` | bool | `tautulliLibraries` | `true` |
| `topMovies` | bool | `tautulliTopMovies` | `true` |
| `topTv` | bool | `tautulliTopTV` | `true` |
| `topUsers` | bool | `tautulliTopUsers` | `true` |
| `topPlatforms` | bool | `tautulliTopPlatforms` | `true` |
| `popularMovies` | bool | `tautulliPopularMovies` | `true` |
| `popularTv` | bool | `tautulliPopularTV` | `true` |
| `header` | string | `tautulliHeader` | `Tautulli` |
| `headerToggle` | bool | `tautulliHeaderToggle` | `true` |
| `friendlyName` | bool | `tautulliFriendlyName` | `true` |
| `socksEnabled` | bool | `tautulliSocksEnabled` | `false` |
| `socksGroupId` | int | `tautulliSocksAuth` | `999` |

The same connection gives the Plex card's now playing Tautulli's friendly names when `homepage.plex`
`useCustomStreamNames` is on. HomePort keeps them in memory (ten minutes) instead of writing
`homepageCustomStreamNames`, which stays in the unmapped bag as imported.

#### `homepage.uptimekuma`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `uptimeKumaURL` | empty |
| `header` | string | `homepageUptimeKumaHeader` | `Uptime Kuma` |
| `headerToggle` | bool | `homepageUptimeKumaHeaderToggle` | `true` |
| `compact` | bool | `homepageUptimeKumaCompact` | `true` |
| `showLatency` | bool | `homepageUptimeKumaShowLatency` | `true` |
| `refreshMs` | int | `homepageUptimeKumaRefresh` | `60000` |

Organizr has no certificate options for Uptime Kuma; HomePort's `disableCertCheck` and `useCustomCertificate` (default
`false`) are set on the widget's admin page only.

#### `homepage.healthchecks`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `healthChecksURL` | `https://healthchecks.io/api/v1/checks/` |
| `tags` | string | `healthChecksTags` | empty |
| `showDesc` | bool | `homepageHealthChecksShowDesc` | `false` |
| `showTags` | bool | `homepageHealthChecksShowTags` | `false` |
| `disableCertCheck` | bool | `healthChecksDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `healthChecksUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageHealthChecksRefresh` | `60000` |

`url` is the API's checks endpoint and, as in Organizr, may be a comma-separated list (up to 5) with one key per URL in
`healthChecksToken`, same order. `tags` are separated by spaces or commas; a check needs all of them.

#### `homepage.netdata`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `netdataURL` | empty |
| `disableCertCheck` | bool | `netdataDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `netdataUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageNetdataRefresh` | `10000` |
| `custom` | object | `netdataCustom` | `{}` |

#### `homepage.netdata.chart1` ... `homepage.netdata.chart7`

One section per chart slot `<n>` (1 to 7):

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `netdata<n>Enabled` | `false` |
| `title` | string | `netdata<n>Title` | empty |
| `chart` | string | `netdata<n>Chart` | empty |
| `data` | string | `netdata<n>Data` | empty |
| `colour` | string | `netdata<n>Colour` | empty |
| `size` | string | `netdata<n>Size` | empty |
| `sm`, `md`, `lg` | bool | `netdata<n>sm`, `netdata<n>md`, `netdata<n>lg` | `true` |

HomePort reads `data` as a built-in metric (`cpu`, `ram`, `swap`, `disk-space`, `disk-read`, `disk-write`, `net-in`,
`net-out`, `load`) or the name of an entry in `custom`, which is
`{"<name>": {"chart": "net.eth0", "dimensions": "received", "units": "kilobits/s", "percentage": false, "max": 1000}}`
(`chart` required). `chart` is how it's drawn: `gauge` (also anything unknown), `easypiechart` (a ring) or `line`.
`colour` is a hex colour, `size` `sm`, `md` or `lg`, and `sm`/`md`/`lg` show the chart on phones, tablets and large
screens. Values HomePort doesn't understand are kept as imported and show as "Unknown data" (or the default) on the card.

#### `homepage.pihole`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `piholeURL` (one URL, or up to four separated by commas) | empty |
| `combine` | bool | `homepagePiholeCombine` | `false` |
| `headerToggle` | bool | `piholeHeaderToggle` | `true` |
| `refreshMs` | int | `homepagePiholeRefresh` | `10000` |

HomePort-only properties (no Organizr key, edited on the admin page): `showTopBlocked` (`true`), `disableCertCheck`
(`false`), `useCustomCertificate` (`false`).

#### `homepage.adguard`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `adguardURL` | empty |
| `username` | string | `adGuardUsername` | empty |
| `combine` | bool | `homepageAdGuardCombine` (kept, not used by HomePort's card) | `false` |
| `queriesToggle` | bool | `adguardQueriesToggle` | `true` |
| `queriesBlockedToggle` | bool | `adguardQueriesBlockedToggle` | `true` |
| `percentToggle` | bool | `adguardPercentToggle` | `true` |
| `processingToggle` | bool | `adguardProcessingToggle` | `true` |
| `domainListToggle` | bool | `adguardDomainListToggle` | `false` |
| `headerToggle` | bool | `adguardHeaderToggle` | `true` |
| `refreshMs` | int | `homepageAdGuardRefresh` | `10000` |

HomePort-only properties (no Organizr key, edited on the admin page): `disableCertCheck` (`false`),
`useCustomCertificate` (`false`).

#### `homepage.customhtml01` ... `homepage.customhtml08`

One section per custom HTML block `<nn>` (01 to 08):

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `html` | string | `customHTML<nn>` | empty |

HomePort-only properties (no Organizr key, edited on the admin page): `title` (empty), `allowScripts` (`false`) and
`height` (`240`, pixels). HomePort shows each block in its own sandboxed frame instead of in the page (see
[development.md](development.md#homepage-widgets)), so a block's scripts only run when an admin turns `allowScripts` on.

#### `homepage.weather`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `latitude` | string | `homepageWeatherAndAirLatitude` | empty |
| `longitude` | string | `homepageWeatherAndAirLongitude` | empty |
| `units` | string | `homepageWeatherAndAirUnits` | `imperial` |
| `weatherEnabled` | bool | `homepageWeatherAndAirWeatherEnabled` | `false` |
| `airQualityEnabled` | bool | `homepageWeatherAndAirAirQualityEnabled` | `false` |
| `pollenEnabled` | bool | `homepageWeatherAndAirPollenEnabled` | `false` |
| `header` | string | `homepageWeatherAndAirWeatherHeader` | empty |
| `headerToggle` | bool | `homepageWeatherAndAirWeatherHeaderToggle` | `false` |
| `refreshMs` | int | `homepageWeatherAndAirRefresh` | `3600000` |

HomePort reads the weather from Open-Meteo, which needs no key, so `breezometerToken` isn't mapped (it stays an
`unmapped.breezometerToken` secret). A section nobody saved runs with the weather and air quality on and pollen off.

#### `homepage.monitorr`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `monitorrURL` | empty |
| `header` | string | `monitorrHeader` | `Monitorr` |
| `headerToggle` | bool | `monitorrHeaderToggle` | `true` |
| `compact` | bool | `monitorrCompact` | `false` |
| `disableCertCheck` | bool | `monitorrDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `monitorrUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageMonitorrRefresh` | `60000` |

#### `homepage.prompage`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `promPageURL` | empty |
| `header` | string | `homepagePromPageHeader` | `Status Page` |
| `headerToggle` | bool | `homepagePromPageHeaderToggle` | `true` |
| `compact` | bool | `homepagePromPageCompact` | `true` |
| `showUptime` | bool | `homepagePromPageShowUptime` | `true` |
| `refreshMs` | int | `homepagePromPageRefresh` | `60000` |

HomePort-only properties (no Organizr key, edited on the admin page): `disableCertCheck` (`false`),
`useCustomCertificate` (`false`).

#### `homepage.donate`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `productId` | string | `homepageDonateProductID` | empty |
| `heading` | string | `homepageDonateCustomizeHeading` | (left out when missing) |
| `description` | string | `homepageDonateCustomizeDescription` | (left out when missing) |
| `minimum` | int | `homepageDonateMinimum` (cents) | `100` |
| `showUserHistory` | bool | `homepageDonateShowUserHistory` | `false` |

HomePort-only property (no Organizr key, edited on the admin page): `currency` (`usd`).

#### `homepage.jackett`, `homepage.prowlarr`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `jackettURL`, `prowlarrURL` | empty |
| `disableCertCheck` | bool | `jackettDisableCertCheck`, `prowlarrDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `jackettUseCustomCertificate`, `prowlarrUseCustomCertificate` | `false` |
| `blackholeDownload` | bool | `homepageJackettBackholeDownload`, `homepageProwlarrBackholeDownload` | `false` |

For Prowlarr the lower-case keys are the ones Organizr reads; its defaults file also has `ProwlarrURL`, `ProwlarrToken`,
`ProwlarrDisableCertCheck` and `ProwlarrUseCustomCertificate`, which stay in the unmapped bag (the token as the secret
`unmapped.ProwlarrToken`). `blackholeDownload` lets Admins and Co-Admins send a search result on: Jackett saves it in
its blackhole folder, Prowlarr hands it to its download client. A Prowlarr result is sent with a token that only works
for 30 minutes and only with the URL, certificate options and API key that found it, so changing those makes earlier
results unsendable (search again). `refreshMs` (how often the card reloads; unset uses the
widget's default) is HomePort's own and has no Organizr key.

#### `homepage.octoprint`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `url` | string | `octoprintURL` | empty |
| `header` | string | `octoprintHeader` | `Octoprint` |
| `headerToggle` | bool | `octoprintHeaderToggle` | `true` |
| `disableCertCheck` | bool | `octoprintDisableCertCheck` | `false` |
| `useCustomCertificate` | bool | `octoprintUseCustomCertificate` | `false` |
| `refreshMs` | int | `homepageOctoprintRefresh` | `10000` |

#### `bookmarks`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `pluginEnabled` | bool | `BOOKMARK-enabled` | `false` |
| `header` | string | `homepageBookmarksHeader` | (left out when missing) |
| `headerToggle` | bool | `homepageBookmarksHeaderToggle` | (left out when missing) |
| `refreshMs` | int | `homepageBookmarksRefresh` | `3600000` |

#### `speedtest`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `SPEEDTEST-enabled` | `false` |
| `menuGroupId` | int | `SPEEDTEST-Auth-include` | `1` |

#### `chat`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `CHAT-enabled` | `false` |
| `groupId` | int | `CHAT-Auth-include` | `1` |
| `messageLoadLimit` | int | `CHAT-messageLoadLimit` | `200` |

HomePort's own: `retentionDays` (0). Pusher's keys (`CHAT-authKey-include`, `-appID-include`, `-cluster-include`,
`CHAT-secret`, `CHAT-useSSL`), the sounds and `CHAT-userRefreshTimeout` stay in the unmapped bag (secret-looking ones
as `unmapped.<key>` secrets): HomePort's chat doesn't use Pusher ([plugins.md](plugins.md#chat)).

#### `healthchecks`

The HealthChecks plugin (not the `homepage.healthchecks` widget).

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `HEALTHCHECKS-enabled` | `false` |
| `pingUrl` | string | `HEALTHCHECKS-PingURL` | `https://hc-ping.com/` |
| `items` | string | `HEALTHCHECKS-all-items` | empty |
| `unauthorizedIsUp` | bool | `HEALTHCHECKS-401-enabled` | `false` |
| `forbiddenIsUp` | bool | `HEALTHCHECKS-403-enabled` | `false` |
| `runGroupId` | int | `HEALTHCHECKS-Auth-include` | `1` |
| `cronEnabled` | bool | `HEALTHCHECKS-cron-run-enabled` | `false` |
| `cronSchedule` | string | `HEALTHCHECKS-cron-run-schedule` | `*/5 * * * *` |

`items` is the services list as JSON text; given as a PHP array in `config.php`, it's stored as its JSON.

#### `invites`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `INVITES-enabled` | `false` |
| `manageGroupId` | int | `INVITES-Auth-include` | `1` |
| `maximumInvites` | int | `INVITES-maximum-invites` | `0` |
| `allowDelete` | bool | `INVITES-allow-delete-include` | `false` |

HomePort's own: `defaultGroupId` (null, the default group) and `expiryDays` (7). Plex, Emby, Komga and Nextcloud keys
(`INVITES-type-include`, `INVITES-plexLibraries`, ..., `INVITES-allow-delete`, `INVITES-dbVersion`) stay in the
unmapped bag, their passwords and API key as `unmapped.<key>` secrets.

#### `shuckstop`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `enabled` | bool | `SHUCKSTOP-enabled` | `false` |
| `cronEnabled` | bool | `SHUCKSTOP-cron-run-enabled` | `false` |
| `cronSchedule` | string | `SHUCKSTOP-cron-run-schedule` | `*/5 * * * *` |
| `emails` | string | `SHUCKSTOP-emails` | empty |
| `easystore`, `myBook`, `elements` | bool | `SHUCKSTOP-easystore`, `SHUCKSTOP-my-book`, `SHUCKSTOP-elements` | `false` |
| `tb8` ... `tb20` | bool | `SHUCKSTOP-8` ... `SHUCKSTOP-20` | `false` |

HomePort's own: `feedUrl` (empty), the deal list it reads ([plugins.md](plugins.md#shuckstop)).

#### `compat`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `uuid` | string | `uuid` | (left out when missing) |
| `forwardAuthRedirect` | bool | `traefikAuthEnable` | `false` |
| `forwardAuthRedirectUrl` | string | `traefikDomainOverride` | empty |

#### `portal`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `title` | string | `title` | (left out when missing) |
| `unsortedTabs` | string | `unsortedTabs` | `top` |
| `sandbox` | string | `sandbox` | (Organizr's list, see settings.md) |
| `iframeAllow` | string | `iframeAllow` | (Organizr's list, see settings.md) |
| `expandCategoriesByDefault` | bool | `expandCategoriesByDefault` | `false` |
| `autoCollapseCategories` | bool | `autoCollapseCategories` | `false` |
| `autoExpandNavBar` | bool | `autoExpandNavBar` | `true` |

`sandbox` and `iframeAllow` stay comma-separated strings, as Organizr stores them. Only tabs set to the Compatible iframe
security use them (without camera, microphone and screen capture); imported tabs start as Recommended, see
[development.md](development.md#iframe-security).

#### `avatars`

| Property | Type | From | Organizr default |
| --- | --- | --- | --- |
| `sync` | bool | `syncUserAvatars` | `true` |
| `overwrite` | bool | `syncUserAvatarsOverwrite` | `false` |
| `fromDirectory` | bool | `syncUserAvatarsFromDirectory` | `true` |
| `gravatar` | bool | none | On when it was never saved, so an install from before the switch keeps its pictures. A new install starts with it saved as off, and an import doesn't change it. |
| `cronEnabled` | bool | `avatarSyncCronEnabled` | `false` |
| `cronSchedule` | string | `avatarSyncCronSchedule` | `30 3 * * *` |

### Homepage widgets

One `HomepageItems` row per widget whose `homepage<X>Enabled` key is in `config.php` or that HomePort already has.
Organizr leaves out keys that equal their default, so a missing key means the default (off, group 1): importing
again after a widget was turned off in Organizr turns it off here too. Its settings are in the
`homepage.<x>` sections above.

| `Type` | `Enabled` from | `RequiredGroupId` from (default 1) | `Order` from (lowest wins; a left-out key counts with its default) |
| --- | --- | --- | --- |
| `plex` | `homepagePlexEnabled` | `homepagePlexAuth` | `homepageOrderplexnowplaying` (8), `homepageOrderplexrecent` (9), `homepageOrderplexplaylist` (10) |
| `speedtest` | `homepageSpeedtestEnabled` | `homepageSpeedtestAuth` | `homepageOrderSpeedtest` (24) |
| `unifi` | `homepageUnifiEnabled` | `homepageUnifiAuth` | `homepageOrderunifi` (19) |
| `qbittorrent` | `homepageqBittorrentEnabled` | `homepageqBittorrentAuth` | `homepageOrderqBittorrent` (4) |
| `emby` | `homepageEmbyEnabled` | `homepageEmbyAuth` | `homepageOrderembynowplaying` (11), `homepageOrderembyrecent` (12) |
| `jellyfin` | `homepageJellyfinEnabled` | `homepageJellyfinAuth` | `homepageOrderjellyfinnowplaying` (29), `homepageOrderjellyfinrecent` (30) |
| `sabnzbd` | `homepageSabnzbdEnabled` | `homepageSabnzbdAuth` | `homepageOrdersabnzbd` (7) |
| `nzbget` | `homepageNzbgetEnabled` | `homepageNzbgetAuth` | `homepageOrdernzbget` (6) |
| `transmission` | `homepageTransmissionEnabled` | `homepageTransmissionAuth` | `homepageOrdertransmission` (3) |
| `deluge` | `homepageDelugeEnabled` | `homepageDelugeAuth` | `homepageOrderdeluge` (5) |
| `rtorrent` | `homepagerTorrentEnabled` | `homepagerTorrentAuth` | `homepageOrderrTorrent` (15) |
| `jdownloader` | `homepageJdownloaderEnabled` | `homepageJdownloaderAuth` | `homepageOrderjdownloader` (18) |
| `utorrent` | `homepageuTorrentEnabled` | `homepageuTorrentAuth` | `homepageOrderuTorrent` (38) |
| `tautulli` | `homepageTautulliEnabled` | `homepageTautulliAuth` | `homepageOrdertautulli` (21) |
| `pihole` | `homepagePiholeEnabled` | `homepagePiholeAuth` | `homepageOrderPihole` (20) |
| `adguard` | `homepageAdGuardEnabled` | `homepageAdGuardAuth` | `homepageOrderAdguard` (42) |
| `bookmarks` | `homepageBookmarksEnabled` | `homepageBookmarksAuth` | `homepageOrderBookmarks` (40) |
| `ombi` | `homepageOmbiEnabled` | `homepageOmbiAuth` | `homepageOrderombi` (13) |
| `overseerr` | `homepageOverseerrEnabled` | `homepageOverseerrAuth` | `homepageOrderoverseerr` (39) |
| `calendar` | `homepageCalendarEnabled` | `homepageCalendarAuth` | `homepageOrdercalendar` (14) |
| `sonarr` | `homepageSonarrEnabled` | `homepageSonarrAuth` | none (see below) |
| `radarr` | `homepageRadarrEnabled` | `homepageRadarrAuth` | none (see below) |
| `lidarr` | `homepageLidarrEnabled` | `homepageLidarrAuth` | none (see below) |
| `sonarrqueue` | `homepageSonarrQueueEnabled` | `homepageSonarrQueueAuth` | `homepageOrderSonarrQueue` (26) |
| `radarrqueue` | `homepageRadarrQueueEnabled` | `homepageRadarrQueueAuth` | `homepageOrderRadarrQueue` (27) |

Organizr shows Sonarr's, Radarr's and Lidarr's calendars (and CouchPotato's, SickRage's and Trakt's) inside its calendar item,
so they have no order key of their own: a new row goes to position 14 (the calendar's default) and an existing one keeps its place. In HomePort
each is a card of upcoming episodes, movies or albums, and a source of the calendar. Lidarr's queue card (`lidarrqueue`) is HomePort's own, so the
importer never creates it.
| `healthchecks` | `homepageHealthChecksEnabled` | `homepageHealthChecksAuth` | `homepageOrderhealthchecks` (17) |
| `netdata` | `homepageNetdataEnabled` | `homepageNetdataAuth` | `homepageOrderNetdata` (25) |
| `uptimekuma` | `homepageUptimeKumaEnabled` | `homepageUptimeKumaAuth` | `homepageOrderUptimeKuma` (44) |
| `couchpotato` | `homepageCouchpotatoEnabled` | `homepageCouchpotatoAuth` | none (as Sonarr's) |
| `sickrage` | `homepageSickrageEnabled` | `homepageSickrageAuth` | none (as Sonarr's) |
| `trakt` | `homepageTraktEnabled` | `homepageTraktAuth` | none (as Sonarr's) |
| `embylivetvtracker` | `homepageEmbyLiveTVTrackerEnabled` | `homepageEmbyLiveTVTrackerAuth` | `homepageOrderEmbyLiveTVTracker` (46) |
| `jellystat` | `homepageJellyStatEnabled` | `homepageJellyStatAuth` | `homepageOrderJellyStat` (48) |
| `customhtml01` ... `customhtml08` | `homepageCustomHTML<nn>Enabled` | `homepageCustomHTML<nn>Auth` | `homepageOrdercustomhtml<nn>` (01: 1, 02: 2, 03 to 08: 32 to 37) |
| `weather` | `homepageWeatherAndAirEnabled` | `homepageWeatherAndAirAuth` | `homepageOrderWeatherAndAir` (23) |
| `monitorr` | `homepageMonitorrEnabled` | `homepageMonitorrAuth` | `homepageOrderMonitorr` (22) |
| `prompage` | `homepagePromPageEnabled` | `homepagePromPageAuth` (HomePort's, default 999) | `homepageOrderPromPage` (45) |
| `donate` | `homepageDonateEnabled` | `homepageDonateAuth` (default 999) | `homepageOrderDonate` (41) |
| `octoprint` | `homepageOctoprintEnabled` | `homepageOctoprintAuth` | `homepageOrderOctoprint` (28) |
| `jackett` | `homepageJackettEnabled` | `homepageJackettAuth` | `homepageOrderJackett` (31) |
| `prowlarr` | `homepageProwlarrEnabled` | `homepageProwlarrAuth` | `homepageOrderProwlarr` (43) |

Organizr's PromPage route only checks its switch, so everyone sees it; HomePort gives it a group like every widget, under
the key `homepagePromPageAuth`, which reads 999 (everyone) until set. Donate's group defaults to 999 in Organizr too, so
a left-out `homepageDonateAuth` imports as 999, not 1. Organizr's Misc settings have no widget: they only hold the
YouTube key below.

## Secrets

Re-protected with HomePort's `SecretStore` (Data Protection) straight away; nothing keeps Organizr's encryption.
Keys whose name contains `password` are decrypted as [data-model.md §3](spec/data-model.md) describes. One that
doesn't decrypt was most likely never encrypted (for example a wizard-stored value): it's stored as written and the
report flags it. The other secrets are stored in clear in `config.php` and taken as they are. A mapped credential that is empty or left
out of `config.php` removes the stored secret, and so does a TOTP secret or Plex token a user no longer has (unless
secrets are skipped).

A credential HomePort keeps must not follow an address the import changes: with `--skip-secrets` that is every stored
credential, and in a full import a credential HomePort reads from a file (`sso.jellyfin.apiKeyFile`,
`sso.seerr.apiKeyFile` and `fallbackPasswordFile`, an OIDC provider's `clientSecretFile`), which wins over the
imported secret at runtime. Wherever such a credential would then go to another address or with weaker TLS (the rule
`PUT /api/v2/config` applies, for every widget, single sign-on app, the directory's bind password with `ldap.hosts`,
`useSsl` and `useStartTls`, and each `oidc.<provider>` client secret with its discovery URL, or Entra's tenant when
there's none), the import keeps HomePort's saved address and TLS options for it and the report lists each section kept
that way. Every secret sent to a kept address stays as HomePort has it too, neither replaced by Organizr's nor removed
(Organizr's credentials belong to Organizr's address), and the report names each config key not imported for that
reason. So do the settings naming whom those secrets belong to there (a binding's `username`, Seerr's `fallbackUser`,
the directory's `bindUsername`, an OIDC provider's `clientId` and `tenantId`), so a kept secret is never paired with
Organizr's account. Change them on the admin page and enter the credential again to use Organizr's.

| Secret | From |
| --- | --- |
| `ldap.bindPassword` | `ldapBindPassword` |
| `oidc.entra.clientSecret` | `oidcEntraClientSecret` |
| `oidc.synology.clientSecret` | `oidcSynologyClientSecret` |
| `sso.jellyfin.apiKey` | `jellyfinToken` (also the Jellyfin homepage widget's key) |
| `sso.seerr.apiKey` | `overseerrToken` |
| `sso.seerr.fallbackPassword` | `overseerrFallbackPassword` |
| `homepage.plex.token` | `plexToken` |
| `homepage.plex.machineId` | `plexID` |
| `homepage.unifi.password` | `unifiPassword` |
| `homepage.qbittorrent.password` | `qBittorrentPassword` |
| `homepage.ombi.apiKey` | `ombiToken` |
| `homepage.emby.apiKey` | `embyToken` |
| `homepage.sonarr.token`, `homepage.radarr.token`, `homepage.lidarr.token` | `sonarrToken`, `radarrToken`, `lidarrToken` (one key per URL, comma separated) |
| `homepage.calendar.ical` | `calendariCal` (the iCal feed addresses, comma separated) |
| `homepage.sabnzbd.apiKey` | `sabnzbdToken` |
| `homepage.nzbget.password` | `nzbgetPassword` |
| `homepage.transmission.password` | `transmissionPassword` |
| `homepage.deluge.password` | `delugePassword` |
| `homepage.rtorrent.password` | `rTorrentPassword` |
| `homepage.utorrent.password` | `uTorrentPassword` |
| `homepage.jdownloader.password` | `jdownloaderPassword` |
| `homepage.tautulli.apiKey` | `tautulliApikey` |
| `homepage.uptimekuma.apiKey` | `uptimeKumaToken` |
| `homepage.healthchecks.apiKey` | `healthChecksToken` (comma-separated, one key per URL) |
| `homepage.pihole.token` | `piholeToken` (the Pi-hole password or app password; with several Pi-holes, one per URL separated by commas, as Organizr keeps it) |
| `homepage.adguard.password` | `adGuardPassword` |
| `homepage.couchpotato.token`, `homepage.sickrage.token` | `couchpotatoToken`, `sickrageToken` (one key per URL, comma separated) |
| `homepage.trakt.clientSecret`, `homepage.trakt.accessToken`, `homepage.trakt.refreshToken` | `traktClientSecret`, `traktAccessToken`, `traktRefreshToken` |
| `homepage.jellystat.apiKey` | `jellyStatApikey` |
| `homepage.prompage.token` | `promPageToken` |
| `homepage.donate.secretKey`, `homepage.donate.publicKey` | `homepageDonateSecretToken`, `homepageDonatePublicToken` |
| `homepage.misc.youtubeApiKey` | `youtubeAPI` |
| `homepage.jackett.apiKey` | `jackettToken` |
| `homepage.prowlarr.apiKey` | `prowlarrToken` |
| `homepage.octoprint.apiKey` | `octoprintToken` |
| `compat.organizrHash` | `organizrHash` (signs and verifies Organizr-compatible session tokens) |
| `compat.apiKey` | `organizrAPI` (the global API key scripts and the gate may send) |
| `signin.registrationPassword` | `registrationPassword` (the shared password self-registration asks for) |
| `mail.password` | `PHPMAILER-smtpHostPassword`, only while PHP Mailer is on (see [`mail`](#mail)) |
| `users.<id>.totpSecret`, `users.<id>.plexToken` | `users.auth_service`, `users.plex_token` |
| `unmapped.<key>` | any other secret-looking key (name contains password, token, secret, apikey, api_key, webhook or cookie, has the word key, hash, passwd or pwd, or ends with `API`), and any array with such a key anywhere inside it (stored whole, as JSON). Removed again when the key is empty or gone from `config.php` (unless secrets are skipped) |

### Unused secrets

Secrets HomePort reads are those of the table above except `unmapped.<key>` (`SecretsInUse` in `src/HomePort.Import`,
next to `SettingsMap`: every name in `SettingsMap.Secrets` plus `users.<id>.totpSecret` and `users.<id>.plexToken`).
The `unmapped.<key>` secrets, for integrations HomePort doesn't have (an Authentik client secret
`unmapped.oidcAuthentikClientSecret`, BreezoMeter's `unmapped.breezometerToken`, a plugin's token), are kept so nothing
is lost, and the report lists them as "kept but unused". *Admin > Import from Organizr* (`/admin/import`, Admin group
only) shows them in an *Unused secrets* card, by name only, each with *Delete*. A deletion is checked against the same
list (nothing HomePort reads can be deleted there), the caller's session and Admin group are checked again, and it's in
the audit log as `import.secret-delete` with the secret's name. Importing again brings back those still in
`config.php`.

## Unmapped bag

Every other config key (Later features, `configVersion`, `dbLocation`, other widgets' `homepageOrder*`, ...) is kept
verbatim in the settings section `unmapped`, nested arrays as JSON objects, so nothing is lost and later features
can pick their keys up. Secrets never go there; they're stored as `unmapped.<key>` secrets instead, or dropped with
a warning when secrets are skipped.

## The config API

HomePort has no `config.php`, but scripts that call Organizr's `/api/v2/config` routes keep working: they read and
write through the same mapping as the importer (`SettingsMap`), in reverse. See [spec/api/settings.md](spec/api/settings.md).

- `GET /api/v2/config` returns every key above (a mapped setting nobody saved reads as what HomePort runs with: its
  settings class's default where the section has one, for example `oidcLoginLayout` = `sso_first`, else Organizr's), the homepage
  widget keys, the unmapped bag, the secrets and Organizr's defaults for the keys `/api/v2/launch` reports. `authBackend`
  reads `ldap` while the `ldap` section is enabled, and `ldapType` comes from `directoryType`.
  `/config/{item}` and `/config/search/{term}` read the same.
- **Every secret reads `***Secure***`** when one is stored and empty when not. Organizr returns its ciphertext and
  API tokens in clear; HomePort never sends a secret back (a deliberate divergence).
- Keys of Organizr's homepage items and plugins HomePort doesn't have (their `...Refresh`, `homepageOrder...`, Pusher's
  `CHAT-...` keys and so on) aren't reported here or by `/api/v2/launch` unless an import kept them in the unmapped
  bag. `/api/v2/plugins` lists Bookmark, Chat, HealthChecks, Invites, ShuckStop and SpeedTest.
- `PUT /api/v2/config` writes each key where the tables above say. `***Secure***` leaves a secret as it is and `""`
  clears it, so a script can read the config and save it back; a key sent back at the value it reads (or a secret sent again as stored) isn't written at all, so a
  read-then-save changes nothing. A number HomePort keeps unset reads empty and is unset again by sending `""`:
  `oidcDefaultGroupId` empty means "the group flagged default". Password keys go to the secret store as sent; they are
  never encrypted Organizr's way. Any other key goes to the unmapped bag, or to the secret store as `unmapped.<key>`
  (the whole value, as JSON when it's an object) when its name looks like a secret, when anything inside its value
  does, or when it's kept there already; it's never in both. A bag value with a secret-looking property inside reads
  `***Secure***` too. Values are normalised as Organizr does (`null` is `""`, `"true"`/`"false"` are booleans,
  `dbLocation`/`logLocation` get forward slashes and a trailing `/`).
- Where HomePort is stricter than Organizr: a value that isn't what the setting holds (a flag, a whole number, group
  mappings to group ids) is refused with 422 and nothing is saved; `organizrHash` and `uuid` can't be changed (sending
  them back unchanged is fine); `organizrAPI` must be 20 letters and digits or empty; a client secret expiry such as
  `oidcEntraClientSecretExpires` is stored as `YYYY-MM-DD`. A browser may only send the PUT from HomePort's own
  pages. Admins and the API key may write every key; Co-Admins only the portal's look (`title`, `unsortedTabs`,
  `sandbox`, ...), bookmarks and speedtest settings (not the other plugins': their admin pages are open to Co-Admins), the homepage widget keys, the Pi-hole and AdGuard Home card
  options (`piholeHeaderToggle`, `homepagePiholeCombine`, `homepagePiholeRefresh`, `adguard...Toggle`,
  `homepageAdGuardRefresh`), the sign-in page's wording and the SSO
  auto-redirect, and never a certificate option (`<app>DisableCertCheck`, `<app>UseCustomCertificate`, for any app).
  Like the settings pages, a stored credential only follows its app's URL while the URL stays the same and the
  certificate check isn't loosened: changing `qBittorrentURL`, `unifiURL`, `plexURL`, `tautulliURL`, `piholeURL`,
  `adguardURL`, `ombiURL`, `embyURL`, `jellyfinURL`, `overseerrURL`, `uptimeKumaURL`, `promPageURL`, `jackettURL`, `prowlarrURL`,
  `octoprintURL` or `healthChecksURL` (any URL in its list) (or loosening a check: turning it off, or moving from the system's roots to the uploaded CA) needs
  `qBittorrentPassword`, `unifiPassword`, `plexToken`, `tautulliApikey`, `piholeToken`, `adGuardPassword`,
  `ombiToken`, `embyToken`, `jellyfinToken`, `overseerrToken`, `overseerrFallbackPassword`, `uptimeKumaToken`,
  `jackettToken`, `prowlarrToken`, `octoprintToken` and `healthChecksToken` (whichever are stored) sent again or cleared in the same request,
  else it's refused with 422, for Admins and the API key too. The download clients follow the same rule: `sabnzbdURL`
  with `sabnzbdToken`, `nzbgetURL` with `nzbgetPassword`, `transmissionURL` with `transmissionPassword`,
  `delugeURL` with `delugePassword`, `rTorrentURL` (or `rTorrentURLOverride` when it's set, since that's where the
  password then goes) with `rTorrentPassword`, `uTorrentURL` with `uTorrentPassword` and `jdownloaderURL` with
  `jdownloaderPassword`. A URL counts as unchanged only when the app's client
  reaches the same address with it: the homepage widgets ignore spaces and trailing slashes (a `piholeURL` list with
  several Pi-holes must stay exactly the same text), Jellyfin and Seerr don't
  (`/media server/` and `/mediaserver/`, or `/seerr/` and `/seerr//`, are different). Turning a check back on, even
  against the uploaded CA, is tightening and needs nothing. While Jellyfin's or Seerr's credential is read from a
  file (`apiKeyFile`, `fallbackPasswordFile`), which the config can't replace, those changes are refused outright:
  make them on the admin page. Every change is in the audit log as `config.update`,
  with key names only.
- The directory and the identity providers follow it too. `ldapBindPassword` must be sent again (or cleared) when
  `authBackendHost` gives other endpoints than the directory client uses now: every usable host in order (entries
  without a host are skipped, as the client skips them) and the port, defaults included (389, or 636 with LDAPS; so
  turning LDAPS on with the default port is another port). It must also be sent again when TLS gets weaker: from
  LDAPS (`ldapSSL`, or an `ldaps://` first host) or StartTLS (`ldapTLS`) to a plain bind. `oidcEntraClientSecret` and
  `oidcSynologyClientSecret` must be sent again when their discovery URL changes (`oidcEntraDiscoveryUrl`,
  `oidcSynologyDiscoveryUrl`; for Entra without one, `oidcEntraTenantId`, which builds it), since sign-in sends the
  secret to the token endpoint that document names. While a provider's secret is read from `clientSecretFile`, those
  changes are refused: make them on the provider's page.
- Sonarr, Radarr and Lidarr follow the same rule: changing `sonarrURL`, `radarrURL` or `lidarrURL` (or loosening
  their certificate check) needs `sonarrToken`, `radarrToken` or `lidarrToken` sent again or cleared. A list of several
  URLs is compared entry by entry, in order, each normalized like the client does.
- The owner's NAS rotation script works as it did: `PUT /api/v2/config` with the API key and
  `{"oidcEntraClientSecret": "...", "oidcEntraClientSecretExpires": "YYYY-MM-DD"}` replaces the secret
  `oidc.entra.clientSecret` and the expiry the admin warnings read. A client secret file set on the provider still wins
  over the stored secret. Better: give the script an [API token](api-tokens.md) with only the `config:write` scope
  (`Authorization: Bearer hp_...`); the body and answer are the same.

## From Homepage, Dashy or Homarr

*Admin > Tabs > Import* reads the links of another dashboard: Homepage's `services.yaml`, Dashy's `conf.yml` or a
Homarr 0.x config (JSON). Paste it or choose the file, then tick the links to add. Each becomes a tab that opens in a
new window, shown to the group you pick (Admins by default), in a category named after its group or section. Widgets,
API keys and anything that isn't an `http` or `https` link are left out; links with variables (`{{...}}`) too. An icon
that's a picture address is kept, an app logo name HomePort knows is used, and otherwise the logo with the app's name or
a plain link icon. A link whose name a tab already has is skipped, and so is one with a user name in its address. When
some lead to sites no tab or gated app has yet, HomePort lists them and asks you to
[confirm it's you](sso.md#what-else-asks-for-it), once for all.
