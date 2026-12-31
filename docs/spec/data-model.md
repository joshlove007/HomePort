# Data model, files on disk, and import formats

Everything an importer needs to read an existing Organizr install. SQLite is the default and the
only driver HomePort must import from (MySQL/PostgreSQL installs use the same tables – Later).

## 1. Where things live

### Docker (official `organizr/organizr` image and the owner's `joshlove007/organizr` image)

| Item | Path inside container | Notes |
|---|---|---|
| Web root (code) | `/config/www/organizr/` | `/config` is the host volume. Code is replaced on container start/update; untracked files survive. |
| Config file | `/config/www/organizr/data/config/config.php` | Older installs had `api/config/config.php`; Organizr moves it to `data/config/` on start (if both exist, `data/config` wins). Previous version saved as `config.bak.php` next to it. |
| Database | `<dbLocation><dbName>` from config | `dbLocation` always ends with `/`; `dbName` ends with `.db`. The wizard proposes `<web root>/data/<10 random chars>/`, users often pick `/config/www/organizr/db/` or similar – **always read it from config**. |
| Logs | `logLocation` or `<dbLocation>logs/` | JSON-lines `organizr.log` (+ rotated files). |
| Backups | `backupLocation` (if it exists) or `<dbLocation>backups/` | zip files. |
| Uploaded tab images | `<web root>/data/userTabs/` | Referenced as `data/userTabs/<file>` in `image` columns. |
| Synced avatars (fork) | `<web root>/plugins/images/userAvatars/` | Referenced as `plugins/images/userAvatars/<hash>.<ext>?v=..` in `users.image`. |
| Image cache | `<web root>/data/cache/` | Disposable. |
| Custom CA | `<web root>/data/cert/custom.pem` | Used when `*UseCustomCertificate` is on. |
| Custom favicon | `<web root>/data/favicon/` (path appears inside config `favIcon` HTML) | Later. |
| User plugins/themes/routes | `<web root>/data/plugins/`, `data/themes/`, `data/routes/` | Third-party code – do not import. |
| Docker flags | `<web root>/Docker.txt` (branch), `Github.txt` (commit) | Informational. |

Bare-metal installs: same layout relative to the web root.

## 2. `config.php` format and safe parsing

The file is PHP source that returns one associative array:

```text
<?php
return [
	'configVersion' => '2.1.5000',
	'authBackend' => 'ldap',
	'ldapSSL' => false,
	'rememberMeDays' => '7',
	'installedPlugins' => [
		'0' => 'x',
	],
	...
];
```

Rules (as written by Organizr): first entry is `configVersion`, then keys in sorted order; one
`'key' => value` per line, comma separated; strings in **single quotes** with `\` written as `\\` and
`'` as `\'`; booleans `true`/`false`; numbers bare; nested arrays as `[ ... ]` with quoted keys
(numeric keys are quoted too). Many numeric settings are stored as **strings** (`'7'`). Only keys that
differ from defaults are guaranteed present – missing keys take the defaults in settings.md.

**Do not execute it.** Parse with a small tokenizer that accepts only:
* optional `<?php`, the keyword `return`, a top-level `[ ... ]` or `array( ... )`, optional `;` / `?>`;
* entries `KEY => VALUE` separated by commas (trailing comma allowed);
* KEY: single- or double-quoted string, or integer;
* VALUE: single-quoted string (only `\\` and `\'` are escapes; any other backslash is literal),
  double-quoted string (standard PHP escapes `\\ \" \n \t \r \$`; reject `$` interpolation),
  integer/float (optional sign), `true`/`false`/`null` (case-insensitive), nested array;
* whitespace and comments (`//`, `#`, `/* */`) anywhere.
Anything else (function calls, constants, concatenation, heredoc) -> fail with a clear message naming
the line. Values from hand-edited files may differ in type; normalise booleans from `true/false`,
`"true"/"false"`, `1/0`.

Keys that only appear in the user file (not defaults): `dbLocation`, `dbName`, `driver`, `license`
(`personal`/`business`), `organizrHash`, `organizrAPI`, `registrationPassword`, `uuid`, `configVersion`,
`deletedConfigItems` (array of removed keys), `homepageCustomStreamNames` (JSON text). See settings.md.

## 3. Secret value encryption (password-type config keys)

Applies to every config key whose **name contains `password`** (case-insensitive) when saved through
the settings API, and to `dbPassword` written by the wizard. List in settings.md ("Secret = enc").

* Cipher: **AES-256-CBC**, PKCS#7 padding.
* Key: the bytes of `organizrHash` used directly as the 32-byte key: shorter -> right-padded with
  `0x00` bytes to 32; longer -> truncated to 32.
