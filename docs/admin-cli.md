# The admin command

For getting into HomePort when the web pages can't help: the first Admin of a fresh install, the first sign-in
after importing from Organizr, a lost phone, a single sign-on link that points at the wrong account. It runs inside the container, against the same data
folder and keys as the web app, and needs no account: having the server is the proof.

```bash
docker exec -it homeport dotnet HomePort.Web.dll admin <command>
dotnet HomePort.Web.dll admin <command>        # outside Docker, with HomePort__DataPath set like the web app's
```

HomePort can keep running while you use it: every change is one database transaction, and sessions and groups are
read from the database on every request, so the web app sees the change at once. Forward auth, which remembers
sessions for a few seconds, hears about a command's changes on its next check.

## Commands

| Command | What it does |
| --- | --- |
| `list-admins` | Lists the Admin and Co-Admin accounts: where each came from, whether it has a password, two-factor sign-in and which links, and whether it can sign in right now by the current sign-in settings. Says so when no Admin can sign in. |
| `create-admin <user> [--email <email>]` | Creates a local account in the Admin group, with a password read from standard input like `set-password`. For a fresh install with nothing to import; it also works when Admins exist (to get back in), and then says so. Refused when the user name isn't 2 to 50 letters (a to z), digits, dots, dashes or underscores, or when it or the email is already used by another account, as a user name, a principal name or its primary email address (other email addresses don't count; checked before the password is asked for, and again when it's saved). Prints what to do next. |
| `set-password <user>` | Sets the account's HomePort password, read from standard input (never from the command line). At least 8 characters. Ends all of the account's sessions. Works for any account, imported, directory and single sign-on ones included; the account keeps its origin. Refused for the Local account: use `local-account`. |
| `local-account <user>` | Creates the [Local account](sso.md#the-local-account), the emergency Admin that signs in only at `/signin/local`, with a password read from standard input like `set-password`. When there already is one (the name must match), it gets a new password, authenticator key and recovery codes, and its sessions end. Prints the key and the codes once. Raises a security alert. |
| `reset-2fa <user>` | Turns off two-factor sign-in (the TOTP secret and recovery codes go). The person signs in with their password alone and can set it up again. Refused for the Local account, which always needs it: use `local-account`. |
| `link-ldap <user>` | Makes the account a directory account linked to the configured LDAP directory under its own user name. The importer no longer does this for everyone. Sign-in only lets the directory into an Admin or Co-Admin account that has this link. Refused when another account already holds that name in the directory. |
| `make-local <user>` | Removes the directory link and ID, and stops directory password sign-in for this account, even if the global mode is `external`. It requires a HomePort password; set one first if needed. That password may be a copy of the directory password (saved at a directory sign-in below Co-Admin, or imported from Organizr for anyone), so run `set-password` too if the directory password shouldn't work here. Existing SSO links stay. An explicit `link-ldap` can turn directory sign-in back on. |
| `link-oidc <user> <provider> <subject> [--issuer <issuer>]` | Links a single sign-on identity to the account, as if its owner had linked it from their profile. `<provider>` is `ship`, `entra`, `synology`, `authentik`, `keycloak`, `pocketid`, `zitadel`, `google` or `generic`. For an Admin or Co-Admin it warns when the provider updates groups at every sign-in: signing in with it can then move the account out of its group, so don't rely on it for a recovery account. |
| `unlink <user> <provider> [--force]` | Removes the account's link for that provider, or its directory link with `ldap`. A later directory sign-in can link the account again by its name; `make-local` is what stops that. The account keeps its password, which may be a copy of the directory password, so set a new one before making it an Admin if that shouldn't work. Refused when it's the account's last way to sign in, unless you add `--force`; the refusal suggests what to do instead (a password, the directory link while sign-in uses the directory, resetting two-factor sign-in that can't be completed, or checking the other sign-in method). Removing a single sign-on link also stops automatic linking by the account's name and email (see below). The importer's record of where the account came from (`organizr-import`) is never removed. |
| `set-ldap-ca <file>` | Installs the directory's CA certificate for LDAPS and StartTLS, with the same checks and storage as *Upload CA certificate* on `/admin/signin`: PEM or DER, the root and any intermediates, at most 64 KB, no private key, stored as `<data folder>/certs/ldap-ca.pem` (replacing an earlier one). `-` reads PEM from standard input. Prints the certificates' subjects and end dates, and says when the directory isn't on LDAPS or StartTLS yet. See [Installing the directory's CA](#installing-the-directorys-ca). |
| `create-token --for <user> (--agent <what runs it> \| --service <what runs it> --owns <owner> \| --name <name>) [--scopes <a,b>] [--days <n> \| --never-expires] [--from <networks>] [--out <file>]` | Makes an API token acting for that Admin. `--agent` makes an AI agent's token for the [admin API](admin-api.md) (named "`<agent>` for `<user>`", scopes `read,config:plan` unless given, so every change waits for an Admin's approval, 7 days, at most 30); `--service` a service integration's token that may only change items `--owns` names (`rigging`, `ship` or `external`; scopes `read,config:plan` unless given, 90 days, see [Owners](admin-api.md#owners)); `--name` a script token (`--scopes` required, any scope, 90 days, at most 365). `--from` limits the networks it may be used from. `--never-expires` (instead of `--days`) makes a token without an end date, only for `--service` with `--from`; it raises a security alert ([why and when](api-tokens.md#tokens-that-never-expire)). The token goes to standard output alone (the description, and any refusal or usage error, to standard error), or with `--out` to a file only its owner can read (mode 600); it's never logged or audited. `admin:high` is refused: an Admin makes it on the API tokens page. |
| `setup-token` | Prints a fresh install's [setup token](admin-api.md#setup-token) from `<data folder>/setup-token`, alone on standard output, while there's no Admin and it hasn't run out (the image has no `cat`; useful with `HomePort__Setup__TokenInLog=false`). Refused once there's an Admin. Audited without the token. |
| `reset-address` | Goes back to the Compose values for the public address, trusted proxies, frame sites, cookie domain and additional names, and drops a change that waits to be confirmed ([Address and network](deploy.md#address-and-network)). Use it when a saved value locks you out. A running HomePort notices within a few seconds. Prints the address and proxies now in use. |
| `reset-https` | Turns [HomePort's own HTTPS](https.md#changing-it-safely) off and opens its http port on every address again, and drops a change to those settings that waits to be confirmed. Use it when they lock you out. The port numbers stay. A running HomePort notices within a few seconds. |
| `approve-plan <id> [--for <user>] [--code <code>]` | Shows a pending plan and asks `y/N`; requires an interactive terminal (`docker exec -it`). High-risk plans also need an Admin's current two-factor code (unless the [Confirm it's you setting](sso.md#confirming-sensitive-actions) is off, never asks for plans, or lets a password do; single sign-on doesn't count here); omit `--code` to type it at the prompt. The plan maker is used when they have two-factor sign-in; if several other Admins have it, use `--for` to choose. No approval occurs without confirmation. A plan that changes [HomePort's address](admin-api.md#an-address-change-in-a-plan) is approved on its page only. |

While HomePort follows [SHIP](sso.md#users-and-groups-from-ship), people only sign in there, and the commands say so: `list-admins`
and `unlink` count SHIP as the way in, `link-oidc` refuses a second account for one person, `create-admin`, `link-ldap`
and `make-local` are refused, and a password set with `set-password` waits until that's off. `local-account` still works.

`<user>` is the HomePort user name (letters compare without regard to case). Commands the output suggests quote it for a POSIX shell when it needs that, so they can be pasted as they are; for a name with control characters (possible in imported accounts) no command is printed: an Admin can reset its password or two-factor sign-in from the Users page instead. The exit code is 0 when the command did
what it says, 1 when it was refused or failed (the reason is printed, nothing is changed), 2 for a usage error.

Every command, refused ones too, leaves an entry in the audit log under the name `command line`: `user.password-reset`,
`user.create`, `user.2fa.reset`, `user.directory-link`, `user.directory-unlink`, `user.sso-link`, `user.links-removed`, `ldap.ca`, `address.reset`, `https.reset`, `apitoken.create` (and `apitoken.never-expires`), `admin-cli.list-admins`, `admin-cli.setup-token` or
`admin-cli.refused`. Passwords and tokens never appear in the audit log or any log.

### Typing the password

Interactively (`docker exec -it`), `set-password` and `create-admin` ask twice and don't echo. From a script, pipe it in on standard
input (`-i`, not `-t`); only the first line is read:

```bash
read -rs PW && printf '%s\n' "$PW" | docker exec -i homeport dotnet HomePort.Web.dll admin set-password alice; unset PW
```

### Finding the subject for `link-oidc`

- **Microsoft Entra ID:** the user's **Object ID**, in the Microsoft Entra admin center under *Users*, the user,
  *Overview*, or `az ad user show --id alice@example.com --query id -o tsv`. HomePort links Entra accounts by tenant and
  object id, because Entra's `sub` differs per application.
- **Other providers:** the `sub` claim of the person's ID token. Many providers show it as the user's ID in their admin
  pages (Keycloak: *Users*, the user, *ID*).

The issuer stored with the link is the `issuer` of the provider's discovery document, fetched from the discovery URL in
HomePort's settings the same way sign-in fetches it (HTTPS only; plain http just for this machine). Sign-in matches
links on the tokens' `iss` claim, which the provider promises equals that value exactly, trailing slash and tenant id
spelling included. When the document can't be fetched (no discovery URL, the provider unreachable from the server),
the command refuses and asks for `--issuer`, which is stored exactly as you give it: the `iss` claim of the provider's
tokens (for Entra ID `https://login.microsoftonline.com/<tenant id>/v2.0`, tenant id in lower case as Entra writes it).
A provider that isn't switched on yet can be linked; the command says so.

### Installing the directory's CA

HomePort checks the directory's certificate over LDAPS and StartTLS. A directory with its own CA (usual for Active
Directory) needs that CA before anyone can sign in through it, and in `external` mode the upload page is out of reach
until someone can. Pipe the CA in from the host, so nothing has to be copied into the container:

```bash
docker exec -i homeport dotnet HomePort.Web.dll admin set-ldap-ca - < /path/to/directory-root-ca.pem
```

or name a file the container can read (`admin set-ldap-ca /config/directory-root-ca.pem`; DER works too). Run it as
the container's own user (no `-u root`): HomePort builds `certs/ldap-ca.d/` next to the file and must be able to write
there. The web app picks the CA up at its next directory connection, without a restart. The command never removes the trust folders of earlier CAs (a running web app may be binding with one); the web app clears them at its next start. Then press *Test LDAP* on
`/admin/signin` or sign in with a directory account; `certificate verify failed` means the CA or the server name is
wrong. Remove or replace it later on `/admin/signin`.

## The same on the Users page

Admins (not Co-Admins) also get these in each person's **More actions** menu (⋮) on *Admin > People > Users*, each
asking for confirmation first:

- **Reset two-factor sign-in**, for accounts that have it on.
- **Link to directory**, while sign-in uses the directory and the account isn't linked to it under its own name.
- **Make local (unlink directory)**, for an account with a directory link or directory origin. It removes the link and
  object ID, stops directory password sign-in for that account, and requires a HomePort password. That password may be
  a copy of the directory password (from a directory sign-in or from Organizr), so set a new one if the directory
  password shouldn't work here. Existing SSO links stay.
- **Remove single sign-on links**, for accounts that have any.

Each one checks again on the server that you're still a signed-in Admin. Nobody can remove their own last way to sign
in, here or on the single sign-on pages: set a password or link another sign-in first. A single sign-on link only
counts as a way in while sign-in would accept it: its provider is switched on with a client id and discovery URL, the
credential it signs in with is readable (for Entra ID with a certificate, the certificate; for a client with a secret,
the stored secret or its file; a provider set to *public client* on its page needs neither; one whose mode no Admin has
chosen yet counts like a client with a secret, so only while its secret is readable), and the provider's discovery document, which HomePort
reads (or takes from sign-in's cache) just before the check, names the issuer the link was made with. A secret file is
also read just before the check (never while the database is locked for the change) and only counts if the provider
still names that same file. A provider whose
document can't be read doesn't count. A password or directory link only counts while the account's two-factor
sign-in, if it's on, can be completed: its secret is readable or a recovery code is left.

Removing a single sign-on link, anywhere (this button, the single sign-on pages, `admin unlink`), also stops trusting
the account's username and email for automatic linking. Otherwise the person's next sign-in with that provider would
simply link the account again by its name or email. Only an explicit link brings that sign-in back: the person links it
from their profile after signing in another way, or you run `admin link-oidc`. A full Admin changing their username or
email on the Users page makes them trusted again.

## A fresh install

With nothing to import, create the first Admin from the server, then sign in with it:

```bash
docker exec -it homeport dotnet HomePort.Web.dll admin create-admin alice --email alice@example.com
```

Sign in at `/signin?local=1` (the password form, even when single sign-on redirects automatically), then turn on
two-factor sign-in for it at `/account/security`, and set up the directory or single sign-on at `/admin/signin` and
`/admin/oidc`. The user name and email can't contain line breaks or other control characters.

If sign-in is set to the directory only (`external`), HomePort never checks local passwords, so the new password can't
be used; the command says so. Give the account a way in with `admin link-ldap <user>` (then sign in with its directory
password; only while sign-in uses a working directory, so the command offers it only then) or
`admin link-oidc <user> <provider> <subject>` (only with a provider that's switched on and works), or have an Admin who
can sign in switch the mode to `both`. A provider that updates groups at every sign-in moves the account to whatever its
group mappings give, Admins included, so for a recovery account use one that keeps HomePort's groups or whose mappings
make that identity an Admin. Quote a user name with spaces for the shell (`'Jane Doe'`); the commands HomePort prints
are quoted already.

**Moving from Organizr?** The import leaves this account as it is
([HomePort's own accounts](import.md#homeports-own-accounts)). An Organizr user with the same name is skipped, so pick
another name for this one if you want both. For the imported Admins, follow the
[cutover steps](#cutover-signing-in-as-an-imported-admin) below.

**Locked out?** Run it again with another name when no Admin can sign in; the output names the Admins that already
exist. Once you're back in, check that one of them can sign in, then sign in as that Admin and delete or disable the
temporary account on the Users page (nobody can delete or disable the account they're signed in with).

## Cutover: signing in as an imported admin

After [importing from Organizr](import.md), the imported Admin accounts sign in the way the imported settings say. To
check and fix that before switching people over:

1. **See where you stand:** `admin list-admins`. Each line ends with `can sign in yes` or `no`.
2. **Directory (LDAP) sign-in.** Global LDAP settings don't prove who was a directory account. The importer keeps
   existing explicit links, but doesn't create them for everyone. If an admin needs directory sign-in, run
   `admin link-ldap <user>`, then sign in with the directory password. Over LDAPS or StartTLS with your own CA, install
   it first: `admin set-ldap-ca` ([above](#installing-the-directorys-ca)).
3. **Local password.** Imported Organizr password hashes keep working (they're replaced by a HomePort hash at the first
   sign-in). If you don't know the password, or the hash wasn't importable, run `admin set-password <user>`. In
   `external` mode HomePort never checks local passwords; the command reminds you.
4. **Single sign-on (Entra ID).** Admin accounts aren't linked to single sign-on automatically unless the provider has
   **Link Admin and Co-Admin accounts automatically** on. Either sign in another
   way and link it from *Admin > Sign-in > Single sign-on*, or run `admin link-oidc <user> entra <object id>`.
5. **Two-factor sign-in.** Imported TOTP secrets keep working with the same authenticator app. If the app is gone, run
   `admin reset-2fa <user>`.
6. **Try it** in a private window, then check *can sign in yes* with `admin list-admins` again. With auto-redirect to a
   provider on, open `/signin#local` to get the password form instead.
7. **Clean up** links you don't want with `admin unlink <user> <provider>`.
