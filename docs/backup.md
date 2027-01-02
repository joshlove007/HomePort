# Backup and restore

*Admin › System › Backup & restore* (`/admin/backups`, Admins only; Co-Admins don't see it) keeps copies of the
database on the server, makes encrypted exports you can take elsewhere, and restores an export. This is a HomePort
extra; Organizr has nothing like it.

## What's where

| | What it holds | Where |
| --- | --- | --- |
| **Backup** (on this server) | A copy of the database: users and password hashes, groups, tabs, settings, audit log, and the stored secrets (API keys, tokens), which stay encrypted. | `<data>/backups/homeport-<yyyyMMddHHmmss>.db`, with a small note `….db.json` (why it was made, HomePort version, newest migration) |
| **Encrypted export** | One `.hpbackup` file: the database, the uploaded tab images, profile pictures and sign-in background (`images/`), the uploaded CA certificates (`certs/`), a manifest and, if you ask for it, the key ring. All of it encrypted with your passphrase. | Downloaded by your browser; never kept on the server |
| **Key ring** | The ASP.NET Core Data Protection keys that decrypt the stored secrets and sign-in cookies, and the Entra sign-in certificate protected with them. | `<data>/keys/` (mode 700) |

The private keys of the certificates on the [Certificates](certificates.md) page (`<data>/tls/`) are in none of these, on
purpose. A restore on this server leaves them where they are, so they keep working; on a new server the page asks for
each certificate again.

### Why the key ring matters

Stored secrets are encrypted with the key ring, which is kept outside the database on purpose: a stolen database or
backup is useless without it. The flip side is that a database restored *somewhere else* can't read its secrets.

- **Restoring on the same server** (going back in time): the key ring is still there, so every secret reads as before.
  Leave the key ring out of the export.
- **Moving to a new server**, or recovering from a lost data folder: include the key ring in the export, or be ready
  to enter every integration's API key, the SMTP password, the directory and single sign-on secrets again.
  The Entra certificate travels with the key ring; without it, make a new certificate on the single sign-on page and
  upload it to the app registration. The archive's keys are only used during the restore, to read its secrets back;
  they never join this server's key ring (see below).

An export **with** the key ring is as sensitive as the whole data folder: anyone with the file and the passphrase can
read every stored secret. Use a long, unique passphrase (a few random words), store the file where only you can
reach it, and delete exports you no longer need. HomePort can't recover a forgotten passphrase.

## Backups on this server

- **Back up now** makes a copy of the live database with SQLite's online backup (consistent, nothing stops). The page
  lists every copy, newest first, with its size, why it was made (by hand, scheduled, before an update, before a
  restore) and the HomePort version, plus the database version (the date of its newest migration, like
  `database version 2026-12-19 17:22`) when it isn't this install's. Download or delete each one. A download asks you to
  confirm it's you first; then the row's **Download** button works once, only for you, for 15 minutes.
- **Schedule and keep**: back up every day or every week (counted from the last scheduled run, which is kept in the
  `backups.schedule` settings section, so deleting backups doesn't bring the next one forward, or from the newest
  scheduled backup in the folder if that's later; checked every 15 minutes), and keep only the newest *N* backups of any kind (0 keeps all; the safety copy below is kept on top). The
  retention runs after each new backup, once that's in the audit log,
  including one made through the compat route. Newest means by the time and number in the name (`-10` is newer than
  `-9`, which is newer than the name without a number), not by file times, which can be coarse or reset when the data
  folder is copied.
- The copy HomePort takes before applying migrations at startup, and the one it takes before a restore, are listed
  here too and count towards the retention, with one exception: the **newest safety copy from before a restore** is
  never deleted by the retention and doesn't count towards *N*, since it's the way back from the last restore. The
  page labels it *Safety copy from before the restore on &lt;date&gt;, kept until the next restore*. The next
  restore's safety copy takes its place, and from then on the older one follows the retention like any other. An
  admin can still delete it by hand. The copy is only noted *before a restore* once the restore's database swap is
  done; until then, and for good if the restore isn't applied, it's an ordinary backup (*Before a restore that wasn't
  applied*), so a failed restore never takes the place of the last one that happened. If that note can't be written,
  HomePort stops like for the other steps after the swap, and the next start tries again. A backup whose note can't be
  read is left alone by the retention (the page says so) until an admin deletes it. Every backup gets its own name: one
  made in the same second as another
  gets `-2`, `-3`, ... after the highest number that second already has (never a gap a deleted one left) and never
  replaces it (a restore's safety copy and the copy before the restored database's migrations, say).
- The same copies are behind the Organizr-compatible routes (`/api/v2/backup`), see [deploy.md](deploy.md#10-backups);
  a backup made there is audited and pruned like one from the page. They list, make and delete backups but don't hand
  them out.

A backup on the server is a plain SQLite file: its secrets are encrypted, but password hashes and user data are not.
Treat downloads like the data folder.

## Encrypted export

Type a passphrase (at least 12 characters) twice, decide about the key ring and choose **Create export**. Confirm it's
you, as before a change to an Admin's account. HomePort
copies the database (online backup, into an owner-only work folder that is deleted right after), packs it with the
files and encrypts the lot. The download link works **once**, only for you, for 15 minutes; the encrypted file is
deleted after the download or when the link expires. Nothing unencrypted is ever written into the archive: the only
plaintext part is the header below. An export a restore here couldn't take (more files, more unpacked data with the
manifest counted, a manifest over its 4 MB cap, an Entra certificate over 64 KB, or a bigger upload than the limits
below) is refused with what to
clean up, rather than offered for download. So is one holding an image named like a Windows device (`CON.png`, which
an import can produce on Linux): a restore refuses those names, and leaving the file out would lose it, so rename or
delete it first. If an image or certificate is removed while the export is being made, the database copy could still
name it, so the export is refused too; just try again.

## Restore

### A backup from the list

**Restore…** in a backup's menu restores it without a download or a passphrase. HomePort copies the backup, rehearses the
restore the way step 2 below does, and then asks, with what you'd lose: how old the backup is, how many people, groups,
tabs and API tokens there are now and in it, whether the Local account is in it, and whether HomePort follows SHIP in it.
You confirm it's you, and it happens at the next start, exactly like step 3 below: a copy of the current database is kept
first, and everyone signs in again.

A backup is only the database. Uploaded images and certificates stay as they are now, so a tab can point at an image
that was deleted since. To bring those back too, restore an encrypted export.

### Restarting HomePort

A staged restore happens at the next start. **Restart HomePort now**, on the page, asks first, then stops HomePort cleanly,
as `docker stop` does, and is in the audit log (`system.restart`). HomePort can't start itself: whatever runs it does that,
and HomePort never talks to Docker. With `restart: unless-stopped` or `always`, as in the example compose file, it comes
back by itself; with `on-failure` or no policy it doesn't, and neither does a systemd service without `Restart=always`. From the inside
HomePort can't see which it is, so it says so before you click, with how to start it yourself.

When a restore is staged, the question names it: which backup or archive, and who staged it. HomePort looks right before it
asks and again when you say yes. If somebody staged or cancelled one in between, it asks again, and after a yes nothing can
be staged until it's back. A restore that replaces one that's already staged says so before you confirm.

The page then waits. It takes HomePort for back only when another process than the one it stopped answers
`/healthz/ready` (its `X-HomePort-Instance` header, a new random value at every start), and loads itself again. After two
minutes it says what to check, and keeps looking.

### An encrypted export

Restoring one takes three steps on the page and a restart:

1. **Open the archive.** Upload the `.hpbackup` file (512 MB at most) and type its passphrase. HomePort decrypts it
   into an owner-only work folder, checks it strictly (below) and shows what it holds: when and by which HomePort
   version it was made, whether its database is the same as this install's, older (the missing migrations are
   applied) or **newer, which is refused** (update HomePort first), whether the key ring is included, and the number of
   users, groups, tabs, categories, homepage items, bookmarks, settings sections, stored secrets, API tokens, audit
   entries, images and certificates. A wrong passphrase and a damaged or altered file are told apart.
2. **Rehearse.** HomePort restores the archive's database into a throwaway folder, applies this version's migrations
   there, runs SQLite's integrity and foreign key checks, checks that every table HomePort's model reads is there (an
   archive without `Sessions`, say, would let nobody sign in), reads the main tables and the sign-in tables it clears
   through its own model (row by row, so a big table is never held in memory; a missing column such as
   `Sessions.Method` fails it), checks that the
   settings sections are valid JSON with fields (an object, not `null` or a list) and that every known section fits the class HomePort reads it as (the settings
   classes' `Section` constants; one that doesn't, like `gate` with `"proxyEnabled": "bad"`, or that has `null` where
   the class always has a value (a string, a list, a list entry or a nested object, like `"lanNetworks": [null]` or
   `homepage.plex` with `"url": null`; the sign-in and app sign-on settings, email and the portal read a `null` text as empty, so there
   only one that decides something counts; one that is empty, `{}`, only gets a note: HomePort restores it and goes by strict choices until an Admin sets it up again), would stop HomePort or a feature after the restore, so the
   rehearsal names it and where, and staging checks it again), clears the sign-in tables and recovery codes the way
   the restore will (triggers dropped first), and checks that every stored secret (and the Entra certificate, which has
   to be a PKCS#12 file with an RSA private key) can be read, with this
   install's key ring or the archive's own, the same way the restore will. Then it deletes the folder. Problems stop
   the restore; notes (the names of secrets that will need entering again, no enabled Admin account, how many
   accounts' recovery codes will be cleared) are shown.
   An archive whose manifest says it was made more than 5 minutes in the future is refused when it's opened.
3. **Restore at the next start.** Only after a rehearsal passed, and after you confirmed it's you: the archive's accounts
   and passwords count from then on. The checked files are moved to `<data>/restore-pending/`
   and a marker is written last. Nothing changes yet; the page says "Restart HomePort to finish the restore" and can
   cancel it.

At the next start, before anything opens the database:

- the current database is copied to `backups/` (its note says *before a restore* once the swap below is done);
- the current database (with its `-wal`/`-shm` files), `images/` and `certs/` move to
  `<data>/restore-previous/<time>/` (the newest three are kept). For a backup from the list, `images/` and `certs/` stay;
- the archive's database and files take their place, with its sessions, password reset links and sign-in codes
  removed, so everyone signs in again and nothing revoked since the export comes back. Its config plans and the
  admin API's stored idempotent answers go too: an old plan could otherwise be approved or applied again against a
  setup it wasn't made for. So do its `admin:high` API tokens, and "apply without approval" is turned off on every
  token. One that never expires ends 90 days after the restore. What happens to the other tokens is
  [below](#api-tokens-after-a-restore). HomePort's schema has no
  triggers and no views, so any trigger in the archive's database is dropped first (one could quietly skip those
  deletes) and any view refuses the archive (a `Sessions` view would be read in place of the table). Table names are
  matched without case, as SQLite resolves them, and the cleared tables are checked to be empty; if a trigger stays, a
  view is there or a row survives, the restore is refused before the swap;
- two-factor **recovery codes are cleared** too: a code used after the export would otherwise work again. Two-factor
  sign-in stays on (the authenticator app keeps working), and the restore's outcome, the page and the audit entry say
  how many accounts lost their codes. **Everyone who uses two-factor sign-in should make new recovery codes** under
  *Account › Security*; someone whose authenticator can't be read either (an archive without the key ring) needs an
  admin to reset their two-factor sign-in;
- the stored secrets and the Entra certificate are **protected again with this server's key ring**. The archive's
  keys never go into `keys/`: key files are stored unencrypted, so whoever made the archive knows them, and Data
  Protection chooses the key that protects new data by dates in those files, so a planted key could end up protecting
  everything saved later. Instead HomePort opens the archive's keys in a separate, throwaway key ring (each key file
  checked strictly first: no DTD, size cap, only the standard AES descriptor with an unencrypted master key, its id
  matching its file name), reads every stored secret with this server's ring or, failing that, the archive's, writes
  it back protected with this server's ring, does the same for the Entra certificate (only a PKCS#12 file with an RSA
  private key replaces the current one, which moves to `restore-previous/`; one that isn't stays out, with a warning),
  and deletes the throwaway ring, on failure too. Values neither ring can read stay as they are
  and are named (never shown) in the log, on the page and in the audit entry, to be entered again. Without a key
  ring in the archive, only secrets this server protected itself can be read. Everything else HomePort protects
  (cookies, pending sign-ins, short-lived links) isn't restored;
- the security alerts checkpoint (`security-alerts.json`) moves aside with them: it belongs to the replaced database
  (its audit cursor can be past the restored log's end, which would skip new entries), so the watcher takes a fresh
  baseline from the restored database. If it can't be moved, HomePort stops (see below) rather than carry on with the
  old checkpoint;
- then the migrations run as on every start, the watcher takes that baseline, and the restored audit log gets a
  `database.restore` entry (*Restored from a backup archive*) starting with the restore's id and naming who staged it,
  the safety copy and any warnings, the first entry the watcher reads afterwards. It raises a *Restore* security alert
  (staging one does too), so the admins hear about a restore they didn't plan.

Each of these steps is recorded in `restore.json` (written to a temporary file and moved over it) as soon as it's
done, together with the warnings so far (names of secrets that couldn't be read, never values), and the marker only
goes once the restore is in the audit log. A start after a crash carries on from the last recorded step (no second
safety copy, which would be of the restored database; no second audit entry, found by the restore's id), and only a
restore whose database swap never happened is reported as failed. If a step after the swap fails (noting the safety
copy as the one to keep, moving the images into place, protecting the secrets again, moving the alerts checkpoint
aside), HomePort **stops instead of starting**: the step isn't recorded and the
staged files stay, so fixing the cause (the log says what failed) and starting again finishes the restore. Only a
value that can't be read is a warning rather than a stop.

Should a settings section still not fit its class once HomePort runs (a database edited by hand), the built-in gate
and the security alerts watcher log it and treat the gate as off instead of stopping HomePort; so does the gate for
a `lanNetworks` list that is `null` or has a `null` in it.

If the swap fails, the old database is put back, the marker is renamed `restore.failed.json` and HomePort starts as it
was, with the reason in its log and on the page (if the marker can't be renamed, HomePort stops instead, so the restore
isn't tried again later without a fresh safety copy). If even putting it back fails, for the database or any of its
`-wal`/`-journal` files (the WAL can hold the last commits), or an earlier failed start left one of them in
`restore-previous/<time>/`, HomePort stops instead of starting with an empty or incomplete database, and says which
files are still there. Starting again retries the restore.

### API tokens after a restore

**On a server that was already in use,** a token from the archive keeps working only if it still worked here just before
the restore. It then has at most the access it had just before: no scope it had lost, no wider networks and no later end
date. Every other token from the archive comes back revoked:

- one that was revoked since the export, or cleared from the list;
- one whose person was deleted, locked or turned off, or isn't an Admin any more, also when the restore makes that
  person an Admin again.

Tokens made after the export aren't in the archive, so they're gone, and what uses them needs a new one. The page, the
log and the audit entry name the tokens that came back revoked. HomePort compares tokens by their stored hash, never by
their number, which can be used again.

**When this server's database is damaged** and HomePort can't read what it needs to compare, the restore goes ahead and
every token from the archive comes back revoked, with a warning that says so.

**On a new server** HomePort can't know what was revoked after the export, so every token in the archive works again until
it ends. After such a restore, look through the API tokens page and revoke what shouldn't work. A server counts as new
only when all of this is true:

- its database never had an API token, has no account in common with the archive and isn't damaged;
- its `keys/` folder has none of the keys the archive's secrets were protected with;
- the databases in `backups/` and `restore-previous/` don't show an earlier life either, and can be read.

So moving a damaged `homeport.db` away and starting over doesn't bring revoked tokens back, as long as the rest of the
data folder is still there. (An archive without the key ring and without a single stored secret can only be recognised by
the databases in `backups/` and `restore-previous/`.) If you empty the whole folder first, nothing tells HomePort that the server isn't new, and
**the archive's tokens work again**, revoked ones included.

### Undoing a restore

To undo a restore, restore its safety copy: **Restore…** in the menu of the backup the list calls the safety copy from
before the restore. If what you restored was an encrypted export, its images and certificates took the place of yours: stop
HomePort and copy `images/` and `certs/` back from `restore-previous/<time>/` as well.

If HomePort doesn't start any more, do it by hand: stop it, copy `backups/homeport-<time>.db` (the *before a restore* one)
over `homeport.db` (removing any `homeport.db-wal` and `homeport.db-shm`), copy the two folders back and start it. HomePort
doesn't check anything when you copy a database by hand, so then open the API tokens page and revoke again every token
that was revoked since the restore: the old database doesn't know about it.

## Audit

Every step is in the audit log under *Database*, without passphrases or file contents: `database.backup`
(`.download`, `.delete`, `.settings`, `.prune`), `database.export` (`.download`), `database.restore.preview`,
`database.restore.rejected` (wrong passphrase, damaged or refused archive), `database.restore.rehearsal`
(`.rehearsal.failed`), `database.restore.staged`, `database.restore.cancel`, `database.restore` (applied at startup, written into the
restored log) and `database.restore.failed`. Exports and restores always get their own line on the Overview.

## Limits and checks

- Exports and archive opens are rate limited per Admin (6 exports and 10 opens per 10 minutes; backups share the
  compat route's 6 per 10 minutes).
- An uploaded archive is at most 512 MB, unpacks to at most 2 GB and at most 20,000 files.
- Only regular files at exactly these paths are accepted, each once (names compared without case):
  `database/homeport.db`, `images/tabs|avatars|signin/<name>`, `certs/<name>`, `keys/key-<guid>.xml`,
  `keys/oidc-entra-client.pfx.protected` (64 KB at most) and, last, `manifest.json`. `<name>` is letters, digits, `.`, `_` and `-`,
  not starting with a dot or ending with one, and no device names. Anything else (links, folders, `..`, absolute
  paths, backslashes, a file the manifest doesn't list or lists with another size) refuses the whole archive.
- Nothing from an archive is used before the whole file was decrypted and authenticated.
- Scratch copies in `<data>/backup-work/` (owner-only) live only as long as the step that made them: the throwaway
  key ring (`keyring-*`, plaintext archive keys), the rehearsal copy (`rehearsal-*`) and the export snapshot
  (`snapshot-*`, a plaintext database copy). Ones a crash or a stop part way leaves behind are deleted at the next
  start and by the backup scheduler's round every 15 minutes, unless an operation is using them right then. The same goes
  for an uploaded archive and the copy of a backup from the list (`upload-*`): they're deleted when the page closes, also
  while a question is open, and after an hour without a step on a page that stays open. Exports
  waiting to be downloaded go after 15 minutes.

## File format

```
header (57 bytes, authenticated, not secret)
  "HPBACKUP"            8 bytes
  format version        1 byte   (1)
  key derivation        1 byte   (1 = PBKDF2-HMAC-SHA256)
  iterations            uint32, big-endian (600,000; archives may say 100,000 to 10,000,000)
  salt                  16 random bytes
  nonce prefix          7 random bytes
  chunk size            uint32, big-endian (1 MiB)
  passphrase check      16 bytes
chunks
  AES-256-GCM ciphertext of up to one chunk of payload, then its 16-byte tag
```

- PBKDF2-HMAC-SHA256 turns the passphrase (Unicode NFC, UTF-8) and salt into 32 bytes; HKDF-SHA256 expands those into
  the AES key (`info` "HomePort backup v1 aes-256-gcm") and the passphrase check ("HomePort backup v1 passphrase
  check"). Archives from before HomePort had ICU have the passphrase as it was typed, so opening tries that too.
  The check only tells a wrong passphrase from a damaged file; it costs an attacker as much as trying the key.
- Chunk *i* uses the nonce `nonce prefix ‖ i (uint32, big-endian) ‖ 1 if it is the last chunk, else 0` and the whole
  header as associated data. So the header can't be changed, and chunks can't be reordered, dropped, added or cut off
  without a tag failing.
- The payload is a gzip-compressed POSIX (pax) tar with the paths above; `manifest.json` (camelCase JSON) has
  `format`, `created`, `homePortVersion`, `migration`, `includesKeyRing` and `files` (`path`, `size`).

Code: `src/HomePort.Web/Backups/` (`BackupCrypto`, `BackupArchive`, `BackupExport`, `RestoreChecks`,
`PendingRestore`, `BackupScheduler`, `BackupsAdmin`) and `Components/Admin/BackupsPage.razor`; the database copies are
`Compat/DatabaseBackups.cs`.