* IV (16 bytes), computed on **bytes** (the UTF-8 bytes of `organizrHash`, not characters, which
  matters for non-ASCII values): if it is >= 16 bytes, its first 16 bytes; otherwise its bytes followed
  by the first (16 − byte length) bytes of the fixed ASCII string
  `0123456789abcdefghijklmnopqrstuvwxyz!@#$%^&*`.
* Stored value: standard **Base64** of the ciphertext (no IV prefix, no MAC).
* Decrypt = reverse. A value that fails to decrypt (bad Base64/padding) is treated as "not encrypted";
  Organizr then returns an empty/false value to the consumer, so importers should treat a decryption
  failure as "plain text that was never encrypted" (e.g. wizard-stored `registrationPassword`) and
  flag it.
* Keys that look secret but are stored **in clear**: `organizrAPI`, `plexToken`, `plexID`,
  `jellyfinToken`, `embyToken`, `ombiToken`, `overseerrToken`, `petioToken`, `*Token`/`*Apikey`/`*API`
  of every homepage integration, `oidc*ClientSecret`, `traktClientSecret`, `traktAccessToken`,
  `traktRefreshToken`, `homepageDonateSecretToken`, `githubAccessToken`, `CHAT-secret`,
  `INVITES-komga-api-key`, `slackLogWebhook`, `unifiCookie`, `uTorrentCookie`.

HomePort must re-encrypt every imported secret with its own key management (DPAPI/Data Protection,
etc.) and must not depend on this scheme after import.

## 4. User password hashes

`users.password` holds PHP `password_hash(..., PASSWORD_BCRYPT)` output: standard bcrypt modular crypt
format **`$2y$10$<22-char salt><31-char hash>`** (60 chars, cost 10 by default). `$2y$` is the PHP
spelling of the fixed bcrypt variant; verify it like `$2b$` (most .NET bcrypt libraries accept `$2y$`
directly). Passwords longer than 72 bytes are truncated by bcrypt. Keep imported hashes as-is and
verify on login; HomePort may rehash with its own algorithm after a successful login.

OIDC-created and imported (Plex/Jellyfin/Emby import) users have random, unknown passwords.

## 5. Tables (SQLite)

Column types as declared. Booleans are stored as INTEGER 0/1 (sometimes as text `'1'`/`'0'` or
`'true'` – compare loosely).

### `users`

| Column | Type | Meaning |
|---|---|---|
| `id` | INTEGER PK AUTOINCREMENT | User id (JWT `userID`, `tokens.user_id`). |
| `username` | TEXT UNIQUE | Login name (compared case-insensitively). |
| `password` | TEXT | bcrypt (§4). |
| `email` | TEXT | May be `xxxxxxxxxx@placeholder.eml` (unknown email). Compared case-insensitively. |
| `plex_token` | TEXT | Last Plex token seen at sign-in (secret). |
| `group` | TEXT | Copy of group name (may be stale). |
| `group_id` | INTEGER | Group level (`groups.group_id`). Authoritative. |
| `locked` | INTEGER | 1 = lock screen engaged. |
| `image` | TEXT | Avatar: Gravatar URL, absolute URL, or relative path (§1). |
| `register_date` | DATETIME | Text `YYYY-MM-DD HH:MM:SS` or ISO `YYYY-MM-DDTHH:MM:SSZ`. |
| `auth_service` | TEXT DEFAULT 'internal' | `internal` or `google::<secret>` (TOTP). Legacy `oidc::<p>` = treat as internal. |

### `groups`

| Column | Type | Meaning |
|---|---|---|
| `id` | INTEGER PK | Row id. |
| `group` | TEXT UNIQUE | Name. |
| `group_id` | INTEGER | Level (0 Admin, 1 Co-Admin, 2 Super User, 3 Power User, 4 User, custom >= 5, 999 Guest). |
| `image` | TEXT | Icon reference. |
| `default` | INTEGER | 1 on the group given to new users. |

### `categories`

| Column | Type | Meaning |
|---|---|---|
| `id` | INTEGER PK | Row id (used in category routes). |
| `order` | INTEGER | Menu order. |
| `category` | TEXT UNIQUE | Name. |
| `category_id` | INTEGER | Key referenced by `tabs.category_id`; `0` = "Unsorted" (install default). |
| `image` | TEXT | Icon reference. |
| `default` | INTEGER | Default category for new tabs. |

### `tabs`

Columns: `id` INTEGER PK, `order` INTEGER, `category_id` INTEGER, `name` TEXT, `url` TEXT,
`url_local` TEXT, `default` INTEGER, `enabled` INTEGER, `group_id` INTEGER,
`group_id_max` INTEGER DEFAULT 0 (added in 2.1.2200; older DBs had an unused `group_id_min`),
`add_to_admin` INTEGER DEFAULT 0 (2.1.2200), `image` TEXT, `type` INTEGER, `splash` INTEGER,
`ping` INTEGER, `ping_url` TEXT, `timeout` INTEGER, `timeout_ms` INTEGER, `preload` INTEGER.
Meanings: [api/tabs.md](api/tabs.md#tab-object). Internal (type 0) tabs created at install:
`Settings` -> `api/v2/page/settings` (group 1, enabled) and `Homepage` -> `api/v2/page/homepage`
(group 4, disabled until the admin enables it). Older installs may still contain pre-2.1 internal URLs;
Organizr rewrites them on upgrade. The Bookmarks plugin's tab points to `api/v2/plugins/bookmark/page`.

### `tokens`

| Column | Type | Meaning |
|---|---|---|
| `id` | INTEGER PK | Session id (used by `DELETE /token/{id}`). |
| `token` | TEXT UNIQUE | Full JWT. |
| `user_id` | INTEGER | `users.id`. |
| `browser` | TEXT | User-Agent at issue. |
| `ip` | TEXT | Client IP at issue. |
| `created` | DATETIME | `YYYY-MM-DD HH:MM:SS` UTC. |
| `expires` | DATETIME | Same format; compared as text with the current UTC time in ISO form (`YYYY-MM-DDTHH:MM:SSZ`) – works across dates because of lexical ordering, but on the expiry date itself `' '` < `'T'` makes the token count as expired from 00:00 UTC of that day (up to one day early; quirk). |

### `BOOKMARK-categories` / `BOOKMARK-tabs` (Bookmark plugin; created on first use)

`BOOKMARK-categories`: `id` PK, `order` INTEGER, `category` TEXT UNIQUE, `category_id` INTEGER,
`default` INTEGER.
`BOOKMARK-tabs`: `id` PK, `order` INTEGER, `category_id` INTEGER (-> `BOOKMARK-categories.category_id`),
`name` TEXT, `url` TEXT, `enabled` INTEGER, `group_id` INTEGER, `image` TEXT, `background_color` TEXT,
`text_color` TEXT. (Table names contain a hyphen – quote them.)

### Other tables (Later)

* `invites` (Invites plugin): `id`, `code` UNIQUE, `date`, `email`, `username`, `dateused`, `usedby`,
  `ip`, `valid` (`Yes`/`No`), `type` (`plex`/`emby`...), `invitedby`.
* `chatroom` (Chat plugin): `id`, `username`, `gravatar`, `uid`, `date`, `ip`, `message`.
* `options`: `id`, `name` UNIQUE, `value` – created at install, unused by the code studied.

### Relationships

```text
users.group_id            -> groups.group_id      (level, not a declared FK)
tabs.category_id          -> categories.category_id
tabs.group_id/group_id_max-> groups.group_id      (range, see visibility rule)
tokens.user_id            -> users.id
BOOKMARK-tabs.category_id -> BOOKMARK-categories.category_id
BOOKMARK-tabs.group_id    -> groups.group_id      (max level that sees it)
```

No foreign keys are enforced; expect orphans (tabs in deleted categories, tokens of deleted users).

## 6. What to import (MVP)

| Source | Import | Notes |
|---|---|---|
| `groups` | all rows | Keep `group_id` values exactly (tab ranges, forward-auth thresholds and nginx rules depend on them). |
| `users` | all rows | Keep `id` (JWT `userID`), hash, email, group_id, image, locked, register_date, auth_service. Re-encrypt TOTP secrets. Copy avatar files referenced under `plugins/images/userAvatars/` and `data/userTabs/`. |
| `categories` | all rows | Keep `category_id`. |
| `tabs` | all rows | Keep `id`, `order`, ranges, types. Map internal URLs (`api/v2/page/homepage`, `api/v2/page/settings`, `api/v2/plugins/bookmark/page`) to HomePort's equivalents. Map bundled icon paths to HomePort icons; copy `data/userTabs` uploads. |
| `tokens` | unexpired rows | Optional but recommended: keeps users signed in and the nginx gate working across the switch (requires same cookie name and `organizrHash`). |
| `BOOKMARK-*` | all rows | If `BOOKMARK-enabled`. |
| Homepage order | config `homepageOrder*` | Numeric strings; lower = higher on the page. |
| Homepage item settings | config keys of MVP items | Decrypt secrets (§3) and re-store. |
| Auth/SSO/OIDC settings | config | Includes `uuid` (cookie name) and `organizrHash` (token signing). |
