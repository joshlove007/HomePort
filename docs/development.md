# Developing HomePort

How to build, run and test HomePort, and the conventions every feature follows. Read
[CONTRIBUTING.md](../CONTRIBUTING.md) (clean-room rules) and [design.md](design.md) first.

## Build, run, test

Requires the .NET 11 SDK (see `global.json`) and the shared library, a git submodule: clone with
`git clone --recurse-submodules`, or run `git submodule update --init` in an existing clone or a new worktree
([Shared library](#shared-library)). Docker is only needed for the image, the parity tests and the LDAP TLS tests.

```bash
dotnet build HomePort.slnx -c Release          # TreatWarningsAsErrors is on: a warning fails the build
dotnet test --solution HomePort.slnx -c Release
dotnet run --project src/HomePort.Web          # http://localhost:5180, data in src/HomePort.Web/App_Data
```

`App_Data` (database, keys, backups) is git-ignored. Delete it to start from an empty install.

Docker image:

```bash
docker build -f docker/Dockerfile -t homeport:dev .
docker run --rm -p 18092:8080 -v homeport-config:/config homeport:dev
```

LDAP over TLS against a real (throwaway) OpenLDAP container, with a CA made up for the run: opt-in, since it needs
Docker (`LdapTlsTests`, skipped otherwise). It exercises whichever platform runs it: the managed certificate check on
Windows, OpenLDAP's check on Linux.

```bash
HOMEPORT_LDAP_TLS=1 dotnet test --project tests/HomePort.Tests -c Release
```

To try a directory CA against a local install without signing in, install it as a headless install would, with the
admin command (`LdapCertificateAuthority.SaveAsync`, the same checks and file as the upload on `/admin/signin`):

```bash
dotnet run --project src/HomePort.Web -- admin set-ldap-ca path/to/ca.pem      # or "-" to read PEM from standard input
```

When the tests themselves run in a container (Docker socket mounted), the server's published ports aren't reachable
on `localhost`; put both containers on one network and set `HOMEPORT_LDAP_TLS_NETWORK=<network>`, and the server is
reached by its container name instead.

### Tests that wait

The suite runs on busy machines and in random order, so a test never depends on how fast something happens:

- No wall-clock limits as the measure. Waits, deadlines and timeouts run on the registered `TimeProvider`, and tests
  pass `ManualTimers` (fires only when the test says so, optionally with a stopped clock it can `Advance`) and fire
  them once the fake reports it got where it should. Work limits are checked in units of work (the iCal budget's
  `Used`), not seconds.
- A stalled fake only ends when it's cancelled and records that, so answering at all proves the timeout did it. Give
  everything else in the class a request timeout far beyond a fake's instant answer; only the stall test sets a short one.
- Wait for events (a `TaskCompletionSource`, a signal from the fake), not for a fixed delay. A time limit on such a
  wait is only a guard that turns a hang into a failure, minutes rather than seconds.
- Tests sharing a factory (`IClassFixture`) seed the users, tabs and settings they rely on themselves.

### Shared library

The look HomePort shares with the other OwnWaters apps lives in
[OwnWaters](https://github.com/joshlove007/OwnWaters) (`src/OwnWaters.UI`,
[design](https://github.com/joshlove007/OwnWaters/blob/main/docs/design-common-library.md)) and comes in as a git
submodule at `external/OwnWaters`, pinned to the commit of a `lib-v*` tag. HomePort.Web builds it as a project reference.

So do the accounts (`src/OwnWaters.Identity`, used by HomePort.Data): the entities for users, groups, sessions, invites,
external logins, account tokens, known devices and identifiers with their mapping, `AccountLookup`, `AccessGeneration`,
`HostNames`, and the names of cookies, secrets and Data Protection purposes (`IdentityProtectionNames.HomePort`). HomePort
gives it the database, the settings and secret stores, the audit log, the shared stamp and the session cookie's names
(`AddHomePortData`, `AddHomePortAuth`). Migrations stay in HomePort. So do the rules for the second step
(`SecondStepRules`), for what confirms a change (`ConfirmRules`), for what a token may change (`TokenFields`) and for
which secret files may be read (`SecretFileRule`).

- **A missing submodule** stops restore, build, run and test with the command to run (`Directory.Build.targets`), and the
  Docker build in its first step.
- **After a pull or a branch switch** that moves the pointer, run `git submodule update --init` again: git doesn't move it
  by itself. Until you do, `git status` shows `external/OwnWaters` as changed, and `git commit -am` or `git add -A` takes the
  library back to your old version. Don't set `submodule.recurse` to avoid this: in a new worktree, git commands then fail.
- **Branches from before the library** leave `external/` behind as an untracked folder, and `git add -A` there adds it as an
  embedded repository. Run this once per clone (it also counts for the clone's worktrees). It doesn't hide the submodule
  on branches that have it:

  ```bash
  echo /external/OwnWaters >> "$(git rev-parse --git-common-dir)/info/exclude"
  ```
- **Removing a worktree** that has the library needs `git worktree remove --force`, which also throws away unsaved work. Look
  at `git status` and at unpushed commits there first.
- **CI checks the pointer** ("Shared library", `.github/scripts/check_library_pointer.py`): it has to be the commit of a
  `lib-v*` tag on OwnWaters' `main`, `.gitmodules` has to stay as it is, and nothing else may be a submodule. A pull request that changes the
  version gets a notice with both. One that goes back to an older version fails; if that's meant, add a line such as
  `Library step back: lib-v0.1.0` to its text and run the job again.
- **Never change files in `external/OwnWaters`.** A change goes to the OwnWaters repository, which releases it, and HomePort
  then takes the new tag. Dependabot proposes the newest release (the `lib-release` branch) once a day. By hand:

  ```bash
  git -C external/OwnWaters fetch --tags && git -C external/OwnWaters checkout lib-v0.1.0
  dotnet restore HomePort.slnx && git add external/OwnWaters '*packages.lock.json'
  ```
- **The library's projects aren't in `HomePort.slnx`,** only behind the project reference: a solution that lists a
  missing project fails while loading, before the message above.
- **It builds by its own rules** (its `Directory.Build.props`, `Directory.Packages.props` and `.editorconfig`). HomePort may
  use a newer package than the library does, never an older one. App settings such as `InvariantGlobalization` are
  HomePort's own: CI's `--check-text` checks the image.
- **The Docker image copies the library's build files by name:** when the library gets another one at its root, add it to the
  `cp --parents` line in `docker/Dockerfile`, next to `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`,
  `global.json` and `.editorconfig`, or HomePort's own file applies to the library there.
- **Which commit an image has:** its label `io.github.joshlove007.ownwaters.revision`
  (`docker inspect`); HomePort's own commit is in its version.

### Packages and CI test shards

Package versions live in `Directory.Packages.props`, and every project commits its `packages.lock.json` (CI caches
NuGet packages by them). A restore updates the lock files when a package changes; commit them with the change, or CI
fails the pull request. Dependabot doesn't always update the lock files of projects that only get a package through a
project reference, so on its NuGet pull requests run `dotnet restore HomePort.slnx` and push the lock files it changed
(CI only warns there).

CI runs `tests/HomePort.Tests` in four shards (`.github/scripts/test-shard.sh`), balanced by the seconds each class took
in `.github/scripts/test-timings.txt`; classes not in the file go by a hash of their name. Each shard uploads its class
times as an artifact, so to refresh the file from a green run:

```bash
gh run download <run-id> -p 'test-timings-*' -D timings
cat timings/*/*.txt | LC_ALL=C sort -t "$(printf '\t')" -k2,2gr -k1,1 > .github/scripts/test-timings.txt && rm -r timings
```

### Bootstrap settings

Read from the `HomePort` configuration section, so environment variables are `HomePort__<Name>`. Everything else is
edited in the UI and stored in the database. `PublicUrl`, `TrustedProxyNetworks`, `FrameAncestors`, `CookieDomain` and
`AdditionalHosts` can be changed there too ([Address and network](deploy.md#address-and-network), folder `Address/`):
`HomePortOptions` returns the values in use now, so read them each time and don't keep a copy. Decisions about one
request's proxy use `TrustedProxy.Networks(http, options)`, which stay the same for the whole request.

Another feature's setting that could lock people out can use the same "undone unless confirmed": register an
`ITriedSetting` for its settings section and save through `AddressChanges.TryAsync`. The change waits, is confirmed and is
undone on Address and network.

| Setting | Default | Meaning |
| --- | --- | --- |
| `DataPath` | `/config` in the image, else `App_Data` under the content root | Database, `keys/` (mode 700) and `backups/`. |
| `TrustedProxyNetworks__0..n` | loopback only (`127.0.0.0/8`, `::1`) | Only these may set `X-Forwarded-For/-Proto/-Host`. |
| `PublicUrl` | empty | Absolute URL people use, for links HomePort builds for others. |
| `CookieDomain` | empty (host-only) | Set `.example.com` to share the Organizr-compatible `organizr_token_<uuid>` cookie the nginx gate reads, and the single sign-on cookies (`jellyfin_credentials`, `mpt`, `connect.sid`), with sibling subdomains. HomePort's own session cookie is always host-only, whatever this says (see [Sign-in hooks](#sign-in-hooks)). Never derived automatically; the sign-in settings page suggests a value. |
| `FrameAncestors__0..n` | empty (HomePort only) | Origins allowed to frame HomePort. |
| `ImageCacheMaxMegabytes` | `500` | Total size of the homepage artwork cache in `<DataPath>/cache/images`; least recently used images go first. |
| `AdditionalHosts__0..n` | empty | Other host names HomePort answers to besides `PublicUrl`'s (and loopback), such as a test name. See [gate.md](gate.md#unknown-hosts). |
| `UnknownHosts` | `NotFound` | What any other name that isn't a gated app gets (only with `PublicUrl` set): `NotFound` (plain 404), `Redirect` (to `PublicUrl`) or `Allow` (HomePort on any name). |
| `GateAccessLog` | `false` | One JSON line per request through the built-in gate on standard output ([gate.md](gate.md#access-log)). |
| `UpdateCheck` | `true` | Ask Docker Hub once a day whether a newer image is published ([deploy.md](deploy.md#update-notices)). Tests turn it off. |

Kestrel takes request lines up to 32 KB and 64 KB of request headers in all (DSM's nginx limits), so a browser with
many parent-domain cookies isn't refused before the gate sees it.

**Behind a reverse proxy**, tell HomePort the proxy's network, or it ignores the proxy's `X-Forwarded-*` headers (client
IPs, https and the public host name) and logs one warning naming the address it didn't trust. Only loopback is trusted
by default so nobody else on the LAN can fake those headers. For a proxy on the Docker bridge network:

```bash
docker run -e HomePort__TrustedProxyNetworks__0=172.16.0.0/12 ...
```

Use the narrowest network that contains the proxy (a single address like `172.17.0.1/32` is fine).

## Projects

| Project | Holds |
| --- | --- |
| `src/HomePort.Web` | The app: hosting, Blazor UI, endpoints, sign-in. One folder per feature. |
| `src/HomePort.Data` | Entities, `HomePortDb`, migrations, `DatabaseSetup`, `SecretStore`. |
| `src/HomePort.Integrations` | One folder per third-party app (typed `HttpClient` + settings class). |
| `src/HomePort.Import` | The Organizr importer. The only code that knows Organizr's storage format. |
| `tests/HomePort.Tests` | Unit and in-process tests (`HomePortFactory`). Runs in CI. |
| `tests/HomePort.Parity` | Black-box parity tests against throwaway Organizr containers. Opt-in, see [parity.md](parity.md). |

## Conventions

### One folder per feature, one line in Program.cs

Each feature in `HomePort.Web` gets a folder (`Tabs/`, `Users/`, `Homepage/`, `Gate/`, `Settings/`, ...) with:

- `<Feature>Setup.cs`: a static class with `Add<Feature>(this WebApplicationBuilder builder, ...)` for services and,
  if needed, `Use<Feature>(this WebApplication app)` for middleware.
- `<Feature>Endpoints.cs`: a static class with `Map<Feature>Endpoints(this IEndpointRouteBuilder app)`.
- Pages go under `Components/Portal/` (everyday, static) or `Components/Admin/` (interactive MudBlazor).

`Program.cs` stays short: a feature adds **one** line in the services block and/or one in the endpoints block,
nothing else. Existing examples: `Hosting/HostingSetup.cs`, `Auth/AuthSetup.cs`, `Components/UiSetup.cs`,
`Compat/CompatEndpoints.cs`.

### Plain code

- Endpoints and pages use `HomePortDb` directly. No repository layer, no mediator/CQRS, no interfaces or generics
  without a real second implementation.
- Short files, clear names, comments only where something isn't obvious.
- Times are UTC `DateTime` (the database marks them UTC on the way out). Use the registered `TimeProvider`.
- Log with `[LoggerMessage]` source-generated methods (the analyzers require it).

### Users, groups and access

- Group ids are Organizr's levels: 0 Admin, 1 Co-Admin, 2 Super User, 3 Power User, 4 User (default), 5+ custom,
  999 Guest. A check "level N" passes when the caller's group id is `<= N`; 998 means any signed-in user. Constants
  and the rule are in `HomePort.Data.GroupLevels`.
- `CurrentUser.From(httpContext)` tells you who is calling (guests have group 999).
- HomePort endpoints: `.RequireGroup(GroupLevels.CoAdmin)` (401 when not signed in, 403 when not allowed).
- Pages: `@attribute [RequireGroup(GroupLevels.CoAdmin)]`.
- Sessions are rows in `Sessions`; the cookie only names one. Every request re-checks the row and reads the user's
  current group, so revoking a session or changing a group applies at once. Sign-in flows call
  `Sessions.StartAsync(...)`; sign-out calls `Sessions.EndAsync(...)`. A session's "last seen" is never written on the
  request path (it would wait for SQLite's writer lock): code that uses a session calls `Sessions.Touch(...)`, which
  only notes it, and `SessionTouches` writes the notes every few seconds, one update per session.
- Code that changes a user's password, locks or disables the account, or changes two-factor sign-in calls
  `user.RotateSecurityStamp()` (`UserRules.RevokeSessionsAsync` does it for "sign out everywhere"). A pending
  two-factor challenge is void once the stamp changed.
- Forward auth keeps sessions in memory for a few seconds and drops them whenever `AccessGeneration` changes. Saving
  changed or deleted users and sessions through `SaveChanges` changes it on its own; code that changes them with
  `ExecuteUpdate`/`ExecuteDelete` (revoking sessions, for example) calls `db.AccessChanged()` afterwards.
  `AccessGeneration` only lives in one process, so the `admin` and `import` commands, which run beside the web app,
  call `AccessGeneration.PublishAsync` when they're done: if they changed access, it writes a new random stamp to the
  `accessGeneration` settings row, which forward auth treats as part of the generation. Forward auth reads
  `PRAGMA data_version` on a connection of its own (`Gate/DatabaseVersion`) on every check and reads the row again
  (one read shared by every check waiting) only when that moved. A command's revocation therefore reaches forward auth
  on its next check. `data_version` only compares on one connection, so when that connection is reopened (switching the
  journal mode does) `DatabaseVersion` hands out a number it never gave before and the row is read again.
- People see and end their own sessions at `/account/sessions`; admins and co-admins see anyone's from the users page
  (`Users/Sessions/`). Session ids never reach the browser: pages name a session by `SessionConsole.Handle(id)` and
  only match it against the owner's own sessions.
- People change their own password on `/account/security` (`Users/PasswordChange.cs`): current password, then the new
  one twice, with the admin reset's rules and hashing. Only offered when HomePort checks the account's password
  (`PasswordChange.Offer`): directory accounts, and everyone while sign-in is set to the directory only (`external`),
  are told to change it in the directory; accounts without a HomePort password (single sign-on) are told how they sign
  in. Both see the sign-in page's "forgot password" link when one is set. A wrong current password counts towards the
  sign-in lockout (`SignInThrottle`, same account and address keys). A change ends every other session and keeps the
  current one, and is audited as `user.password_change`, or `user.local-account-password` for the Local account, which
  also sends a security alert (`user.password_change.failed` for a wrong current password).

### Group labels

The UI never shows group numbers ("Group 998", "User (4)", "level 4"). `Components/Admin/GroupLabels.cs` turns them
into words; pass the `Group` rows the page read (any order):

| Call | Gives | Use for |
| --- | --- | --- |
| `GroupLabels.Name(id, groups)` | `User`, `Guest`, `Anyone signed in` (998), `Removed group` | the group someone is in |
| `GroupLabels.Describe(id, groups)` | `Users`, `Guests`, `Family` | the people in one group |
| `GroupLabels.AndAbove(level, groups)` | `Admins only`, `Users and above`, `Anyone signed in`, `Everyone` | a single "level N" threshold (widgets, OIDC defaults) |
| `GroupLabels.DescribeRange(groupId, groupIdMax, groups)` | `Users and above`, `Super Users to Users`, `Guests only`, `Nobody` | a tab's two columns |
| `GroupLabels.DescribeTab(groupId, groupIdMax, addToAdmin, groups)` | `Guests only, plus Admins and Co-Admins` | a tab, counting "always show to admins and co-admins" |
| `GroupLabels.Choices(groups)` | `(id, label)` per group but Guest "and above", then 998 and 999 | a "Who can see it" select |

Only role words are made plural (`User` → `Users`, `Co-Admin` → `Co-Admins`); a custom name like `Family` or `Staff` is
used as typed. A level that no longer has a group counts as the next group up ("Users and above" for a deleted 5).

### Identity attributes

An account has four identity attributes: the **display name** (`User.DisplayName`, shown wherever a person is named;
`User.NameToShow` falls back to `Username`), the **short user name** (`User.Username`: what forward auth, the
Organizr-compatible routes and cookies, the directory link and SSO into other apps match on), the **principal name**
(`User.PrincipalName`, unique) and **email addresses** (`User.Email`, the primary one, plus `User.OtherEmails`, one
per line, lower case). Code lives in `Users/Identity/`; the mapping is edited on *Admin > People > Profiles*, User
attributes section (`Components/Admin/UserAttributesSection.razor`, Admins only).

- **Where they come from.** The `attributes` property of the `ldap` section and of each `oidc.<provider>` section
  (`IdentityMapping`) names the LDAP attributes or claims per field; empty uses the source's default (AD:
  `displayName`, `sAMAccountName`, `userPrincipalName`, `mail`, `otherMailbox`; OIDC: `name`, the preset's login claim
  or `preferred_username`, `upn` then `preferred_username`, `email`, none). Several names are tried in order;
  multi-valued attributes all count, and from `proxyAddresses` only `smtp:` entries do. Names that could hold
  secrets (passwords, LAPS, keys, tokens, hashes) are refused. Entra can also read `otherMails` from Graph's `/me`
  (only `User.Read`, which its default scopes ask for).
- **Managed fields.** A field is managed when the account is linked to a source that is on (the directory under its
  current servers and base DN, a usable OIDC provider) and that source's mapping reads the field; the directory wins
  over OIDC providers, which go in sign-in button order. The user name, principal name and addresses additionally need
  a source that vouches for names (the directory, presets with a login claim, generic providers with "trust
  usernames"; Entra per account, recorded on the link as `ExternalLogin.IdentifiersVouched` at each sign-in, so a
  guest only ever manages the display name). A source that doesn't vouch never makes them read-only, so a later one
  that does can manage them. Managed fields are read-only for everyone: `UserRules`
  (`CheckUsernameAsync`, `CheckEmailAsync`, `CheckEmailChangeAsync` for clearing) and `UserIdentityEdits` refuse
  changes with a 409 naming the source; sending the stored value back is fine. `UserIdentity.ManagedFieldsAsync`
  tells a page which fields to show read-only and their source's label ("Active Directory", "Microsoft Entra",
  "Synology", ...). Unmanaged fields stay editable and sync never touches them.
  The Users page's dialog (`Users/UserForm.cs`, `UserFormSave`) and the account Profile page (`/account`: display
  name, principal name and other addresses for the person themselves; user name and email stay an admin's) show
  managed fields read-only with "From <source>" and save the rest through these rules.
- **Sync** (`IdentitySync`) runs after every directory sign-in (with the entry the sign-in read), after every OIDC
  sign-in (with its claims) and in the scheduled directory refresh (`DirectoryAttributeRefresh`, run with the
  directory photo refresh). It only writes the fields that source manages, only through the link that sign-in used,
  in its own scope and write transaction; failures never affect the sign-in. A value the source no longer has clears
  the field; an entry that couldn't be read changes nothing. It never renames an account (`Username`), and never takes
  a principal name or email another account has as user name, principal name or email: the old value stays, and a
  warning, a `user.attributes-collision` audit entry and a `SyncSkips` row say which. The Users dialog shows the row
  under its field, with the accounts that have the value now. Other addresses are taken as the source gives them.
  Changes are audited as `user.attributes`. OIDC
  providers only fill the principal name and addresses when they vouch for their names (Entra members of the
  configured tenant, presets with a login claim, generic providers with "trust usernames"), and the standard `email`
  claim only when the provider vouches for that address.
- **Other addresses are delivery addresses, not identity.** Password reset mail, "password changed" notices and
  security alerts go to them too, each address in its own message (`MailAddresses.Of`, `AccountMail`; copies beyond
  the first wait in `MailOutbox`'s own queue, so a long list holds nobody up). Any number of accounts may list one:
  `TakenByAsync` and `HoldersAsync` leave them out, and only `ListingAsync` (password reset requests) reads them.
  There's no limit on their number; `User.OtherEmailsLimit` (100,000 characters) is a sanity bound.
- **Changing other addresses** in HomePort is a sensitive change (`OtherEmailChanges`): on `/account` it takes the
  current password again (`OwnerConfirmation`, checked like a sign-in; accounts without a password can't), a token
  needs `admin:high`, sent reset links stop working, the change is audited and the addresses known before it are
  emailed once it's committed (`HomePortDb.OnCommit`). So that the check can't be walked around, the compat
  `PUT /api/v2/users/{id}` asks the same of anyone changing their own user name, password or primary address
  (`current_password`), and `UserFormSave` (the Users page) refuses changes to your own other addresses.
- **Confirming it's you** for who can sign in (`Auth/Oidc/SignInProof.cs`): `RequireAsync` or `GuardAsync` for a change to
  an account or token on a page, `Confirmation` for the sign-in settings, `ForApiAsync` then `StillAsync` in an API. The
  form shows `StepUpField` with `SignIn`, `ForSettings` or `SecondStep` to match. `OnEnter` does what
  its button does, `CanEnter` is what else the button waits for, and `Why` says why it asks when the page doesn't. A new page
  or route that asks also goes in `ConfirmedChanges`, the list Admin › Sign-in shows (`AdminConfirmListTests`).
- **Sign-in names.** The password sign-in finds the account by user name, else by principal name or primary
  address when exactly one account has it (`AccountLookup.FindForSignInAsync`); several accounts mean none, with the
  same answer as an unknown name. The directory is then asked with the account's own user name, so the bind, the
  directory link and the lockout counter (`id:<user id>`) are the same whatever was typed. Account creation, edits
  and new SSO accounts refuse a user name or address that is another account's user name, principal name or primary
  address (`AccountLookup.TakenByAsync`). Both compare identifiers with one rule, `AccountLookup.Key` (trimmed, Unicode NFC,
  invariant lower case), in code rather than in SQLite, whose NOCASE only folds ASCII. The keys are in `UserIdentifiers`,
  which every start brings in line with the accounts (`UserIdentifier.FillAsync`). An account single sign-on creates only gets an email the provider vouches for
  (`OidcIdentity.TrustedEmail`) and no other account has; otherwise it starts without one.

### Directory groups

Directory accounts can get their HomePort group from their directory groups (`Auth/DirectoryGroups/`, the `groups`
property of the `ldap` section, page `Components/Admin/DirectoryGroupsPage.razor`; reference in
[import.md](import.md#directory-group-mapping-groups)). It's built like the single sign-on group mappings and reuses
their editor (`GroupMappingEditor`, with its own labels and "everyone else" text).

- `LdapGateway` reads the groups when the lookup asks (`LdapLookup.Groups`) through `LdapGroupReader`, which only sees
  searches through a delegate (`LdapSearch` in, `LdapSearchResult` out), so `LdapGroupReaderTests` drive it without a
  directory: `memberOf`, the groups listing the person (Active Directory's in-chain rule when nested groups are on), the
  AD primary group, names for `memberOf` groups the search missed. `LdapPerson.Groups` is null whenever the list could
  be incomplete. Sign-in tests set `LdapPerson.Groups` on `FakeLdapGateway.People` (null: unreadable) and
  `FakeLdapGateway.NestedGroups` for groups only the in-chain rule finds.
- `DirectoryGroupMapper.Decide` is pure (match, most privileged wins, earlier on a tie; an incomplete list is
  `Unreadable`). `DirectoryGroupSync.ApplyAsync` changes an account in one serialized write: only directory accounts
  (`Manages`) that still have exactly the directory link (`IdentityLink`) the lookup was for and, at sign-in, the security
  stamp the password was checked under; never the last active Admin; audited through `AdminAudit.MappedGroup` (`group 4 to 0, from directory group mapping`)
  and no acting user, which `AuditAlerts` reads like any other group change. A move up to Co-Admin or Admin also clears
  the local password copy, rotates the security stamp and ends earlier sessions (a password recorded as set on purpose
  stays; `DirectoryGroupChange.PasswordCleared` says whether one went; sign-in syncs the new stamp so its own session
  starts), Co-Admin to Admin too when a password is there; a promotion by hand of a directory account does the same,
  sessions included, through `DirectoryGroupSync.ForgetPasswordCopyOnPromotionAsync` (`UserForm`, the users API;
  inside their write transaction).
  `DirectoryAttributeRefresh.LookupName` looks own-name links up by the whole user name, never the truncated subject. Accounts are compared with their link in its truncated form (`PasswordSignIn.IsOwnDirectoryName`).
  Password sign-in applies it after the account checks, without
  saving a local copy when the mapping gives Co-Admin or higher, and refuses before them when the mapping says so
  (`DirectoryGroupSync.RefuseAsync`: local copy and sessions go only when the link and the pre-bind stamp and hash check
  out, `DirectoryRefusal`). While "refuse when nothing matches" is on, directory
  accounts only use the local fallback when the bind was `Unreachable` (`LdapDirectory.SignInAsync` returns the bind
  status). `DirectoryAttributeRefresh` applies the mapping too.
- With `both`, `User.PasswordFromDirectory` says whether the saved hash is a directory copy (`DirectoryPasswordCopy`,
  auth-and-sso.md §9 item 20): every write of `PasswordHash` sets it (false for a password set on purpose, null for an
  import or a cleared hash), and a copy is refused when the server itself turned the bind down
  (`LdapSignIn.Refused`, not a TLS, certificate, busy or unavailable failure). `DirectoryPasswordCopy.RecordAllAsync`
  runs after migrations so what only the audit log shows is kept past retention.
- "Test as user" is `DirectoryGroupPreview.RunAsync`, shared by the page and `POST /api/directory-groups/preview`; it
  finds the account like sign-in does (`AccountLookup.FindForSignInAsync`, then the account's own user name for the
  lookup) and applies the same exemptions as sign-in before it says anything. With the mapping off it still says what
  the mapping would do, but the outcome fields (`groupId`, `denied`, `account`) are what sign-in really does.
- Saving asks for a confirmation whenever who becomes a Co-Admin or Admin may change (`DirectoryGroupsAdmin.NeedsConfirmation`,
  checked again on the server; the dialog names everyone through `PrivilegedPopulations`).

### Sign-in hooks

Sign-in methods and the things that happen around a sign-in (OIDC buttons, SSO cookies for Jellyfin/Seerr/Plex,
avatar sync, the compat cookie) are separate features, so they meet in `Auth/SignInHooks.cs` instead of in each
other's files. Register from your own `<Feature>Setup`, never by editing another feature:

```csharp
var hooks = builder.SignInHooks();   // after AddHomePortAuth
hooks.AddButtons((http, ct) => Task.FromResult<IEnumerable<SignInButton>>([new("entra", "Sign in with Microsoft", "/signin/entra", 10)]));
hooks.OnSignedIn((e, ct) => e.Method == "ldap" ? SetJellyfinCookieAsync(e, ct) : Task.CompletedTask);
hooks.OnSigningOut((http, user, ct) => ClearJellyfinCookieAsync(http, ct));
```

A sign-in flow, once it has checked the credentials:

```csharp
await Sessions.StartAsync(http, user, lifetime);
await http.RequestServices.GetRequiredService<SignInHooks>()
    .RunSignedInAsync(new SignInEvent(http, user, "ldap", password, new Dictionary<string, string>()), ct);
```

`Sessions.EndAsync` runs the signing-out hooks before it revokes the session. Hooks run in registration order; one
that throws is logged and skipped. `SignInEvent.Password` is only there for SSO into apps that need it: never store
or log it, and keep secrets out of exception messages. OIDC sign-ins put the names their provider vouches for in
`SignInEvent.ProviderTokens` as `trustedUsername` and `trustedEmail` (absent when it doesn't vouch for them); SSO that
picks an account in another app by name (Jellyfin Quick Connect in `Sso/`) must use only those and, when
`User.IdentifiersTrusted` is set, the HomePort username and email.

Every request is authenticated by the HomePort cookie or, failing that, the Organizr-compatible
`organizr_token_<uuid>` cookie (`Auth/CompatAuthenticationHandler.cs`), so `CurrentUser.From` works the same for
both. That cookie's token carries the claims of docs/spec/auth-and-sso.md §3 plus one of HomePort's own, `sid`, the
HomePort session it belongs to (`Auth/CompatToken.cs`). When `CookieDomain` is set, every app under it receives
`organizr_token_<uuid>`, so by default it then only counts for forward auth (`/api/v2/auth/...`, `/auth/check` and the
built-in gate's shared-cookie check), never on HomePort's own pages and API: *Admin > Sign-in > Organizr
compatibility*, `signin.organizrCookieForwardAuthOnly` (null follows the cookie domain). `signin.organizrCookieHostOnly`
stops putting it on the cookie domain at all, for when no gate on another host reads it. `/api/v2/token/validate`
still checks a token passed to it in the query or form, as the spec says. A feature that protects other hosts (a gate)
lists them with `builder.SignInReturnHosts().Add(...)` so the sign-in page may send people back there (`?rd=`); any
other host is refused.

The session cookie (`Auth/SessionCookie.cs`) is always host-only, whatever `CookieDomain` says: `__Host-homeport_session`
(`Secure`, `Path=/`, no `Domain`) over https, and for requests to the https `PublicUrl`'s host; `homeport_session`
over plain http (a LAN address), where a browser would drop a `Secure` cookie. Chunks keep the name (`...C1`, `...C2`).
While a change between http and https waits to be confirmed, each address keeps its own cookie. Use
`AddressSnapshot.PublicUrlFor(http)` for a link or cookie that belongs to one request, and `FlowCookies` for the short-lived
cookies of a sign-in in progress. A cookie issued over plain http says so inside. One from HomePort's
public host, or from the host it had over http, never counts over https once HomePort is at an https address; from that
former host, Organizr-compatible cookies issued before the move was confirmed count nowhere (`SessionCookie.PlainCounts`).
Older versions put `homeport_session` on the cookie domain: a request carrying only that is signed in once, the same
ticket is reissued under the current name, and the old cookie is expired on the cookie domain and on the host. Tickets
issued since carry a marker, so one that arrives under the old name over https (planted by a sibling subdomain) is
refused; old tickets are never renewed as they are and expire within the 7-day idle timeout, which bounds the migration.

### Email, password reset and registration

- **Sending email**: `Mail/Mailer.cs` (scoped) with the saved `MailSettings` (section `mail`, secret `mail.password`
  or a `file:` reference in `passwordFile`, edited on `/admin/email`, Admins only). `await mailer.SendAsync(new
  OutgoingMail(to, subject, body), ct)` sends one plain-text email in one SMTP conversation (`Mail/SmtpConnection.cs`,
  HomePort's own client: STARTTLS, implicit TLS or none, AUTH PLAIN/LOGIN, at most 30 s) and throws `MailException`
  whose message is safe to show and log (built from the failure kind and reply code, never the server's text). The
  certificate and host name are always checked; `useCustomCertificate` checks the chain against the Homepage page's
  uploaded CA instead of the system roots (host name still checked). A password is never sent unencrypted. Never log
  or audit a message body: reset and confirmation emails carry tokens.
- **Links in emails** use `mailer.LinkBase(settings)`: the email page's `portalUrl`, else `HomePort__PublicUrl`;
  never the request's host. `CanSendLinksAsync` says whether email and a link base are both there.
- **A `BackgroundService` never lets an exception out of `ExecuteAsync`**: .NET stops HomePort for it. Catch every exception
  of one round inside the loop (`when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)`,
  as a time-out is an `OperationCanceledException` too), log it and try again on the next tick (`BackgroundRoundTests`).
- **Background work**: `MailOutbox.TryQueue((services, ct) => ...)` runs work (in its own scope) one item at a time;
  `TryQueueCopies` is a second queue for the copies to people's further addresses.
  Anything whose answer must not depend on an account existing queues the whole job there, lookup included.
- **Tokens** (`SelfService/AccountTokens.cs`, table `AccountTokens`): 32 random bytes, only SHA-256 stored, deleted
  when used inside the caller's write transaction. A reset row carries the account's email and security stamp and
  only works while both are unchanged; a registration row carries the asked-for name, email and password hash (the
  account only exists once the link is used).
- **Password reset** (`SelfService/PasswordRecovery.cs`): `/signin/recover` and the compat `POST /api/v2/users/recover`
  call `RequestAsync`, which only checks the per-address limit and queues `ProcessAsync`. That finds accounts with
  `AccountLookup.HoldersAsync` (user name, principal name, primary address), then `ListingAsync` (other addresses),
  and mails every address of each.
  `RecoveryKind` decides per
  account (eligible, directory, single sign-on, admin while `recoveryForAdmins` is off, blocked, no usable email),
  reusing `PasswordChange.OfferAsync`. `/signin/reset?token=` shows the form (a GET changes nothing); `ResetAsync`
  re-checks the link in one `BEGIN IMMEDIATE` transaction, sets the hash, `UserRules.RevokeSessionsAsync` (signs out
  everywhere, rotates the stamp), leaves two-factor alone and audits `user.password_reset`.
- **Registration** (`SelfService/Registration.cs`, section `signin.selfservice`, secret `signin.registrationPassword`):
  off by default. New accounts get `AuthSource = "register"` (`Registration.AuthSource`), `IdentifiersTrusted =
  false`, and a group from `Registration.GroupAsync` (never Admin, Co-Admin or Guest; null closes registration). Name
  checks go through `UserRules.CheckUsernameAsync`/`CheckEmailAsync` (`AccountLookup.TakenByAsync`: anyone's user
  name, principal name or primary address) plus directory link subjects. Directory sign-in
  refuses to reach a `register` account unless it is linked to it (`PasswordSignIn.UseExistingAccountAsync`).
- **Limits**: `SelfService/RequestLimits.cs` (singleton, sliding windows per key, bounded memory): `recover-ip:`,
  `recover-user:`, `link-ip:`, `register-ip:` and `mail-test:<admin id>`; the plugins add `invite-ip:`,
  `invite-create:<user id>`, `chat-user:<user id>`, `healthchecks-run:<user id>` and `shuckstop-run:<user id>`; the
  compat 2FA routes add `2fa-setup:<user id>` and `2fa-code:<user id>`.
- **Sign-in page links**: `SelfServiceLinks.ForSignInAsync` picks "Forgot password?" (HomePort's reset page while it
  works, else `loginResetUrl`, else the password portal's forgot page), "Forgot username?" (`loginForgotUsernameUrl`
  when it's an http(s) address, else none) and "Create account" (`loginRegisterUrl` when set, else HomePort's form
  while open, else the portal's register page).
- **Password portal** (`SelfService/PasswordPortalSettings.cs`, `passwordPortal` in `signin.selfservice`): an optional
  outside site for directory passwords. Its links (`ChangeLink`, `ForgotLink`, `RegisterLink`) re-check the address
  every time they're read (https, or http to a LAN host; no credentials), so only `Problem()` decides what saves.
  `PasswordRecovery.DirectoryResetLink` is `loginResetUrl`, else the portal's forgot page.
- **Password expiry** (`SelfService/PasswordExpiry.cs`): an Active Directory sign-in also asks for
  `msDS-UserPasswordExpiryTimeComputed` in the lookup it does as the person; `PasswordCheck.PasswordExpires` (kept
  across the two-factor step in `TwoFactorPending.Entry`) lands in `Session.PasswordExpires`, as does a single
  sign-on's `ship_pwd_expires_at` claim (`OidcSessionInfo`), and
  `Components/Layout/PasswordExpiryBanner.razor` in the portal layout reads only that column. Dismissing sets a
  browser-session cookie derived from the session id (`js/password-expiry.js`).
- The pages (`Components/Portal/RecoverPassword.razor`, `ResetPassword.razor`, `Register.razor`,
  `ConfirmRegistration.razor`) are static sign-in pages. Blazor only runs a form handler when that form is on the
  page, so each renders its form on every POST before the handler decides what to show. Admin docs:
  [email-and-self-service.md](email-and-self-service.md).

### UI

- **Words.** HomePort, SHIP and Rigging use the same words for the same things: the
  [OwnWaters glossary](https://github.com/joshlove007/OwnWaters/blob/main/docs/glossary.md) has them (the gate's sign-in
  modes and fields, status words, Delete or Remove). Ids, API values and the import format keep their own names.
- Everyday pages (`Components/Portal/`) are static server-rendered HTML in `PortalLayout`. No live connection.
  A static page outside that folder says `@attribute [ExcludeFromInteractiveRouting]` itself (the Portal folder's
  `_Imports.razor` does it there), so a link to it from an admin page is a full page load; a test checks every page in
  `PortalLayout` or `SignInLayout`. Both inherit `StaticLayout`: if the live admin connection still lands on a portal
  address (Back or Forward, a programmatic `NavigateTo`, a connection resumed there, which shows the not-found page),
  the layout renders nothing and loads the address as a normal page.
- Admin pages (`Components/Admin/`) use MudBlazor in `AdminLayout` and declare `@rendermode InteractiveServer`.
- **Add an admin page = add the attribute, never edit AdminLayout.** The admin menu is built from the pages
  themselves:

  ```razor
  @page "/admin/tabs"
  @rendermode InteractiveServer
  @attribute [RequireGroup(GroupLevels.CoAdmin)]
  @attribute [AdminNav("Tabs", Icon = Icons.Material.Filled.Tab, Group = "Portal", Order = 20)]
  ```

  Links without a `Group` come first; groups sort by their lowest `Order`, links inside by `Order` then title. Pages
  whose route has parameters aren't listed, and links the caller's group can't open are hidden. Every entry has an
  `Icon`. Today's groups, most used first: People (10s: Users, Groups, Profiles), Portal (20s: Tabs, Homepage, Portal
  settings, Announcements), Sign-in (30s: Sign-in, Single sign-on, App sign-on, Recovery & sign-up), Access (40s: Gate,
  Forward auth, API tokens), System (60s: Audit log, Email, Security alerts, Backup & restore) and Plugins (70s: one
  Plugins page). **At most `AdminNav.MaxMenuEntries` (20) entries**, so the drawer fits a 900px-tall window without
  scrolling; `AdminShellTests` fails past it. A page earns an entry only when admins open it about monthly; anything
  else is a section of a page or a sub-page. Put a page where it's used, not where its technology lives: Plex, Jellyfin
  and Seerr sign-on are one *App sign-on* page with a card each, and settings for homepage features without a card
  (the YouTube key) are a card on *Portal > Homepage*.
  - **Sub-pages** say `Parent = "/admin/plugins"` (the menu entry's path) and their parent's `Group`: they aren't in the
    menu, the parent's entry stays highlighted while one is open, `AdminPageShell` draws a "Plugins › Chat" breadcrumb
    (group › parent › page; the group is left out when it's the parent's own name) and Ctrl K lists them under
    "Admin · Plugins", once something is typed. Today: each plugin's settings (under *Plugins*, which lists them with
    their switch and status from `Plugins/PluginList.cs`; a new plugin adds its line there), *Directory groups* (under
    Sign-in, also linked from Groups) and *Import from Organizr* (under Backup & restore). A page whose route has values
    (`/admin/oidc/{Provider}`, `/admin/users/{UserId}/sessions`) passes `<AdminPageShell Parent="/admin/oidc">` itself.
  - **Sections**: a part of a page that used to be a page of its own keeps its name in Ctrl K with
    `[AdminNavSection("Categories", "/admin/categories")]` (a second route of the page, or `"/admin/profiles#pictures"`);
    `AdminsOnly = true` hides it from Co-Admins. Categories is a view of the Tabs page (`/admin/tabs` and
    `/admin/categories`, a tab strip between them); *Profiles* holds Profile pictures and User attributes.
  - **Settings**: Ctrl K also finds every card heading and field label on these pages, from
    `Components/Admin/admin-settings.txt`. That list is made from the pages' source: after changing a heading or a label, run
    `node tests/HomePort.Tests/Settings/admin-settings.mjs` and commit it (`AdminSettingsTests` fails until then, and says
    what differs). It's one sorted line per setting. After a merge, just run it again. Anything behind a condition the
    script can't read is for Admins only; parts of a form that several pages share are named in its `onlyOn`, and what an
    Admin sees when a page opens in `atFirst`. For a setting that isn't on the page then, the script works out from the page's
    code which button, panel or other setting brings it up, and puts that in the list too. When it can't tell, the setting is
    left out, as are labels put together in code; `--left` lists the ones left out. Other words people look for (2FA, SMTP,
    dark mode) go in `alsoCalled` in the script.
  - **Old addresses keep working**: a page that moves adds its old route to `Components/Admin/AdminMoved.razor` (a
    redirect while prerendering, a client-side move once live), or keeps it as a second route.
  - **Folding**: every group but the open page's folds from its heading; the browser remembers which in the
    `homeport_admin_nav` cookie (`js/admin-nav.js`, path `/admin`), which AdminLayout reads while prerendering.
  `Group = "Homepage"` (`AdminNav.HomepageGroup`) is special: a homepage widget's settings page is a sub-page of
  *Portal > Homepage*, which lists every widget with its logo (and a Settings link once added), and the page itself
  gets a "Portal › Homepage › Plex" breadcrumb and, under its title, the widget's switch, who-sees-it and refresh.
  A page with its own refresh field says `EditsRefresh = true`, and the panel leaves refresh out (one field per
  setting). A page for several widgets that are one thing to an admin (Custom HTML's eight blocks) says
  `GroupsWidgets = true`: it shows each one's switch and who-sees-it itself, so there's no panel, and the Homepage
  page lists them as one row and one gallery tile (`HomepageWidgetRows.Bundle`). The panel's "Needs setup" follows the page's Save: admin pages raise `AdminChanges` after a successful
  save (`AdminPage.ChangeAsync` does it; a page saving another way calls `Changes.Raise(this)`).
- The admin shell (`Components/Layout/AdminLayout.razor`, `wwwroot/css/admin.css`) renders the shared
  `HomePortHeader` (see [Header](#header)) with the tag "Admin", and puts a drawer button (phones) and "← Portal" in
  its `Leading` slot. The drawer is always there from 600px up. Light/dark is the header's `homeport_theme` choice:
  AdminLayout reads the cookie while prerendering (so MudBlazor's first paint is right; with no cookie a
  `prefers-color-scheme` stylesheet covers it until the live connection asks the browser) and
  `wwwroot/js/admin-theme.js` passes header.js's `hp:themechange` to MudBlazor. Snackbars are bottom centre (set once
  in `Components/UiSetup.cs`, see [Settings forms](#settings-forms)).
- The admin Overview (`/admin`, `Components/Admin/AdminHome.razor`) reads `Admin/Overview/AdminOverview.cs`: a setup
  checklist, a health card and the latest ten lines of audit activity in words (`ActivityText`). Lines fold: someone's
  successful sign-ins one way on one day ("bob signed in 9 times today"), and any other run of one person's entries of
  one kind (`ActivityText.Family`: a widget's own settings and the homepage list's switch both "change a homepage
  widget") at most 10 minutes apart, naming up to three things it touched ("critic changed 8 homepage widgets" with
  "Calendar, Custom HTML 1, Pi-hole +5"; "3 failed sign-ins (unknown account)" with "this computer"). Failures never
  fold into successes, so failed sign-ins and refusals stay in view, and changes to access, sign-in or secrets
  (`ActivityText.StandsAlone`: a group change, lock or password on an account, groups, single sign-on, the gate,
  settings, a new account in the Admin or Co-Admin group or in a group the entry doesn't name, anything naming a
  password, key, token, secret or certificate, also as a field name like `apiKey` or `client_secret`) never fold: each
  keeps its own line and its detail in full. Folded lines count what they touched by the stored id (`Tab 4`), so a
  renamed tab is one tab, shown by its newest name. It must stay fast and work while
  apps are down, so it never calls an app or identity provider: only the database, settings, local files and memory
  (homepage loads are counted in memory by `Homepage/WidgetHealth.cs`: a card's data load, or a `GET` route with
  `.WithWidgetErrors` whose own path words aren't `test`, `search`, `metadata` or `names`, counts when it fails or
  when it got an answer from the app; one that read nothing counts as neither, and a 200 answer with a `failure`
  field (`HomepageCardFailure`) counts as failed, since the card shows a problem; so does a route that answers its app's
  failure with a 4xx, as the Plex, Emby and Jellyfin compat reads do with 401 "API error" and 422 "connection error":
  they call `UpstreamReads.Failed(http)`, which gate refusals with the same statuses never do). Facts only admins may see (database, backups,
  two-factor sign-in of admins, the importer) are left out for co-admins.
  The checklist's optional steps can be hidden ("Not for me"). "Keep a backup" can't: it's done when the newest
  copy in `backups/` is at most 30 days old, or with automatic backups on at most two rounds old (2 days or 2 weeks), so
  a schedule that fails shows. For an hour after the backup settings were saved the first copy may still be on its way.
  Times in the future (the clock ran ahead) don't count, here, for the schedule and for the retention.
  `Hosting/ClockAhead.cs` is that rule (more than five minutes ahead), for whatever else waits for a time to pass: logbook
  and security alerts, plugin schedules, the picture refresh, "last seen" and "last used", confirming and re-checking a
  sign-in. A session that started ahead ends when it is refused, so the person signs in again. Use it for a new one.
- Admin pages don't use `<HeadContent>`: the live HeadOutlet rebuilds it when it starts, dropping its styles for a
  moment, so the admin stylesheets and scripts are in `App.razor`'s static head. So is a stylesheet that several pages
  share (`css/admin-access.css`, `css/ship-lists.css`): linked in a page's body it arrives after the first paint, and the
  page jumps. Only a page with a stylesheet all its own links it in its body (as Gate does with `css/gate-admin.css`).
- A date in text is `d MMM yyyy` ("5 Jan 2027"), with the day of the week where there is room (`<LocalDate>`). The pages people
  see outside Admin write times in the browser's own short style (`js/account.js`, `js/speedtest.js`).
- Times on admin pages: wrap the page in `<BrowserZone>` and show each time with `<LocalTime Value="..." />` ("3 hours
  ago", the full date and time in the viewer's own time zone on hover and focus; UTC until the browser has answered).
  "Yesterday" and "3 days ago" count calendar days in that zone, and the words move on once a minute while the page is
  live (one timer per `BrowserZone`). `Focusable="false"` keeps a time out of the Tab order (screen readers still get
  the full time): Backups does that, so its rows aren't a string of stops that do nothing.
- **Keyboard.** Escape closes every admin dialog (`MudDialogProvider CloseOnEscapeKey` in AdminLayout; closing counts
  as Cancel). A dialog with fields implements `IUnsavedEdits` (`UnsavedDialogs.cs`), so closing it with edits asks first; Escape inside a field counts what was just typed there (`admin-focus.js`). The same class keeps one dialog of each kind open at a time, so a double-click or a held Enter never stacks them: show dialogs through `IDialogService`, and give an editor `EditorParameters` with the id of what it edits. A question asked twice gets its yes once; only "Confirm it's you" and "Discard unsaved changes?" give everybody who asked the same answer. A form or panel that opens in place on an `AdminPage` moves focus with `Focus` (`PageFocus.cs`,
  `wwwroot/js/admin-focus.js`): `Focus.Open("#form-id")` when it opens (the first field gets focus, the button that
  opened it is remembered, even if it disables itself), `Focus.Move("#button-id")` for the next step of the same flow
  (a new token's Copy button), and `Focus.Return()` on Cancel, Done or Save (back to that button). The moves run after
  the next render (`AdminPage.OnAfterRenderAsync`; a page overriding it calls the base).
- **Values to paste somewhere else** get a copy button: `<CopyField>` for a read-only field, `<CopyButton For="id">` next
  to text (`Components/Admin/`), and on static pages a `<button data-hp-copy="id" hidden>` with a `data-hp-copy-label`
  span. `wwwroot/js/copy.js` does the copying in the click itself, also over plain http, where browsers have no clipboard
  API. What's copied is always on the page.
- **Commands for the server** come from `HostCommands` (`Hosting/`), which knows whether HomePort runs in a container and
  the container's id. Use its `ForStrangers` on a page anybody can open.
- **Loading bars** (`MudProgressLinear`) are called "Loading" for screen readers without the page saying so
  (`MudInputDefaults.cs`); give one an `aria-label` when it stands for something else ("Working").
- **Destructive actions** look the same everywhere: a grey outline icon (`Class="hp-danger-icon"` on a
  `MudIconButton`, or `hp-menu-danger` on a kebab menu's Delete) that turns red only when pointed at or focused, and
  a confirm dialog whose button is the one red thing (`AdminPage.ConfirmAsync`, `UserConfirmDialog`: a filled
  `Color.Error` button, which takes its colours from the theme the dialog is drawn in).
- **Add a section to the account area the same way**: `@attribute [AccountLink("Sessions", "Where you're signed in",
  Order = 20, Icon = Icons.Material.Outlined.Devices)]` on a `Components/Portal/` page, and wrap the page in
  `<AccountShell Section="/account/sessions" Title="Sessions">`. The shell draws the section menu (left on wide screens,
  tabs across the top on narrow ones) from those attributes, one column of `hp-account-card`s at most 720px wide, and
  loads `account.css` and `js/account.js` (local times in `<time data-hp-local>` tooltips; build them with
  `AccountTime.Element`). The user menu's "Account" entry opens Profile (`/account`); a page that belongs to a section
  without being one (`/account/picture`) passes that section's path.
- **File fields use the shared drop zone** (the library's `DropZone`), never a bare `<input type="file">`: a
  dashed box ("Drop … here or browse") with the real input lying invisibly over it, so clicking, dropping and the
  keyboard all work without script. On a static page give it a `Name` inside a normal form and load
  `_content/OwnWaters.UI/ownwaters-dropzone.js` (chosen file chip, picture preview with `PreviewId`, and a hint for a file that's too big or of the
  wrong type); on an interactive page give it `OnChange` (Blazor's `InputFile`; files over `MaxBytes` are stopped
  before upload). The server still checks every file.
- Colors and fonts come from the [shared library](#shared-library): its `ownwaters.css` has them as `--ow-*` variables, and
  its `OwnWatersTheme` is the same for MudBlazor. HomePort's own CSS uses them as `--hp-*`: `wwwroot/app.css` gives each
  variable its `--hp-` name, and adds the few only HomePort has (`--hp-scroll-shadow`, `--hp-icon-tile*`). Values follow
  the shared design tokens ([branding/tokens.md](branding/tokens.md)): links, selected items and the focus
  ring in the primary colour (`#1d4ed8` light, `#60a5fa` dark), field outlines `--hp-input-border` (3:1), corners 12px
  on cards and 8px on buttons and fields, monospace text in `--hp-font-mono`. The font is
  Inter, self-hosted by the library (SIL OFL 1.1, license beside it); there is no second heading font.
  Until it has arrived, `app.css` draws text in Segoe UI or Arial scaled to Inter's width and height ("Inter from ..."), so
  lines break in the same places and the page doesn't jump. Put those names after "Inter" wherever you name it.
  `.hp-stack` spaces its direct children evenly (`--hp-stack-space`, default 1rem).
- **Empty states** look the same everywhere: `<EmptyState Icon="@Icons.Material.Outlined.Bookmarks" Text="No bookmarks
  yet. …" />` (the shared library's, plain HTML so static and MudBlazor pages can both use it) draws a
  48px muted icon, one sentence and an optional primary action (`<Action>`, a filled button). Leave the action out when
  the same button is already in view just above. Not a blue info alert: those read as warnings.
- **Motion** tokens come from the library too: `--hp-ease` (`cubic-bezier(.2, 0, 0, 1)`) and `--hp-motion-fast/-medium/-slow`
  (120/160/200ms). Menus and popovers (the launcher, the account menu, MudBlazor popovers) scale-fade from the corner
  they hang from, categories open and close, the open tab fades in, the phone menu slides. Everything is inside
  `prefers-reduced-motion: no-preference`; under `reduce`, transitions end at once and decorative animations stop
  (progress indicators keep moving).
- **Installable**: `wwwroot/manifest.webmanifest` (linked from `App.razor`, `display: standalone`, `start_url` `/`)
  with icons in `wwwroot/pwa/` made from `homeport-logo.svg` (192 and 512, a 512 maskable one with the logo inside
  the safe zone, and a 180px `apple-touch-icon`), and a service worker that only keeps versioned static files; see
  [Installable app](#installable-app).
- The sign-in pages (`/signin` with its two-factor step, `/signin/continue`, `/sso/plex/continue`) use
  `Components/Layout/SignInLayout.razor`, which puts them in the shared library's `SignInFrame`: no header or menu, the
  brand above one card (`ow-signin-card`) and a small "System · Light · Dark" row of text buttons under it (the same
  `homeport_theme` cookie; System deletes it). The frame's styles and the theme row's script are the library's
  (`ownwaters-signin.css` and `.js`); the forms' are HomePort's (`wwwroot/signin.css` and `signin.js`). The single sign-on
  error page (`Auth/Oidc/OidcErrors.cs`) builds the same markup with the library's `SignInChrome` and `HomePortSignIn`. Each step has exactly one filled
  (`hp-button`) action; everything else is outlined (`hp-signin-secondary`) or a link. Admins can upload a background
  photo on `/admin/signin` (JPEG, PNG or WebP up to 8 MB, checked with `ImageCheck`); it's kept in
  `<DataPath>/images/signin` under its content hash and served to everyone at `/signin/background/<hash>.<ext>`, cached
  for a year (settings section `signin.background`: `file`, `dim`).
- The tab shell is `Components/Portal/Home.razor` (`/`, `/tab/{name}` and `/#<name>`) in `PortalLayout`; the rules
  behind it (visibility, URL variables, icon references) live in `Tabs/`. `wwwroot/js/portal.js` switches panes
  without reloading iframes. Tab icons are image URLs, uploads in `<DataPath>/images/tabs` (served at
  `/images/tabs/<file>`), dashboard-icons names such as `plex`, or icon-font references (below). Show an icon with
  `<TabIconView Icon="TabIcons.Resolve(reference)" />`, not its `Url`: icon-font icons only have the generic image as
  their `Url`.
- Deep links: `/tab/<name>` and Organizr's `/#<name>` open that tab; a tab the caller can't see sends a guest to
  `/signin?rd=/tab/<name>` (back to the tab after signing in) and is a 404 for someone signed in. Guests at `/` with
  no tab of their own get a small `no-store` page instead of a redirect, because only the browser knows the `#<name>`:
  portal.js sends `/#<name>` on to `/tab/<name>` (always a site-relative path, the name URL-encoded) and anything else
  to `/signin`; without JavaScript a `<noscript>` refresh goes to `/signin`.
- Tabs are reached through the sidebar or the app launcher (the 9-dot button, `Components/Portal/AppLauncher.razor`),
  never both; the quick switcher (Ctrl+K) works with either. The `portal` section's `navigationStyle` (`sidebar`,
  the default: the header's menu button hides and shows it; or `launcher`: no sidebar, content full width) is
  the default, set on *Admin > Portal > Portal settings*; signed-in people can pick their own on `/account/preferences`, stored in their own
  section `portal.user.<id>` (`UserPortalSettings`). `PortalNavigation.Resolve` decides; guests get the default.
  The launcher on wide screens is a 472px popover, four tiles to a row, `max-height: min(70vh, 640px)`; its tiles
  scroll in `.hp-launcher-body`, which shades an edge with more tiles beyond it (CSS only, `--hp-scroll-shadow`). On
  opening and after each change to the filter (which also scrolls back to the top), `header.js` sizes the body to whole rows (the tallest grid cell of each row counts; it ends 8px under the
  last row that fits, or where the next row starts if that's sooner, never through a tile; on a short window where the 70vh cap leaves no room for even the first whole row, the cap rises just enough for it when the window has room below the button for the row itself, the 8px under it cut short if need be, never past its bottom less 8px; a lone row gets the body's whole height when it fits)
  and, while more tiles wait below (not just a lone row's padding), sets `data-hp-more` on the panel for a 16px fade into the surface at the bottom
  edge (clear of the scrollbar gutter). Names
  wrap to two lines. With more than 12 tabs (`AppLauncher.FilterFrom`) a "Filter apps" field sits at the top: it takes
  focus on opening on wide screens (on phones the current tile does, so no keyboard pops up), matches tab and category
  names, Enter opens the first match, Down moves to the tiles, Up from the top row and typing on a tile go back to it.
  On phones the launcher is a full-width sheet under the header. In both navigation styles the desktop header shows the
  open tab's logo and name after the brand (`HeaderModel.TitleIcon`/`Title`; `header.js` copies the logo from the
  tab's menu link on `hp:tabshown`), so the header's Reload and Open buttons always say which app they act on. Every tab is in the launcher; Organizr's
  `splash` flag is kept for the compat routes and the importer but nothing reads it, and the tab editor doesn't offer it.
- **Skip to content.** `PortalLayout` starts with a `.hp-skip-link` ("Skip to content", out of sight until focused),
  the first thing Tab reaches; it moves focus to `<main id="hp-main" tabindex="-1">` (`portal.js` does it without a
  `#fragment`, which would read as a tab name). Nothing takes focus on page load.
- Admin lists (`wwwroot/css/admin-lists.css`, linked in `App.razor`'s head; Tabs, Categories and Groups use it, and any
  admin list can): `<AdminPageShell Wide="true">` with the add button as its action, a `.hp-list-toolbar` with a search box, then `.hp-list` of
  48px `.hp-list-row`s laid out by a `--hp-list-grid` the page sets (`.hp-tab-list` and friends), sticky
  `.hp-list-group-head`s, a logo on `.hp-list-tile`, the name as a `button.hp-list-title` (row click = edit, the button
  makes it keyboard reachable), one line of `.hp-list-sub` cut with an ellipsis (full text in `title`), at most one
  visible action (a switch), everything else in a kebab `MudMenu` with Delete last as `.hp-menu-danger` (grey until
  pointed at, always confirmed). Below 600px rows drop the columns and show `.hp-list-sub-mobile` instead. The Tabs
  list's Opens column shows the "this window, with the HomePort bar" mode as "This window", and its search matches how
  a tab opens ("this window"). A list or table with nothing
  in it shows the `EmptyState` alone, not column headings over nothing (the gate's apps).
- The tab editor (`Components/Admin/TabDialog.razor`) has Basics, Who sees it and Advanced; fields only say what's
  missing once typed in and left, or on Add/Save. New tabs from the admin page start enabled
  (`TabRules.NewForEditorAsync`; the compat routes keep the spec's disabled default). `/admin/tabs?edit=<id>` opens a
  tab's editor (the portal's "Edit tab" link). Its "Check if this app can be shown inside HomePort" button runs
  `Tabs/FrameCheck.cs`, also at `POST /api/tabs/frame-check` (JSON `{"url": "...", "tabId": 12}`, Co-Admin and up):
  one GET of the address (its variables filled in for the calling admin as the portal would; one without a value
  for them means no check and no hint), asked as a frame (`Sec-Fetch-Dest: iframe`, as browsers send it, since some
  apps refuse only windows), headers only, within 5 seconds, certificates checked as usual (a certificate
  that was checked and refused says so; any other TLS failure, like a port that doesn't speak TLS, is no answer), no cookies or proxy, redirects followed only on the same
  host and scheme (at most 3), and the connection refuses loopback, link-local (169.254.169.254 included), multicast
  and cloud metadata addresses (private LAN addresses are fine). It reads `X-Frame-Options` and CSP `frame-ancestors`
  against HomePort's origin; an http:// app (or a redirect to one) under an https:// portal is blocked as mixed
  content, except on this computer's own addresses (localhost, `*.localhost`, 127.0.0.0/8, `[::1]`), which browsers
  allow and the check doesn't contact, so those read as unknown. So it can't be used to map the network, every way of getting no answer (timeout, refusal, an address it
  won't contact, a redirect elsewhere) gives the same message, each person gets 6 checks a minute (429 after that;
  the editor shares the limit, `Tabs/FrameCheckGate.cs`), and every check is audited as `tab.framecheck` with the
  host, port and verdict. The frame check is the one outside call that doesn't use a typed client from
  `IHttpClientFactory`: each check builds its own `SocketsHttpHandler` (from `FrameCheckSettings`) so its certificate
  callback can record a refusal for that check alone, and disposes it afterwards. The rate limit keeps that cheap.
- When a check finds a saved tab can't be framed, `Tabs/TabFrameHints.cs` keeps it in the settings section
  `tabs.frameHints` (tab id → a short hash of HomePort's origin the check ran for and the `Url` checked; a passing
  check removes it, one that couldn't tell leaves it; ids of deleted tabs are dropped on every save, both deletes
  forget their tab, and every change runs in a write transaction taken before the read, so none is lost). A verdict
  is only applied while the tab's saved `Url` is still the address that was checked (read inside that transaction),
  and never for an address with URL variables (`{username}`, `{domain}`...), which opens somewhere else for each person.
  The portal reads it with `var hints = await TabFrameHints.LoadAsync(settings, ct)` once per page and
  `hints.IsBlocked(tab, portal)` per tab (`portal` = the request's scheme and host), which is false as soon as the
  tab's `Url` changes or the portal is opened on another origin (an http:// app is only blocked under an https://
  portal, and an app may allow one of HomePort's addresses but not another). `Home.razor` sets
  `data-frame-hint="blocked"` on that tab's pane and leaves its iframe without a `src`, so `portal.js` shows the
  failure panel straight away instead of loading the app. A hint stays until the next
  check, so for Co-Admins and up the pane also carries `data-frame-recheck="true"` and `portal.js` runs the check again
  (`POST /api/tabs/frame-check` with the tab id, so it counts against their limit and is audited) the first time the
  pane is opened on a page; when the app now allows HomePort the hint is gone for everyone and the app loads.
- Nobody has to press Check: after the tab editor saves an iframe tab with a new or changed plain http(s) address it
  didn't check, and after an Organizr import applied from the admin page, `Tabs/TabFrameSweep.cs` runs the same check
  in the background (one tab at a time, enabled iframe tabs without URL variables and not on this computer:
  localhost, `*.localhost`, 127.0.0.0/8 and `[::1]`; against the admin page's origin),
  records each verdict like the editor does and writes one `tab.framecheck` audit entry for the run ("Frame check
  after a tab was saved: 1 tab(s), 0 can't be shown inside HomePort"). It doesn't count against the editor's limit.
- The tab editor's Advanced section also has **Security inside HomePort** for iframe tabs (see
  [Iframe security](#iframe-security)), and the address field warns when an http:// app would be blocked as mixed
  content inside an https:// HomePort.
- Gated apps add a second, live source: the built-in gate notes hosts whose full HTML answer (`200`) to a
  signed-in, allowed person's frame load (`Sec-Fetch-Dest: iframe`) leaves out HomePort's origin (`Gate/Proxy/GateFrameHints.cs`, a singleton, in memory for
  an hour, forgotten on any gate reload or a later passing load). Inject `GateFrameHints` and call
  `IsBlockedUrl(tab.Url)` (or `IsBlocked(host)`); it's false for hosts that aren't gated right now. Treat either source
  as "blocked".
- The icon picker (`Components/Admin/IconPicker.razor`) is one control: a preview tile, one search over app logos and
  icon fonts, Upload and an "Image address" field. Logo names come from `Icons/DashboardIcons/dashboard-icons.txt`
  (homarr-labs/dashboard-icons, names only; `update-dashboard-icons.py` next to it refreshes them); leaving a tab's
  name with no icon picks the logo of the same name (`DashboardIcons.Suggest`).

### Settings forms

Every admin settings page follows one pattern (styles in `wwwroot/css/admin-pages.css`):

- **Page template:** wrap the page in `<AdminPageShell>` (see [Admin page template](#admin-page-template)): title,
  one line of description and the page's main action, then the form in a column at most 720px wide.
- **Inputs are outlined and dense everywhere.** `Components/MudInputDefaults.cs` sets `Variant.Outlined` and
  `Margin.Dense` on every MudBlazor text field, numeric field, select, autocomplete and picker, so don't pass `Variant`
  or `Margin` on inputs (only to deliberately differ). Buttons are untouched.
- **Nothing scrolls sideways**, on a 320 px wide screen or with text at 200%. Long names, addresses and code break
  (`admin.css`, "Nothing makes a page wider than the screen"); a `min-width` in rem is written `min(12rem, 100%)`, and a
  `MudTable` gets `Breakpoint="Breakpoint.Sm"`, so it shows as cards below 960 px. Only a block of code to copy scrolls.
- **Labels say what, helper text says why.** The label is short; `HelperText` (shown below the field) explains it.
- **Choices that need explaining** are a `MudRadioGroup` with `Class="hp-radio-stack"`: one per row, each `MudRadio`
  holding a `.hp-radio-title` and a one-line `.hp-radio-hint` (Recovery's self-registration).
- **Units in words.** Never ask for milliseconds. A duration stored in milliseconds (Organizr's names and values) is
  edited with `<DurationField Label="Lockout" @bind-Milliseconds="_settings.LockoutMs" HelperText="..." />`: a number
  and seconds / minutes / hours, shown in the largest unit that holds the stored value exactly, so opening and saving a
  page never changes a value (`Durations`). Other units go in an end adornment: `Adornment="Adornment.End" AdornmentText="days"`.
- **One refresh control.** How often a homepage card reloads is always `<RefreshField @bind-Seconds="_refreshSeconds"
  DefaultSeconds="..." />`: the same number and seconds / minutes / hours, in whole seconds (at most a day), with
  "Default: 1 minute. 5 seconds or more; 0 loads once when the page opens." under it. A setting kept in milliseconds
  binds `Seconds="_form.RefreshMs / 1000" SecondsChanged="s => _form.RefreshMs = s * 1000"`; a value is only rewritten
  once someone edits it. The widget rows on the Homepage page use it too (`Immediate="false"`, since they save as
  soon as it changes); there, the widget's default is stored as "none", so a later default applies.
- **Fields update as you type.** Every `MudTextField` and `MudNumericField` on a page with the unsaved-changes bar,
  and in the forms and cards such a page is built from, says `Immediate="true"`, so the bar (and the leave warning)
  sees an edit before the field is left. `AdminFormsTests` walks the pages and the components they use and fails on a
  field without it.
- **One save model: the unsaved-changes bar.** No Save button at the bottom of the form; instead
  `UnsavedChangesBar` sticks to the bottom of the window, only while the form differs from what was loaded, with
  "Unsaved changes · Discard · Save". Leaving the page with changes asks first (a dialog inside the admin, the
  browser's own prompt for a reload or another site). Actions that apply at once (uploads, generating a key, test
  buttons) stay where they are and aren't part of the form. For a `ReadableWhenDamaged` section pass its `Damaged` as
  `Repair`: the bar then says the saved settings can't be read, and saves without a change. Load them, and read them again in the save,
  with `GetToRepairAsync`, so fields the page doesn't show aren't lost, and add `SettingsRepair.Audit`, which refuses
  anybody but an Admin. A stored secret stays only if `CredentialBindings.NeedsSecretsAgain` says so: give it the settings as they were
  read, not a copy, since a copy doesn't say what couldn't be read. Code that looks at a section's JSON itself parses it with
  `SettingsJson` and nothing else (`SettingsJsonTests` looks for it): .NET reads names and texts late, so half a character
  (`\ud800` alone) or a name that's there twice would only throw somewhere later. To adopt it:

  ```razor
  <UnsavedChangesBar Dirty="_saved.IsDirty(_settings)" Busy="_busy" OnSave="SaveAsync" OnDiscard="Discard" />

  @code {
      private readonly FormSnapshot _saved = new();

      private protected override async Task LoadAsync()
      {
          _settings = await ReadAsync(...);
          _saved.Take(_settings);          // after loading, and again after every successful save
      }

      private void Discard() => _settings = _saved.Restore<MySettings>();
  }
  ```

  A page that edits several objects bundles them in a small record (`SigninSettingsPage`'s `Form`) and snapshots
  that. `FormSnapshot` compares JSON, so everything the record holds counts; keep typed passwords out of it unless
  they're saved with the form (masked placeholders are fine). Pages on `AdminPage.ChangeAsync` get the snapshot
  retaken for free, since a successful change calls `LoadAsync` again. A page whose form is a few loose fields can
  snapshot them together and discard by reading the saved settings again:
  `private object Snapshot => new { _form, _token, _refreshSeconds };`, `_saved.Take(Snapshot)` at the end of
  `LoadAsync`, `OnDiscard="LoadAsync"`. A page with several forms of the same kind (user attributes: one per source)
  is dirty when any of them is, and its bar saves each one that changed. A page made of cards that each load and save
  themselves (App sign-on: Plex, Jellyfin, Seerr) has one bar too: each card says `IsDirty`, raises `DirtyChanged`
  when that flips, and has `SaveAsync`/`DiscardAsync`, which the page's bar calls for the cards that changed.
- **No other Save.** Not per card, not at the bottom. A small editor of one thing that isn't part of the page's
  settings (the gate's "Add app" form, dialogs) keeps its own "Save app" / "Add" and Cancel, as a dialog would.
- **Messages:** snackbars sit at the bottom centre for 4 seconds, one of each at a time. Success is short and names
  the thing: "Menu settings saved", "Tab deleted" (no "Saved!" and no trailing period); it shows as a neutral
  inverse-surface toast. Errors say what to do next.

### Admin page template

`Components/Admin/AdminPageShell.razor` (styles in `wwwroot/css/admin-pages.css`) is every admin page's anatomy:

```razor
<AdminPageShell Title="Pi-hole" Description="Queries and blocked domains from Pi-hole." Docs="gate.md">
    <Actions><MudButton Variant="Variant.Filled" Color="Color.Primary" OnClick="AddAsync">Add app</MudButton></Actions>
    <Help><p>Where to find the app password, what each switch does.</p></Help>
    <ChildContent>
        ... cards ...
        <UnsavedChangesBar ... />
    </ChildContent>
</AdminPageShell>
```

- **Who may see it:** `AdminGate.razor`, in the layout around every admin page, checks who's there again each time a page
  opens: going from one admin page to another keeps the connection, and with it who they were when it began. With another
  level by now it asks for a reload instead of showing the page.
- **Header** (`.hp-page-header`): the `h1` (`Title`), one line saying what the page is for (`Description`, or
  `DescriptionContent` when it needs a link), an optional "Read the guide" link to `docs/<Docs>` on GitHub, an
  optional `Icon` before the title (a provider's logo) and the page's **one** primary action on the right (`Actions`).
- **Help** is the one pattern for a page's longer story (what a setting does, where to find a key): `Help` folds it
  under the description as a native `<details>` "Learn more" (keyboard and screen readers know it; no script). Keep
  the description the short version and don't repeat it in `Help`; no grey side panels.
- **Breadcrumb** (`.hp-admin-breadcrumb`, above the title) on sub-pages only: group › parent (a link) › page, from
  the page's `[AdminNav(Parent = ...)]` or the shell's `Parent` parameter (see [UI](#ui)). Menu pages have none.
- **Widget strip.** On a homepage widget's settings page the shell puts the widget's switch, who-sees-it and refresh
  (`WidgetPlacement`) right under the title; the breadcrumb stays above it.
- **Settings cards** on a page of several kinds of settings (Portal settings, Profiles): `MudPaper Outlined` with
  `hp-settings-card`, an `h6` title (a `StatusBadge` may sit at its right in `.hp-settings-card-head`), one line of
  `.hp-settings-card-help`, then the fields flush with the title.
- **Content column** (`.hp-page-main`) at most 720px wide, so fields have the width of their values, not of the screen.
  Lists and tables pass `Wide="true"` (no cap); a form on a wide page (the gate's settings above its table) uses `.hp-form-column`.
- **One save model:** the unsaved-changes bar ([Settings forms](#settings-forms)). Tests, uploads, generating a key
  and other immediate actions are outlined buttons where they belong.
- **Buttons.** The brand gradient is for the one primary action of a page: the header's filled primary action, the
  bar's Save, a dialog's confirm button and `Class="hp-primary-action"` on the one thing to do in a step (a finished
  export's Download) (`app.css`). Any other filled primary MudBlazor button is flat `--hp-blue`
  (white on it is 5.2:1 in both themes); secondary actions are outlined or text buttons.
- **Status words** (`<StatusBadge Status="AdminStatus.Ok" Detail="200" />`): exactly four, one colour each from the
  shared status tokens and a dot, so it never rests on colour alone: **Off** (not in use, muted), **Needs setup** (on
  but something is missing, `--hp-warn`), **OK** (on and working, `--hp-ok`) and **Problem** (on and failing,
  `--hp-error`). Widgets (a widget whose latest load since HomePort started failed is a Problem), single sign-on
  providers, gated apps and the custom CA use them; a state nobody knows yet (a gated app before its first health
  check) shows a dash, not a fifth word. A state that may fix itself can have its own
  exact `Label` ("Reconnecting") and keep its colour. Single sign-on cards use the four too, with what's missing on a
  line of its own ("Needs a tenant ID and a client ID.").
  Each card is one link (its name, stretched over the card); "Link my account" or "Set up" sits above it.
- **Logos.** Pages about one app give `[AdminNav(..., Logo = "plex")]` (a dashboard-icons name) and the drawer and
  the switcher show that logo instead of the Material icon (`Icon` is still required). Widget rows and gallery tiles
  show the widget's own logo (`TabIcons.Known(widget.Icon)`), single sign-on providers theirs (`ProviderLogo`, 32px
  on the provider cards; Synology's is the square `synology-dsm` icon, since its wordmark is unreadable in a tile).
  `TabIcons.Logo(name)` / `TabIcons.Known(icon)` give the generic icon for a name the bundled list doesn't have, and
  header.js swaps one that fails to load, so the admin never shows a broken image.
- **Chips.** Selected or primary chips write their text in `--hp-info` (one step darker than primary in light, lighter
  in dark), 4.5:1 on their tint in both themes.
- **Widget gallery** (Admin > Portal > Homepage): "On your homepage" (drag to order, switch, who sees it, Settings),
  then a gallery of every widget with a search box and category chips (`WidgetCategories`: Media, Downloads, Network,
  Monitoring, Other; every download client widget is a download by its type, and a test fails for any widget left in
  Other that isn't one of the general ones) over 96px tiles, four to a row on wide screens and two on phones. A tile is the logo, the name,
  one line of description and Add; once added it shows its status and Settings instead. Custom HTML is one tile and
  one row ("2 blocks shown", Settings), however many of its eight blocks are on; Add switches its first free block on,
  and dragging the row moves its blocks together.
- **Widget rows line up.** On wide screens (1100px and up) a row is a grid: handle, logo, name and status, who sees it,
  refresh, the switch, and a Settings slot that's kept even for a widget without settings (Welcome), so every row's
  controls sit in the same columns. Narrower, the cells wrap.
- **Links in text are underlined**, always, not only on hover (`admin-pages.css`): the brand blue against grey text
  is under 3:1, so colour can't be the only difference (WCAG 1.4.1). Buttons rendered as links keep their look.
- **Alerts** (`MudAlert`, text and outlined) write their text and icon half in their status colour and half in the text
  colour (`color-mix`), at least 5:1 on their tint in both themes; MudBlazor's own colours are 2.7:1 to 3.6:1. This
  uses MudBlazor's palette variables, which follow light/dark in dialogs too. Text alerts are tinted with the status
  tokens' `-bg` (MudBlazor's dark tint is a neutral grey) and links in any alert are `--hp-info` (6:1 or more in light,
  7:1 or more in dark). The status tokens follow the admin's choice into dialogs through `app.css`'s
  `:root:has(.hp-admin[data-theme=...])` blocks.

### Tab shell

- **Loading and failure.** Each iframe pane has `FramePaneStatus.razor` under its iframe; `portal.js` sets `data-state`
  on the pane: `pending` (the app stays hidden under `--hp-bg`, so dark mode never flashes white; `visibility: hidden` while covered, so Tab and screen readers skip it; only under `.hp-scripted`, which `js/portal-start.js` sets), `loading` after
  300ms (logo, "Opening <app>…", a 2px bar), `loaded`, or `failed` with `data-reason`. `js/portal-start.js` runs before
  the markup so an app that loads before `portal.js` still counts. The failure panel offers Open in a new window, Edit
  tab (Co-Admin and up) and, when the app isn't answering (`down`, `local`), Try again and Show the page anyway; an app
  that refuses to be shown (`blocked`) gets Try again too, which for a Co-Admin has HomePort check the app first. That check
  can be wrong, so their card also has Show the page anyway: it loads the app this once, with the "Not loading?" bar, and
  keeps the mark. An `insecure` one gets neither, since that can't change. A
  browser can't see into another site's frame (an app refusing to be framed, and Chromium's own error page for an app
  that is down, fire `load` like any other), so the detectable reasons are: `down` (the server says the app isn't
  answering, below), `insecure` (http:// app in an https:// portal, except loopback hosts browsers trust:
  `localhost`, `*.localhost`, 127.0.0.0/8 and `[::1]`), `blocked` (a same-origin
  frame left at `about:blank`, or the server hint below), and `local`: an app on the viewer's own computer (a loopback
  host, see below) that the server can't check, where Chromium would otherwise paint its white error page into the
  frame. Its card asks "Is <app> running on this computer?" in the portal's colours, with Open in a new window, Try
  again and Show the page anyway; showing it is remembered for that tab in `sessionStorage`
  (`homeport.local.<tab id>`), so an app that does run there loads straight away for the rest of the session. Elements in the panel carry `data-hp-reason` with the
  space-separated reasons they belong to; `portal.js` hides the rest. For the rest, the header shows Reload and Open in a new
  window while an iframe tab is open (`HeaderModel.ShowTabActions`/`FrameUrl`, `hp:tabshown` carries `url`). The
  iframe has the page colour behind it and the portal's `color-scheme` (light or dark, from the theme), so a page that
  offers both, the browser's error page among them, matches the portal.
- **Is the app answering?** Iframe panes carry `data-tab-id`. After the first `load` of another site's page (the app
  stays covered while it asks, for 1.5 seconds at most) and when a tab has no `load` in 8 seconds, `portal.js` asks
  `GET /api/tabs/{id}/reachable` (`Tabs/TabReachability.cs`) and shows the `down` card on `{"state": "down"}`. A slow
  app isn't covered by a card: after the timeout any other answer (or none within 1.5 seconds) shows the page as far
  as it got with the "Not loading?" bar below, which goes away once its `load` has arrived and the server has said
  `up` (a late `load` alone may be Chromium's error page, so for an `unknown` app the bar stays). On
  `{"state": "unknown"}` (an address the server won't contact, below) the app shows as usual and, if nobody has clicked
  into it 8 seconds after it started loading (focus moving into its frame counts), a bar at the bottom of the pane says
  "Not loading? Open <app> in a new window · Try again" with a dismiss button (`.hp-pane-hint` in
  `FramePaneStatus.razor`, `data-hint="unknown"` on the pane): Chromium's own error page for an app on this computer
  that refuses the connection fires `load` like any page, and the server can't ask. Any other
  answer, an error or a 429 changes nothing. Try again and the header's reload add `?fresh=1` (ignored for guests).
  The server only ever checks the tab's stored address, and only an absolute http(s) one without URL variables:
  `{domain}` is the request's Host and the others are the caller's own values, so a tab using any of them, or a
  relative or protocol-relative address, is never contacted and reads as unknown. Only for an enabled
  iframe tab the caller can see (404 otherwise, guests included for guest tabs). One HEAD, then a GET when HEAD gets
  405/501 or a hang-up, or when a proxy answers 502/503/504; 3 seconds in all; the frame check's handler (no cookies or
  proxy, no redirects followed, never loopback, link-local, multicast or cloud metadata addresses). Any answer is up
  except 502, 503 and 504 after the GET; a refusal or unknown name is down; no answer within the 3 seconds is unknown,
  not down (a busy app may still be on its way); an address it won't contact is
  unknown, and a certificate it doesn't trust still answered, so that's up. A tab whose host is on the built-in gate
  uses the gate's own health check (`GateHealth`, once a minute; unknown before its first check and when that check
  timed out) and contacts nothing. A pane showing the `down` card that then gets its `load` asks again with
  `?fresh=1` (and, while the answer is still `down` or missing, 6 and then 31 seconds later, once the kept answers
  have run out). On the first question an `up` shows the page that arrived, and `unknown` shows it with the "Not
  loading?" bar; an app that only answers on a later question came back after that page arrived (which may have been
  Chromium's error page), so the pane loads it again. A page from HomePort's own origin is shown at once. Answers are kept 30 seconds per tab,
  shared by everyone, and a tab is probed at most once every 5 seconds whoever asks (`fresh` included). Each caller (a
  user by id, a guest by address, IPv6 by its /64) may start 20 checks a minute; the counts start afresh each minute
  and hold at most 4096 callers (newcomers past that get 429 until the next minute). The answer is only
  `{"state": "up"|"down"|"unknown"}`, never a status code, body or timing, and nothing is audited.
- **Up/down dots.** A tab with "Show whether it's up or down" on (`Tab.Ping`) whose app the gate checks, proxied or
  forward-auth, has a dot on its icon in the sidebar, the launcher and the front door's start page (`MenuTab.Health`,
  `TabLink.razor`). It repeats what `GateHealth`'s last round saw (unknown before the first one, and after a timeout), so
  a tab the gate doesn't check has no dot and nothing is contacted for it. The tab's address must be the app's, with
  HomePort's own scheme and port (another port is another service, `PortalMenu.HealthRouteFor`), and the gate must let the
  person in there (`GateRules.LetsIn`). An app in maintenance is `off`, and one turned off on Admin > Gate while
  the gate is on is `disabled` (`GateConfig.DisabledRoutes`), for the people it would let in, on every tab, with or
  without the setting: greyed and marked "Off", and without the setting `portal.js` takes that away once it's over
  (`data-hp-health-off-only`). *Admin > Tabs* switches the dots of all the tabs the gate checks at once (`TabDots`, one
  `tab.dots` audit entry). `Tab.PingUrl` is only kept for the
  Organizr-compatible routes and the API. Each state has its own shape (a full dot is up, a ring is down, a dash isn't known yet, two bars are
  off), and its words follow the name for screen readers.
  `portal.js` asks `GET /api/tabs/health` (`{"<tab id>": "up"|"down"|"off"|"disabled"|"unknown"}`, the caller's own tabs only) once a
  minute while the page is visible; that request never renews the session cookie or counts as "Last active" (`SessionCookie.IsUnattended`). No answer turns the dots to unknown.
- **Apps without a tab.** `StartPageApps` adds the gated apps with "Show on the start page" on (`GatedApp.ShowOnStartPage`)
  to `PortalMenu` as new-window entries, after the front door's filter, so the start page, the menu, Ctrl K and the HomePort
  bar all show them. Their `Tab` isn't in the database: its id is the app's, negative.
- **Server hint.** The tab editor's frame check remembers saved tabs that refuse framing (`Tabs/TabFrameHints.cs`,
  above); `Home.razor` renders `data-frame-hint="blocked"` on that tab's `section.hp-pane` and no iframe `src`, and
  `portal.js` shows the failure panel straight away instead of loading the app ("<app> can't be shown inside
  HomePort. It doesn't allow being shown inside another site, so it only opens in its own window."; for Co-Admins
  the app is checked again when the pane opens, see the tab editor notes above). Clicking such a tab in the menu (or a
  quick switcher row) also opens the app in a new window, since a known refusal (`blocked`, or `insecure`) means
  that's the only way to see it; only from that click, never on start-up, a `#name` deep link or a preload, so no
  popup appears that the person didn't ask for. The
  panel's Edit tab link is `/admin/tabs?edit=<tab id>` (`FramePaneStatus.EditHref`), which opens that tab's editor.
- **Quick switcher.** Ctrl+K / Cmd+K or the header's Search pill (wide screens; a 40px round search button, labelled
  "Search", at 900px and below) opens `Components/Portal/QuickSwitcher.razor` (`js/palette.js`); at 700px and below it
  fills the screen, the search box at the top with Cancel beside it (in place of the round close button), results
  below. It lists every tab the caller can see and, for
  Co-Admin and up, the admin pages from `AdminNav` (`QuickSwitcherEntries.For`). Once two letters are typed, Co-Admins
  and up also find people (`Components/Portal/PeopleSearch.cs`, asked by palette.js after a 200 ms pause, only from
  HomePort's own database); a hit is `/admin/users?person=<id>`, which opens them over the Users
  list. They find settings too (`Components/Portal/SettingsSearch.cs`): palette.js gets the names once, when somebody
  first types, by their level and the portal's mode, and looks through them itself; never a value, or whether one is set. A
  result is `/admin/email#find=<label>&in=<card>`: `js/setting-jump.js` waits for it, up to five seconds from when the page is
  live (`data-hp-live`), scrolls its card below the header, outlines it for two seconds and puts the focus on the card's
  heading. A setting that isn't there at first (`&how=press&by=Add app`) says so in its row (Gate › in “Add app”) and leads to
  that button, panel or setting, with a line at the bottom on what to open. Only names that are on the page get into that line.
  Order: pages that start with it, people whose name does, pages that only contain it, other people, settings, loose matches.
  Settings go by exact name, then card headings, then other names and words, HomePort's own pages before the widgets' and
  plugins'; eight of them, and a row that shows the rest. Nothing is added above a row that was chosen or has the mouse on it. No single-key shortcut such as `/`
  (WCAG 2.1.4). Rows are links; tab rows carry `data-hp-tab`, so Enter opens them the way the sidebar does. Tab moves
  between the search box and whichever close button shows (`data-hp-palette-close`); keys are ignored while an IME is composing.
  Closing puts focus back on what opened it, or on the Apps button or account menu when it was opened from inside
  those; after a tab is picked, on the open tab's link or a header button if the opener is gone. The admin pages
  have it too (same pill, same keys, same list): `App.razor` renders it, with `js/palette.js`, after the live admin
  page (`Components/Layout/AdminSwitcher.cs`), so the list never rides along in the state carried to the live
  connection and the circuit never re-renders it under the script; `data-hp-theme-root` lets header.js keep its
  `data-theme` current. There, tab rows load the portal (`data-enhance-nav="false"`) and admin page rows
  (`QuickSwitcherEntry.AdminPage`) stay in the live admin, so the unsaved-changes bar still asks first.
- **Remembered categories.** The sidebar's open and closed categories are kept in `localStorage` under
  `homeport.menu.<hash>` (`data-hp-store` on `#hp-sidebar`: the first 16 hex digits of SHA-256 of
  `homeport-menu:<user id>`, `guest` for guests), by category name. Only what people click counts, so the admin's
  "expanded by default" still applies to the other categories. Switching tabs opens the new tab's category, but on page
  load a category the user closed stays closed even when it holds the open tab. On wide screens the menu button hides the sidebar,
  remembered as `homeport.sidebar.<hash>` = `hidden`; `js/portal-start.js` (given the hash as `data-hp-store`) applies it
  before the first paint. On phones the sidebar slides over the content instead.
- **Icons.** App icons are drawn bare by default; the `portal` section's `iconBackgrounds` (`none` or `subtle`, on
  *Admin > Portal > Portal settings*) puts them on a theme-aware tile (`data-icon-tiles="subtle"` on `.hp-portal`, tokens
  `--hp-icon-tile*`). Font glyphs and letters use the text colour, so they read in both themes either way.
- **Scrollbars.** The sidebar, launcher and quick switcher share thin overlay-style scrollbars (`app.css`): 8px with a
  kept gutter (`scrollbar-gutter: stable`, no shift when scrolling starts), a rounded thumb in the text colour at low
  opacity, no track or arrows; `scrollbar-width`/`scrollbar-color` for Firefox only.
- **Same-window tabs.** `Tab.SameWindow` only counts for new-window tabs (`MenuTab.SameWindow`):
  `TabLink` renders a plain link (no `target`, no new-window arrow) and the quick switcher
  opens it in place. The tab editor's first question, "How should people open it?", is `Components/Admin/TabOpensChoice.razor` (cards
  with native radio buttons; its `MoreChoices` slot is where other features add answers such as Docked), which also says
  whether the address's host is a gated app with the HomePort bar on, and in which style (`GateConfig.Routes`,
  `GateRoute.InjectBar`, `GateRoute.BarStyle`).
- **The Local account** (`Auth/LocalAccount.cs`, `Auth/LocalSignIn.cs`, `User.IsLocalAccount`): the emergency Admin for
  when people sign in with SHIP. `PasswordSignIn.CheckPasswordAsync` treats it as an unknown name; only `LocalSignIn`
  signs it in, with limits of its own. Anything new that disables, demotes, links or matches accounts must leave it
  alone.
- **Users and groups from SHIP** (`Auth/ShipDirectory`): `ShipFeed` reads a snapshot or the changes, `ShipSnapshotBuilder`
  refuses anything incomplete, and `ShipSync` keeps the copy (`ShipCopy`) up to date every minute. A read only counts for
  the address it was read from: `ShipFeedTarget.IsStillAsync` is asked inside the write. `ShipPlanner` works out
  what that means without a database. Only `ShipFollower` makes the accounts match, with its limits on losses, and only
  `ShipSwitch` turns it on and off or approves what waits. What it must remember about an account is in `ShipAccount`;
  a `BlockedReason` there means that SHIP disabled it, so disabling by hand clears it. A group missing from an answer freezes its level (`ShipLevelState.Frozen`), it
  never takes the level away. `ShipMode` holds what's different for accounts while HomePort follows SHIP, and the words
  every refusal uses; pages show `Components/Admin/InShip.razor` where something is done in SHIP. `ShipAccountSignIn`
  finds the account at sign-in, by id only. `ShipTies` answers whose account it is and whether they can get in: ask it
  instead of working that out again. Whether a token is from SHIP is `ShipMode.IsShipAsync`, by the saved issuer and never
  by the provider's id. Anything new that adds accounts, changes a name, level or password, or starts
  a session must ask `ShipMode` first. `tests/HomePort.Tests/Oidc/FakeShipFeed.cs` is a made-up SHIP for tests.
- **Links to apps** (tabs, app cards, the SHIP widget, the password portal's links) use `rel="noopener"` without
  `noreferrer`, so the app sees HomePort's origin (only that, by `Referrer-Policy`) and can tell the click came from it.
  Links to outside content (bookmarks, announcement text, RSS entries) keep `noreferrer`.
  Organizr-compatible rows (`CompatRows.Tab`) never show `SameWindow`.
- **HomePort bar (docs/gate.md).** `Gate/Proxy/BarInjection.cs` holds the gate's request and
  response transforms (registered last in `GateTransforms.Apply`, because writing the body sends the headers; any
  transform that changes headers must run before it), `ScriptAllowed` (can the page run the script) and
  `ConnectAllowed` (can it fetch the app list; if not, the tag gets `data-homeport-launcher="off"`). The style is
  `GatedApp.InjectBar` (on/off, kept from the first version) plus `GatedApp.BarStyle` (`Pill` 0, `TopBar` 1) and
  `GatedApp.BarOverlapsPage` (false: the top bar makes room for itself); the gate editor shows them as one choice,
  `GateAppForm.Bar` (`Components/Admin/GateBarOption.razor`), the tab editor as `AppAddressRequest.Bar` and
  `BarMakesRoom` (`Components/Admin/TabAppAddress.razor`). `Gate/Proxy/BarScript.cs` serves `/.homeport/bar.js` from
  `UseGate`; the script itself is `Gate/Proxy/bar.js`, embedded as the `GateBar.js` resource, with
  `__HOMEPORT_BAR_CONFIG__` replaced by JSON (`portal`, `app`, `name`, `style`, `pushDown`, `apps`, `account`, `theme`),
  and the tag's `?v=` (`BarScript.Version`) changes with all of it. The launcher's tiles, HomePort's theme choice, the
  profile picture and the settings link (Co-Admins and up) come from `Gate/Proxy/BarApps.cs` (`GET /api/bar/apps?host=`,
  on every page), built from `PortalMenu.LauncherGroups` so the rules are the portal's, with CORS only for the exact
  origins of bar-enabled gated apps; `POST /api/bar/theme` (same origins) sets HomePort's `homeport_theme` cookie. Its
  addresses come from the stored tab (`BarApps.StoredAddress`), never from `MenuTab.Url`, which has the caller's URL
  variables filled in; a tab with variables links to `/tab/<name>`. A font-icon tab comes as its outline
  (`Icons/IconGlyphPaths.cs`, read from `Icons/Fonts/glyphs/*.txt.gz`, which `Icons/Fonts/export-glyph-paths.py` makes
  from the bundled fonts; run it after `update-icon-fonts.py`), so the bar never loads a font. Keep bar.js to DOM calls
  and CSSOM (no `innerHTML`, no inline `style` attributes on its own markup) so strict CSP and Trusted Types pages run
  it, and to its two `fetch`es with `credentials: 'include'` and no headers of their own (simple requests, no
  preflight); it never touches `document.cookie`, and only the theme goes into the app's `localStorage`. Tests check
  that. With the top bar making room, bar.js sets `!important` inline styles on the page's own elements (a margin and
  height on `<html>`, `top` on fixed and sticky elements held from the top, the height of shells as high as the window)
  and gives each its old value back when the bar folds.
- **App addresses (docs/gate.md "HomePort bar and app addresses").** Saving a tab that opens in a window of its own
  ("this window" always, a new window when `AppAddressRequest.OwnAddress`) runs
  `Gate/Proxy/AppAddresses.SyncAsync` inside the Tabs page's transaction (`TabsPage.SaveTabAsync`): it makes, updates or
  removes the tab's own gated app (`GatedApp.TabId` marks it; nothing else is ever touched), and `PlanAsync` is the same
  decision without saving, for the editor (`Components/Admin/TabAppAddress.razor`). The compat tab routes use
  `SyncFromApiAsync` and `RemoveForDeletedTabAsync`, so the same Admin rule holds there. Subdomain or path comes from the
  last `WildcardProbe` result (`gate.wildcard`, probe answered by `WildcardProbes` at `/.homeport/probe/{nonce}`, also
  on gated hosts, by `UseGate`); a subdomain the app doesn't have yet is asked for itself first
  (`WildcardProbe.TestHostAsync`), since a name with a reverse proxy rule of its own never reaches HomePort;
  slugs and HomePort's reserved first segments (a fixed list, every endpoint's first literal segment, wwwroot's top
  level) are `AppSlugs`. Path-mode apps (`GatedApp.PathPrefix`, host = HomePort's) are matched by `GateConfig.MatchPath`
  in `UseGate` on any host that isn't a gated app's, only once `SameOriginConfirmed` and only off reserved paths
  (`GateConfig.IsUsablePrefix`); `GateRoute.AppPath` is the path without the prefix, for path rules, the bar script and
  the gate's own paths. `GatePathPrefix` rewrites `Location` and `Set-Cookie` paths (adds the prefix where there's no `Path`, drops `__Host-`
  cookies); bodies are never rewritten, and
  `AppAddressTest` checks the app instead, right after the save. The service worker handles only HomePort's own
  paths, an allow-list of its first segments (`PwaEndpoints.OwnSegments`: `AppSlugs.Reserved` without `apps`; `OWN` in
  the worker) and the root page, so it never answers an app's page loads (it would also take `Sec-Fetch-Dest:
  document`, and with it the bar, away from them). It holds no list of apps, so an active worker from before an app
  was added can't answer for it either.

### Docked apps

HomePort is a Dock host: wire version 1, document revision 1.2.1 of [the Dock protocol](https://github.com/joshlove007/OwnWaters-Dock/blob/main/protocol.md), and part of 1.3.0 (see [docking.md](docking.md); the spec;
the admin guide is [docking.md](docking.md)). Everything is in `Dock/`, plus `Components/Admin/DockSection.razor` (the
tab editor's part) and `DockReturnPage.razor` (`/admin/dock/return`). In the tab editor, `DockSection` (`Detect`) looks
for a manifest once the address has settled for 600 ms (an Admin only; each look counts against the frame check's
rate), and when it finds one `TabDialog` adds **Docked** to `TabOpensChoice`'s cards; picking it shows the section's
summary and pairing under the cards. A docked tab keeps that answer (the other cards are disabled) until it's undocked.

- **Data.** The settings section `tabs.dock` (`DockApps`, a few apps, so no table): per tab id, the app's origin, the
  granted capabilities, browser features and extra sandbox tokens (space-separated), the manifest snapshot, who paired
  it and when, whether by hand, whether weaker isolation was accepted, and the last framing check. Every change drops
  entries whose tab is gone, and deleting a tab (editor or compat route) drops its entry. A docked tab stays an
  ordinary `Tab` (type Iframe, `Url` = origin + `embed.url`); the runtime ignores the entry when the tab's address no
  longer has its origin.
- **Rules.** `DockRules` has the protocol's path (§9), token and text (§6) checks; `DockManifest` parses strictly
  (`AllowDuplicateProperties = false`, no comments or trailing commas) and checks the schema and §9 against the origin;
  `DockGrants` is what HomePort implements and may grant (capabilities, the permission allowlist, `allow-downloads` and
  `allow-modals`).
- **Fetches** (`DockFetch`, only when an Admin acts, through `FrameCheckGate`'s 6 a minute and audited as
  `tab.dock.*` with host and port only): `FrameCheck.CreateHandler` (no cookies, credentials or proxy, never loopback,
  link-local, multicast or metadata addresses, on the dialled address), 5 seconds, https only (http only when HomePort
  is on http and the app's address is private). The manifest: one GET, no redirects, 64 KiB, `application/json` in
  UTF-8. The icon: the manifest's PNG, at most 256 KiB, stored through `IconFiles`. The framing check: one GET of the
  embed URL with `Sec-Fetch-Dest: iframe` (as a browser asks for a frame; §10.4 has apps answer the same either way,
  and apps before 1.0.1 may not), headers only, redirects only on the app's exact origin (at most 3); only the final
  response is judged, and it passes only on an explicit CSP `frame-ancestors` that allows HomePort's origin (`*` or a
  bare scheme passes with a warning). For an enabled host on HomePort's own gate, `DockFetch` instead goes straight
  to the gate app's configured backend (its scheme, address and certificate setting), preserving the public `Host` and
  `X-Forwarded-*` headers, without cookies, credentials or identity. Redirects are still checked against the public
  origin and each hop is sent through the backend again. `DockGateProof` checks `/.homeport/dock-proof/{nonce}` on the
  exact public https origin before pairing and on re-checks; only that enabled gate host may answer, with a separate
  host-bound HMAC. A different HTTP answer requires a new pairing, while a timeout or network failure pauses docking.
  `GateDockCors` answers exact status/badge preflights from the pairing snapshot, before gate access; actual GETs still
  follow the gate's access rule. Gate-generated `401`/`403` responses carry CORS only for the paired origin and path.
  `GateDockSignin` answers a gated iframe without the app's cookie on HomePort's own origin: someone signed in goes on
  through the host-only cookie handshake, a guest gets a credential-free page. Its script listens
  on `BroadcastChannel`/storage and reloads the app when the top-level sign-in returns to the docked tab.
- **Pairing** (`DockPairing`, `DockConnect`). `state` is 32 random bytes, kept in memory as a SHA-256 hash for 10
  minutes with the admin, their session, HomePort's origin, the manifest and a copy of the tab being edited. The
  approval page opens at the top level. `/admin/dock/return` only shows what came back (`Referrer-Policy: no-referrer`,
  `no-store`); **Finish** takes the state (same admin and session, still an Admin, once), grants the intersection of
  what was asked and returned, runs the framing check and only then saves the tab and its `DockApp` in one transaction.
  `host_origin` is `HomePort__PublicUrl` when set; the editor refuses to pair from another address. Never HomePort's
  own origin; a host the gate serves needs the manifest's explicit `embed.hostGate: "allowed"` and the admin's
  gated acknowledgement. Cookie scope (`DockSites.ReachingCookiesAsync`): anything on
  `HomePort__CookieDomain` that covers the app's host is listed, and a HomePort sign-in among it needs the admin's
  "weaker isolation" acceptance. Same site is what browsers make of it, by the public suffix
  list in `src/HomePort.Web/Hosting/PublicSuffixes` (its README says how to update it). The question before docking and
  the hint on a docked tab go by the spec's stricter rule (`DockSites.ForDocking`: both https, a domain of somebody's own, a list
  of at most 365 days); nothing else depends on the list's age. Gated docking and a cookie domain from
  before HomePort had the list go on.
  The pairing URL also carries the ticked browser features (`permissions`, 1.1). One app per origin
  (`DockApps.ConflictAsync`, checked when the editor looks, at Start, and again inside Finish's transaction): another
  tab docking that origin, or this tab docking another manifest `id` or base there, refuses. **Change what it may do**
  (and **Approve again** after Check for updates) re-runs pairing for the docked tab with its current grants ticked
  (re-approval in place, §10.9); the old grants stay until Finish saves the new ones. A manifest whose `id` changed is
  never taken as an update.
- **The pane** (`Home.razor`, `DockedTab`, only while `DockApps.Applies`): `sandbox` is the base set
  (`allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox`) plus only the approved
  `allow-downloads`/`allow-modals`, never top navigation; `allow` is the approved features then `'none'` for every
  restricted one; `referrerpolicy="no-referrer"`; `name="dock-v1"`. The section carries `data-dock-origin`,
  `data-dock-grants`, `data-dock-search` (`max`, `timeout` capped at 20 and 1,500) and `data-dock-sections` (manifest
  sections without `requires`). `/tab/<name>?at=<path>` starts the pane at that page when the path passes §9 (and
  survives the sign-in redirect).
- **`js/dock-host.js`** (loaded before the markup, so an early hello isn't missed) is the protocol: a message counts
  only from that pane's `iframe.contentWindow` and exactly its origin, as a plain object under 16 KiB with an integer
  `dock` and a `dock:` type, granted after the handshake, with every field checked (text rules, §9 paths, limits;
  a wrong type drops the message) and the §6 rates (token buckets per pane). It answers each hello (5 a document) with
  the intersection of the hello's capabilities and the pane's grants, and for a docked tab `host.tab`, its own path
  (`/tab/<encoded name>`, never a full URL), with `host.tabPath` (`…?at={path}`) for one of the app's pages, so the app
  can send a direct visit back to it (left out when over 256 characters or not allowed by §9.1). It sends `dock:theme` on `hp:themechange` (the
  mode, and `--hp-blue` as `accent` when it's a plain colour), and
  posts only to the pane's origin. It raises `hp:dock` events (`ready`, `location`, `sections`, `badge`, `results`,
  `shortcut`, `reset` on a new document, `nohello` 4 s after a load without one) and offers `window.HomePortDock`
  (`navigate`, which falls back to loading the page without the grant; `search`, one request per app origin and one
  in flight, dropped after `min(timeoutMs, 1500)`; `cancelSearch`; `cleanPath`). Its rules are tested in Node by
  `tests/HomePort.Tests/Dock/dock-host.test.mjs` (`DockHostScriptTests`, skipped without Node; `HOMEPORT_NODE` names it).
- **`portal.js`**: the hash is `#<encoded tab>/<path>` (a whole hash that is a tab's name wins); a docked pane skips
  the reachability question, stays covered until its first `location` (1.5 s at most), keeps the address in step with
  `replaceState` only, pushes the tab's last page when switching to it, and sets the title and the header's Open in a
  new window from the page. `nohello` shows the hint bar (`data-hint="dock"`, "<app> didn't connect", with "Trying again…" while
  `dock-host.js` does: `data-dock-trying`), which for a
  docked pane sits under the frame, never over it, since an app may refuse clicks on anything covered. After a hello,
  the "Not loading?" bar never comes back for that load, and a late "down" from the server is ignored: apart from the
  loading cover, nothing of HomePort's goes over a frame that has said hello (§12.1).
- **Outside the tab** (§9.1). Every link that opens a docked app outside its frame adds `dock_standalone=1`
  (`DockRules.Standalone`, `HomePortDock.standalone`), so an app that sends direct visits back to its tab leaves that one
  alone: the header's and the pane's Open in a new window, the same in Admin > Tabs and the tab editor, the sign-in
  link for account status, and the gate's "can't keep you signed in" page. Links an admin typed in or that point at an app some other way go through `DockApps.Outside`,
  which adds it when the address is on a docked app's origin (and under its base path, when its manifest was found under
  one, so another app on that host is left alone): new-window tabs (in the HomePort bar's launcher
  too), bookmarks, the SHIP and Monitorr cards, "Opens at" in the
  tab editor, a logbook entry's "In the app", and the sign-in, password and account links, in emails too. A new link
  needs it too. The other homepage cards link to apps that don't speak Dock and don't use it, and neither do links written
  inside an announcement or custom HTML: those are the author's text. The frame never gets it, nor does the pairing page.
- **Trying again.** After `nohello` (or no load at all within 60 s) `dock-host.js` loads the frame
  again after 5, 10, 20 and 40 s, only while the page is visible, and at once when the window gets the focus or the
  network back. After the last try the network, and for a card the focus too, still brings one quiet try. A docked tab that has said hello or been clicked
  into is never loaded again by itself; a card's frame is hidden without a hello, so it always may be. The browser can't
  say why there was no hello, so neither does the text, and it changes only twice, so screen readers hear it once.
  A try waits while somebody types in HomePort, and an app that then puts the cursor in its own field gives it back;
  a card that isn't shown yet never keeps it.
- **Reported paths are public** (§9). They go into the address bar, the browser's history, the window title and links
  people copy, so the app strips secrets before it reports one; HomePort stores and logs none of them.
- **Surfaces** (§8.3; `DockSurfaces`, `Components/Portal/DockSurfaceFrame.razor`). `DockGrants.Surfaces` lists the
  ones HomePort has a place for; pairing asks for the ticked ones (`surfaces=`), grants what comes back, and runs the
  framing check on each one's page, leaving out any that fail (`DockApp.Surfaces`). `DockSurfaces.FindAsync` finds
  the surface for a caller's group: an enabled tab they can see, docked with the `surfaces` capability and that surface
  granted. Account › Security shows `account.security` instead of "Managed by your directory", Account › Profile shows
  `account.profile` for directory accounts (in place of the details form when nothing in it is editable), and the
  user editor shows `admin.user` with `data-dock-subject` (the `objectGUID`, only with `DirectoryType` Active
  Directory, `DockSurfaces.SubjectAsync`). The frame has the tab's attributes and grants `theme` and `surfaces` only;
  `dock-host.js` (also loaded by `AdminLayout`) handles it like a pane with its own handshake, sends `dock:context`
  after each welcome and when `data-dock-subject` changes, applies `dock:resize` (height only, clamped from `minHeight`
  to 4,000 px, 10 a second), turns `dock:open` into `/tab/<name>?at=<path>` (2 a second per app), and sets the box's
  `data-state` (`ready`, or `nohello` after 4 s, which shows what's going on, Try again and the link to the tab). Pages with a surface send COOP
  `same-origin-allow-popups`, as the portal does. Nothing waits for the
  card: `Meanwhile` stands in its place until the app reports a height worth reading (`data-drawn`), and the account pages
  keep the room their cards took last time in this browser (`localStorage`, two heights and nothing else). On
  **Admin › Users** and **Groups**, `ShipCardWindow` loads one frame in advance without a subject; each person or group
  gets a frame of its own, as nothing in Dock says who a card is showing. If that frame got no answer, opening somebody
  starts the tries over at once.
  `DockSurfaces.Subject` validates the manifest-declared `container`, `project` and `hostname` kinds; `admin.user`
  always takes `user` and `admin.group` always takes `group`, and no other surface takes those (`DockSurface.OwnSubject`). The frame carries the kind separately and `dock-host.js` rechecks it before `dock:context`.
  New subject kinds on a known surface need pairing again. The Rigging wiring UI itself is not implemented.
- **Browser badges** (§8.5; `DockedTab.BadgesUrl`, `js/dock-ui.js`). The browser reads at most once a minute while
  a visible menu entry exists and no frame has welcomed; it never reads from the host server. The portal widens
  `connect-src` to those exact, same-site https origins. Only the first valid badge is shown; non-200, refused CORS and
  network failures clear the fetched marker. A loaded frame's live badge takes precedence.
- **Status reads** (§8.4; `DockStatus`, `js/dock-status.js`). The `status` capability is offered and granted only when
  the app and HomePort are both on https (`DockStatus.Possible`), since the app requires `Sec-Fetch-Site`.
  `DockStatus.FindAsync` finds the endpoint for a caller's group (an https app docked in a tab they see, granted
  `status`, declaring `status.path`), and where its sign-in is (the `signin` link, else `embed.url`). Admin › Users adds
  a column of `[data-hp-dock-status-id]` cells (the `objectGUID`, Active Directory only) and a
  `[data-hp-dock-status-source]`; Account › Security adds a source with `data-self` when the app's card isn't there.
  Admin pages change in place and keep the first page's policy, so every admin page's response widens `connect-src` to
  the app's exact origin (`AdminLayout`, plan and logbook pages excepted), and so does Account › Security; a document loaded before
  the app was paired reloads once on the CSP violation to get its own. Arriving in place at a plan or logbook page also
  loads it again (`dock-status.js`), so it gets its stricter policy, and leaving the user list drops what was read.
  `dock-status.js` (loaded on admin pages and the Security page) fetches `?ids=` (100 a request, `credentials:
  'include'`, `Dock-Request: 1`) or `?ids=self`, drops any object with a wrong type (an app that answers
  `mfaAvailable: false`, contract C12, gets one warning with a link to SHIP's Authenticator app settings in place of every "No MFA"), draws chips and filters with
  `textContent`, shows `self` only when its id is the person's, and shows the sign-in prompt on 401, reading again on
  focus, and after a card's `dock:changed` the one it names (`dock-host.js` passes it on as `changed`). Nothing it reads reaches the server (the Users page is server-interactive, but the cells are plain DOM the
  circuit never reads). Tested in Node by `dock-status.test.mjs`.
- **Section icons** (`DockIcons`, protocol 1.3 §8.2, §11.2, H19): a section's `icon` in the manifest is copied by the
  server when an admin docks the app, uses a new manifest, or checks for updates with the same one, and only when
  `sections` is granted. SVG or PNG by media type, at most 256 KiB, no redirects, 5 s for all of them; an SVG with a
  script, an event handler, `foreignObject`, a DTD or a link to anything outside itself is refused. Copies are
  `images/tabs/dock-<hash>.svg|png`, listed by section id in the tab's `tabs.dock` entry, and reach the page as
  `data-dock-icons` unless the `portal` section's `sectionIcons` is off. The script shows them with `<img>` and never
  uses an icon from a live message. An icon that's missing or refused leaves the section as it was. An SVG that should
  read in both themes can use `prefers-color-scheme`, or an admin can turn on Icon backgrounds.
- **`js/dock-ui.js`** draws, with `textContent` only: the page's title after the header title (`.hp-header-crumb`,
  without the area an app adds after ` · `,
  unless it repeats the current section or the tab), the sections in `[data-hp-dock-nav]` after the header title
  (every one that fits, the rest under More, which is marked when the open section is there; when they don't all fit
  with their icons, the icons in the bar go first, and stay in the menu; at 700px and below one menu, whose button is
  the app's name; the same sections sent again only move the mark, so the keyboard's place stays, and the last
  page's sections stay for up to 4 seconds while an app's next page hasn't sent its own), the badge on
  the tab's `a[data-hp-tab]` links and a dot on the Apps button (`password-expiry` waits while
  `PasswordExpiryBanner` shows), and the Ctrl+K rows: matching sections at once, then results after a 200 ms pause
  under "<tab> · <Kind>" (`hp:palettequery`, `hp:paletterows`, `hp:paletteclose` from `palette.js`; nothing is sent
  when the person turned it off, `UserPortalSettings.NoAppSearch`, `data-hp-app-search="off"`). `dock:shortcut` opens
  the switcher (`hp:paletteopen`), and focus goes back to the frame when it closes.

### Connect SHIP

`Connect/` is HomePort's half of C29 (`docs/suite/connect-exchange.md` in the OwnWaters repo): `connect_*` parameters in
an ordinary Dock pairing, and one call from server to server for the sign-in registration.

- `ShipConnect` has the steps: `LookAsync` (contacts nobody), `StartAsync` (confirm, ask SHIP, work out what's missing),
  `Accept` (the return) and `Run` (exchange, save, dock, read people, in the background). `ShipConnectAttempts` keeps
  attempts in memory, each for one admin and session; there's no table for them, and a restart ends them.
- `UseShipConnect` takes SHIP's return directly after `UseAuthentication`, before anything can copy the address with the
  code into a `returnUrl`. It redirects to `/admin/connect/ship?attempt=<id>`.
- `ShipExchange` sends the code. `ExchangeResult` says what the contract allows next: only `NotReached` and `Busy` may
  send the same code again. Don't log an answer, a request or an attempt's values; their `ToString` leaves the secrets out.
- SHIP says it has the exchange in its Dock manifest: `"ownwatersConnectVersions": [1]` (`DockManifest.Connects`). Nothing
  offers Connect SHIP before that, and the exchange is never called to find out.
- Sending the code may end the secret that works now. So `CanSaveAsync` first does the whole save with a made-up
  registration and takes it back. After that, whatever fails says so with `ShipConnectAttempt.OldSecret`.
- Group mappings that would make Admins or Co-Admins go into the provider's `heldGroups` and count for nothing until an
  Admin allows each (`Auth/Oidc/HeldMappings`). Sign-in applies that to whatever groups SHIP
  sends, asked for or not, and neither saving the provider nor removing the mapping lets one go. While one matches somebody,
  sign-in lowers nobody and makes no change to an Admin or Co-Admin (`MappedLevel`). `heldFor` is the address they were held
  for, whatever the client. At any other, the ordinary question names each with its level (`RightsQuestion.LetGo`). The save
  lets go of exactly those, and of none when a level changed meanwhile.
- `Auth/Oidc/ShipClaimValues` is the only place that says which texts SHIP's `groups` claim sends for a group of its feed.
  The feed doesn't have them yet, so it answers null and nothing can be allowed. Never compare names instead.
  The list of people uses the same matching as sign-in (`GroupMapper.Find`).
- Taking a held mapping away, or giving it another group, asks when other mappings give admin rights: they count again for
  whoever it held back (`OidcAdminRights.RaisesNobody`).
- The provider's `connectedShip` is the SHIP Connect set it up for, so a provider with another name is known as SHIP without
  the docked tab (`ShipSignIn.Find`). It counts only while the provider still points there.
- `ConnectedSecrets` audits once, which alerts, when SHIP answers `invalid_client` to a secret Connect got: at a sign-in
  (`OidcFlow.AskAsync`) or a people read (`ShipFeed`). `OidcProviderSettings.SecretConnected` says it's Connect's: the time
  the stored secret was written, so any later write of the secret makes it somebody's own. What was told is in the settings section
  `connect-refused.<provider>`, until a token comes again. A status alone (a proxy's 401) never counts.
- `tests/HomePort.Tests/Connect/FakeShip.cs` is SHIP's half for tests.

### Using HomePort counts as using SHIP

`ShipActivity` (`Auth/ShipDirectory`) is HomePort's side of the suite's contract C30. Once a minute it names the SHIP
sessions (`Session.ProviderSid`) that a person used since the last round; who may be named is read from the database just
before each call, so a session that ended or is locked is left out. All of it is in memory.
A session doesn't say which address its `sid` came from, so one from before the provider's address, tenant or client ID
changed is left out until that person signs in again.
`OidcAdminRights.ForgetTrust` writes that time (`OidcProviderSettings.ConnectionChanged`) with every change
(never before the newest session there is, in case the clock was set back; ones from a clock far ahead end, `AheadSessions`), so **save a
provider's address or client only through it**. A provider from before HomePort kept the time, or from a restored backup, gets
the time HomePort starts (`OidcConnection`). A sign-in, link, confirmation or re-check that waits for somebody carries
`OidcConnection.IdOf` from its start and only counts while that is still the same.
Its answer is handled with one `OidcSnapshot` (settings, client secret and connection read together), and whatever saves
part of it asks `OidcConnection.CheckAsync` inside its own write transaction, so a change comes before it or after it.

**Never call `ShipActivity.Note` for a request by itself.** Open pages ask for things without anybody there, and on the admin
pages a click and a timer's redraw come over the same connection. Only two things count: `js/activity.js`, which posts to
`/api/activity` after a real click or key (`isTrusted`, at most every 15 seconds), and a page load the browser says a person
started (`Sec-Fetch-User`).
Nothing done before a session left the lock screen counts, whenever it's reported, so take one off it only inside
`ShipActivity.UnlockAsync`.

### SHIP's pages while HomePort follows it

`ShipDock.FindAsync` (`Dock/ShipDock.cs`) is the one place that knows where SHIP's pages are: null while the mode is off,
else links and the `admin.user` and `admin.group` cards for the caller. The addresses come from the manifest's `manage` object
(`DockManage`, Dock protocol §11.5). For a docked SHIP that's the approved snapshot, and nothing for somebody who can't
open its tab. Otherwise `ShipManifests` gives what it knows at once and asks SHIP behind the page when that's older than
10 minutes. It keeps the last good answer when SHIP doesn't give a new one. A page SHIP doesn't offer is null, so leave its
button out.

Read a docked app's links through `DockHeldLinks.Shown`, never straight from the snapshot. A `user` or `group` link that
arrives in the same update as its card (`admin.user`, `admin.group`) waits there until the card is allowed or no longer offered;
every other link shows at once. `DockApp.HeldLinks` keeps which ones wait and `ShownLinks` which ever showed (those never wait
again). Both are worked out with every manifest HomePort takes. Whether a card is offered is `DockGrants.OfferedSurfaces`, never
the manifest's entries alone: they don't count without the `surfaces` capability.

Admin pages that aren't about SHIP's directory use `DockManageLinks.FindAsync`: one link for each docked app that has the
page, so nothing there is about SHIP alone. The user editor has "Manage in <tab>" (`user`) and Admin › Tabs has "Connect
an app to <tab>" (`apps/connect`). A manifest whose `manage` isn't an object or has more than 8 entries is refused; a bad
entry is only left out. A stored snapshot with a wrong `manage` still counts, since apps docked before 1.4 could have one.

- Mark a link to SHIP with `data-hp-ship="<id>"` and its row with `data-hp-ship-row="<id>"`. `ShipChecking` on the page
  (with `js/ship-lists.js`) then remembers the place in the list and reads SHIP again when somebody comes back (`ShipCheck`: quiet, one round at a time).
- Read SHIP because of something a person did only through `ShipRefresh.RequestAsync(person)`. It merges requests into at
  most one read every 2 seconds, and a request made during a read gets another read after it. While SHIP is failing, only
  `person: true` (somebody came back to the page) tries before the next read is due.
- `dock:changed` (§8.2, the `changes` capability) makes the same request: `js/dock-host.js` checks the message and posts
  only the app's origin to `DockChanged.Path`. The kind and id never leave the browser, since a read covers everybody. The
  server checks again that the tab has `changes` and that the caller can open it and sees SHIP's buttons.
- `dock:dialog` (§8.2) dims HomePort's buttons under a card while the card asks something. Put `data-dock-actions` on the
  element with those buttons, beside the `DockSurfaceFrame` and after it, and never around a title or a Close. Only the
  look changes, until the frame loads a page or says hello again, and for 5 minutes a document at most.
- `ShipRoles` remembers who the followed SHIP called an admin (`ship_roles`) at their latest sign-in. Ask
  `ShipRoles.AccessAsync` before you read SHIP's people or groups for a page: `SeesDirectory` is for Admins and for
  Co-Admins whom SHIP calls an admin, `SeesButtons` for SHIP's admins. Never use it to allow a change. A role that can't be
  saved is logged and counts as unknown.

### Iframe security

Each iframe tab has a preset, `Tabs.IframeSecurity`, that decides its pane's `sandbox`, `allow` and `referrerpolicy`
(`Tabs/FramePolicy.cs`, chosen on the tab editor's Advanced section). **Recommended is the default for every tab**:
new ones, imported ones, ones made through `/api/v2/tabs`, and tabs that existed before presets did. Camera,
microphone and screen capture are off by default; a tab that needs them (a video call, a scanner) uses Custom.

| Preset | `sandbox` | `allow` | `referrerpolicy` |
| --- | --- | --- | --- |
| **Recommended** (1, default) | `allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals allow-top-navigation-by-user-activation` | `fullscreen; autoplay; encrypted-media; picture-in-picture; clipboard-write` | `no-referrer` |
| **Strict** (2) | `allow-scripts allow-same-origin allow-forms` | `fullscreen` | `no-referrer` |
| **Compatible** (0) | the portal-wide `portal.sandbox` (Organizr's list unless an admin changed it) | `portal.iframeAllow` without `camera`, `microphone` and `display-capture` | none (the page's) |
| **Custom** (3) | `Tabs.IframeSandbox` | `Tabs.IframeAllow` | `Tabs.IframeReferrerPolicy` |

- Why: a lab with nine real apps found that only `allow-top-navigation` was dangerous (it lets an app replace HomePort
  with any page, silently); Recommended drops it and broke nothing. Strict loses downloads, popups (sign-in popups,
  links that open a new tab) and alert boxes. Without `allow-same-origin` every app behind the gate fails: its files are
  requested from an opaque origin, without the HomePort sign-in cookie.
- Compatible renders exactly what the portal rendered before presets, minus camera, microphone and screen capture
  (and plus the `'none'` entries below),
  so admins who customised `portal.sandbox`/`portal.iframeAllow` keep their values on the tabs they set to it.
- Custom: the editor has a checkbox per `sandbox` token and per `allow` feature, each with one line on what it allows,
  and a choice of referrer policy (`no-referrer`, `origin`, `strict-origin`, `strict-origin-when-cross-origin`,
  `same-origin`, or the page's default). Unticking `allow-same-origin` warns that an app behind the gate won't load;
  ticking `allow-top-navigation` warns that the app can replace HomePort without a click. Choosing Custom the first
  time starts from what the tab had, including no sandbox at all (the editor says so until a box is ticked, and offers
  to start from Recommended's sandbox). Saved values go through `PortalSettings.Tokens` (lowercase words and dashes
  only); a null sandbox leaves the attribute out, while an explicitly empty list renders `sandbox=""` (nothing allowed).
  An unknown preset number reads as Recommended. Existing Custom rows with null are converted to explicitly empty
  once at startup, so an upgrade doesn't silently remove their sandbox.
- **Permissions-Policy** on the tab shell is per feature: `camera=(self "<origin>" ...)` lists only the origins of the
  caller's iframe tabs whose `allow` grants that feature, and a feature no tab gets stays `()`. Every other response
  sends `camera=(), microphone=(), display-capture=(), geolocation=(), payment=(), usb=()`.
- Each pane's `allow` then ends with `<feature> 'none'` for every one of those six features the tab isn't granted
  (`FramePolicy.AllowAttribute`). Leaving a feature out isn't enough: they default to `'self'` in a frame, so once one
  tab gets the camera (and the page's policy allows `self`), an app on HomePort's own origin could otherwise ask too.
  Strict and Custom also explicitly deny every ungranted feature the editor offers.
- **Which pages the portal may frame** (`portal.frameSources`, on *Admin > Portal > Portal settings*): `any` (the default,
  CSP `frame-src 'self' http: https:`) or `tabs`: only the origins of the caller's iframe tabs plus the origins in
  `portal.frameSourcesList` (one per line; only bare `https://host[:port]` origins are accepted). It applies to the tab
  shell; other pages keep the default. An app that sends its frame to another site, for example to sign in with an
  identity provider, goes blank unless that site is listed; the settings page says so.
- A gated app's recent framing refusal is also used by the portal before it loads the tab; a failed or rate-limited
  reachability check never reveals an unacknowledged loopback frame.
- Audit: the editor's `tab.update` entry names `IframeSecurity`, `IframeSandbox`, `IframeAllow` and
  `IframeReferrerPolicy` when they changed (`TabRules.ApplyEdit`); the menu page's `config.update` entry names
  `frameSources` (with old → new when it changed) and `frameSourcesList` when the list changed.
- The compat routes and the importer don't read or write these columns; their outputs are unchanged.
- **Isolation headers** (`Hosting/SecurityHeaders.cs`, the Dock spec §13.3) on every HomePort response, besides
  CSP, `nosniff`, `Referrer-Policy` and `X-Frame-Options`:
  - `Origin-Agent-Cluster: ?1`: a same-site page (an app on a sibling subdomain) can't use `document.domain` to script
    HomePort, and the browser may put them in separate processes.
  - `Cross-Origin-Opener-Policy: same-origin`, so no other site's window keeps a handle on HomePort's. The tab shell
    (`/`, `/tab/{name}`) sends `same-origin-allow-popups` instead: under `same-origin` a browser forces `noopener` on
    every window a cross-origin frame opens (`window.open` returns null there), which breaks apps that sign in through a
    popup they keep a handle on, such as Seerr's "Sign in with Plex". HomePort's own pages open no windows that need an
    opener (links use `noopener`), and its sign-in flows (OIDC, Plex PIN linking) are top-level redirects.
  - `Cross-Origin-Resource-Policy: same-origin`, except `cross-origin` under `/images` and `/icons` and for the logo and
    `favicon.ico` (pictures a gated app's page on a sibling host shows, the HomePort button's tab icons, and custom HTML
    blocks, whose sandboxed documents have an opaque origin that `same-site` wouldn't match), and `same-site` under
    `/pwa` and for the manifest.
  - `Content-Security-Policy-Report-Only: require-trusted-types-for 'script'`: Trusted Types in report-only mode, so the
    browser console lists what enforcing it would break (Blazor and MudBlazor still need checking). No report endpoint.
  - No `Cross-Origin-Embedder-Policy`: it would make every framed app and every tab icon from another origin opt in.
  - The built-in gate removes all of these from responses on gated hosts, so an app's own headers pass unchanged.

### Built-in gate responses

`Gate/Proxy/GateTransforms.cs` is the one place that changes what a gated app sends back. Besides caching, it always
drops `Set-Cookie` fields for HomePort's credential cookies (`DropCredentialSetCookies`, the same names `KeptCookies`
never forwards, plus `organizr_token_*`), and, except on `101`, applies the app's "Showing inside HomePort" settings
(`GateFramingRewrite`: `Apply` for `frame-ancestors`, `FixHttpRedirect` for `Location`, `Allows` for the frame hint),
tags validators with those settings (`GateValidators`: `ETag` gets `-hpf<tag>`, `Last-Modified` is dropped, and
`CleanRequest` lets only current-settings validators reach the app, so a `304` never keeps a stored page's old policy),
and takes back a stale handed-over Jellyfin cookie (`Sso/Jellyfin/JellyfinHandoff.Apply`; the hand-off itself is
`JellyfinHandshake`, started in `GateMiddleware.DecideAsync`). On the way in,
`KeptCookies` applies the app's cookie policy (`GateCookiePolicy`, `GatedApp.ForwardCookies`/`CookieAllowList`);
`GateAppCookies` remembers the names apps set, for the admin page.
The rewrite reads only the response and the route (`GateRoute.Framing`, `PortalOrigin` from `HomePort__PublicUrl`,
`ExtraFrameOrigins` with `HomePort__FrameAncestors` folded in), never request headers, so caches can't mix variants;
the http redirect fix also needs an https request. On `304`/`206`/`HEAD` (which browsers may merge over the stored
page) it only rewrites policies already present and never adds one. `GateFramingRewrite.Origin(Uri)` builds origins
(punycode, IPv6 brackets, non-default port); a missing HomePort origin turns framing off, never the routes. All of this is header work in the response-header phase, before any
body transform. Anything it drops or can't read is counted in `GateResponseIssues`
(per app per hour, shown on Admin > Gate) and logged at most once an hour per app, never with a cookie value. A new
response change belongs there too, with a test in `tests/HomePort.Tests/Gate/GateFramingTests.cs` (the fake backend
`GateBackend` sends any header with `h=Name:Value` and any status with `status=`).

### UI language and accessibility

The page is still English (`<html lang="en">`). The shared header (its menus, the app launcher and the theme choice), the
quick switcher and the skip links can also use French when the browser's `Accept-Language` requests it; translated fragments declare their own `lang`. Other UI is English, and missing
translations fall back to English. The server's culture stays the invariant one, whatever the language (`Program.cs`).

Add a key and English value to `Components/UiText-en.json`, and its French value to `UiText-fr.json`. Read it in
static Razor with `UiText.For(HttpContext.Request)`, or use `HeaderModel.UiLanguage` when a header survives into
interactive rendering. Keep user-supplied names and unlocalized app content out of translated containers (`lang="und"`
means unknown; `UiText.NameLanguageAttribute` gives it where the text around a name is translated). A script takes its
words from a `data-` attribute the page rendered, never from its own source. Set the document language only once its main content is translated. The quick switcher keeps its combobox
and opener in sync, traps focus, and announces result counts; the portal and admin have a keyboard skip link.

A static form that comes back refused (setup, sign-up, invites, password reset, account) says what's wrong with a
`FormError` (`Components/Portal/FormError.cs`): the message, and the id of the field to fix. Put
`@attributes="@FormError.Attributes(_error, "field-id", hint: "hint-id")"` on each field that can be to blame, in place of
`aria-describedby` and `autofocus`. That field takes focus when the page opens, is marked `aria-invalid`, and is
described by the message. An error about no field ("Too many attempts") goes with the field marked `first`.
On a page without a `first` field, put `@attributes="@_error.MessageAttributes()"` on the message, which then takes focus
itself.

### Header

One header for the whole product: `Components/Layout/HomePortHeader.razor`, given a `HeaderModel`
(`HeaderModel.ForPortalAsync` builds the portal's). The admin layout renders the same component (or matches it
exactly) so moving between the portal and admin feels like one app.

| | |
| --- | --- |
| Height | 64px (`--hp-header-height`; MudBlazor `AppbarHeight`). |
| Colours | Light: `--hp-surface` (#ffffff) background, `--hp-text` (#0f172a) text, 1px `--hp-border` (#e2e8f0) bottom divider. Dark: #0b1220 background, #e2e8f0 text, 1px #1e293b divider. Tokens `--hp-header-bg`, `--hp-header-text`, `--hp-header-border`. |
| Order | `[menu (hamburger), sidebar navigation only] [apps 9-dot, launcher navigation only; never in the admin] [logo 32px + "HomePort" (+ open tab name on narrow screens; open tab logo and name after a divider on wide screens, in both navigation styles)] [a docked app's sections, [data-hp-dock-nav]] [spacer] [reload + open in new window, while an iframe tab is open; reload on wide screens only] [Search pill on wide screens, a 40px round Search button at 900px and below, when the page has a quick switcher (portal and admin)] [admin gear, Co-Admin and up, portal only (`ShowAdminButton`): in the admin the drawer leads to the Overview] [avatar menu]`. The admin puts its drawer button (phones) and "← Portal" first (`Leading`). Guests: a theme button and "Sign in" (not on `/signin`) instead of the avatar menu. Portal pages put a "Skip to content" link before the header. |
| Brand | `a.hp-brand` to `/`: `homeport-logo.svg` at 32x32, then `span.hp-brand-name` "HomePort" (Inter 700, 1.25rem), optional `span.hp-brand-tag` (e.g. "Admin"). |
| Icon buttons | `.hp-icon-button`: 40px circle, Material icon at 24px (`currentColor`), hover and open state `--hp-hover`, focus ring 2px `--hp-focus`, `aria-label` and `title` on each. |
| Account menu | `details.hp-usermenu[data-hp-popup]`, avatar 32px; panel `.hp-usermenu-panel` (240px, radius 12px, `--hp-shadow`): name, Account, Admin, speed test, chat, Install HomePort (only when `js/pwa.js` offers it, see [Installable app](#installable-app)), Theme, Sign out. |
| Theme | Three states in the menus: System / Light / Dark (`button[data-hp-theme-choice]`, `aria-pressed`). Cookie `homeport_theme` = `light` or `dark`, `Path=/`, `SameSite=Lax`, one year, `Secure` on https; absent means System. The server renders `data-theme` on `.hp-portal`; `<meta name="theme-color">` comes from `Components/Layout/ThemeColor.razor` in `App.razor`; `js/header.js` and `signin.js` swap it when the choice changes (one tag, or a light and a dark one for System). |
| Script | `wwwroot/js/header.js` (load once per page). Event delegation on `document`, so it survives interactive re-renders. It also swaps any `img[data-fallback]` that fails to load (tab icons, app logos, portal and admin alike) for the generic icon. Emits `hp:launcheropen`, `hp:tabreload` and `hp:themechange` (`detail: { choice, dark }`, for MudBlazor's dark mode); listens for `hp:tabshown` (`detail: { name, url }`). `window.HomePortHeader.applyTheme('system'|'light'|'dark')`. The launcher closes when focus leaves both it and the Apps button; a new-window tile puts focus back on the Apps button. |
| Links | Plain `href`s (`/`, `/admin`, `/account`, `/tab/<name>`); inside an interactive layout wrap the header in `data-enhance-nav="false"` so portal links do a full page load. |
- Profile pictures (`Users/Avatars/`) are files in `<DataPath>/images/avatars`, served at `/images/avatars/<file>` to
  signed-in users; `users.Image` reads `images/avatars/<file>?v=<version>`. A signed-in hook copies them from the
  directory, Microsoft Graph or the OIDC `picture` claim (HTTPS only, 5 MiB, sniffed, no loopback/link-local, private
  addresses only on the provider's own host). People upload their own on `/account/picture` (those files start with
  `upload-`, which is how sync tells them apart); admins set the rules on `/admin/profiles` (Profile pictures). While sync is on, an
  account SSO creates starts without a picture rather than with the bare `picture` URL, so a later sign-in with a
  changed URL still retries; with sync off it keeps the URL.
  Gravatar has a switch (`AvatarSettings.Gravatar`): off on a new install, on where it was never saved
  (`HomePort.Data/NewInstallDefaults.cs`). Never send `users.Image` out as it is: go through `PortalMenu.AvatarUrl` or
  `Users/Avatars/Gravatar.cs`, which leave a Gravatar address out while it's off.

### Status colours

One set of status colours for the portal and the admin pages, from the shared library. Each has a `-bg` tint for panels,
chips and banners. Every colour is at least 4.5:1 (WCAG AA for small text) against `--hp-surface`, `--hp-bg` and its
own `-bg` in its theme, so status *text* can use them directly; a test (`HomepageChromeTests`) checks the ratios.

| Token | Means | Light | Dark |
| --- | --- | --- | --- |
| `--hp-ok` / `--hp-ok-bg` | up, done, available | #15803d / #f0fdf4 | #4ade80 / #0f2a1f |
| `--hp-warn` / `--hp-warn-bg` | temporary trouble, needs a look (a widget that can't reach its app, a queue warning) | #b45309 / #fffbeb | #fbbf24 / #2e2410 |
| `--hp-error` / `--hp-error-bg` | failed, down, blocking (someone has to act) | #b91c1c / #fef2f2 | #fca5a5 / #3b1a20 |
| `--hp-info` / `--hp-info-bg` | neutral notes and chips (the homepage's "needs setup" strip) | #1d4ed8 / #eff6ff | #93c5fd / #13254a |

- Use them for status text, dots, borders and bars instead of hard-coded colours (no `#dc2626`, no brand teal for
  "available": `--hp-teal` is 3.7:1 on white). On a status-coloured fill (a dot with a symbol in it) write the symbol
  in `--hp-surface`.
- Red is for blocking errors and destructive actions only; something that will probably fix itself is amber.
- Values change in the shared library, not here. Only the two `:root:has(.hp-admin[data-theme=...])` blocks of `app.css`,
  which carry them into admin dialogs, repeat them; a test (`HomepageChromeTests`) says when they no longer match.

### Icon fonts

Organizr data names icons as `<set>::<name>` (docs/spec/api/tabs.md "Icon references"). HomePort bundles these fonts
in `wwwroot/fonts/icons`, unmodified, with their licenses in `THIRD-PARTY-NOTICES.txt` (copied next to the app on
publish):

| Set | Font | License | Name examples |
| --- | --- | --- | --- |
| `fontawesome` | Font Awesome Free 7 (solid, regular, brands) | fonts SIL OFL 1.1, icons CC BY 4.0, code MIT | `cog`, `fa fa-cog`, `fas fa-users`, `far fa-bell`, `fab fa-github`, `fa-envelope-o` |
| `materialize` | Material Design Icons 7 (Pictogrammers) | Apache-2.0 | `speedometer`, `mdi mdi-account-key` |
| `simpleline` | Simple Line Icons 2 | MIT | `login`, `icon-login` |
| `themify` | Themify Icons | SIL OFL 1.1 (code MIT) | `home`, `ti-home` |
| `weathericon` | Weather Icons 2 | SIL OFL 1.1 (code MIT) | `day-sunny`, `wi wi-day-sunny` |

- The HomePort bar can't load fonts on an app's page, so it gets a glyph's outline instead: `Icons/IconGlyphPaths.cs`
  reads `Icons/Fonts/glyphs/<font>.txt.gz` (codepoint and SVG path, fitted to a 48-unit box), made from the font files
  by `export-glyph-paths.py` (needs `fonttools` and `brotli`); run it after `update-icon-fonts.py`.
- `Icons/IconFonts.cs` resolves a reference to a glyph: case doesn't matter, class-style names and modifiers
  (`fa-fw`, `mdi-24px`) are fine, and Font Awesome 4/5 names and renamed Material Design icons find today's icon (`cog`
  is `gear`, `home` is `house`, `envelope-o` the regular envelope). Where newer Font Awesome reuses a v4 name for
  another icon, the v4 meaning wins (`battery-2` is half full, `dashboard` the gauge it was in v4). A name a set
  doesn't have shows the generic icon.
- `TabIconView` renders the glyph as text in a `<span>` with the set's class from `wwwroot/css/icon-fonts.css`, so it
  takes the text colour (light and dark alike) and sits in the same 20px box as image icons. The glyph and class come
  from HomePort's own name lists, never from the stored name, so imported data can't add markup or CSS. A browser
  downloads a font (20 to 400 KB) the first time a page shows one of its icons.
- The name lists are `Icons/Fonts/<set>.txt` (embedded in the app). `Icons/Fonts/update-icon-fonts.py` downloads the
  pinned releases (checked by SHA-256) and regenerates the fonts and the lists; bump the versions and hashes there and
  the notices in `THIRD-PARTY-NOTICES.txt` together.
- The admin icon picker searches the lists (`IconFonts.Search`) together with dashboard-icons names (`DashboardIcons.Search`), next to uploads.

### Organizr-compatible routes

- They live in `HomePort.Web/Compat/`, one file per area (`AuthCompatEndpoints.cs`, `TabsCompatEndpoints.cs`, ...),
  each with a `Map<Area>Compat(this RouteGroupBuilder api)` that `CompatEndpoints.MapCompatEndpoints` calls. The group
  is already mapped at `/api/v2`, with a fallback that answers any unmatched `/api/v2/...` request (any method) with
  Organizr's 404 "Endpoint Not Found or Defined" envelope. Other `/api` paths get bare status codes.
- Answer through `OrganizrResponse` (the envelope from docs/spec/api/index.md) and guard with
  `.RequireCompatGroup(level)`, which answers Organizr's 401 "Not Authorized" envelope.
- Connection tests (`POST /api/v2/test/<app>`) run the app's settings-page check with the **saved** settings and
  stored secret, never a URL or key from the request, so co-admins may use them (level 1). Widgets map their own;
  `Compat/TestCompatEndpoints.cs` has Plex, Emby, Jellyfin, the frame check (`/test/iframe`, through
  `FrameCheckGate`) and the declined `/test/slack-logs` (501). `Compat/SetupTestCompatEndpoints.cs` has Organizr's
  wizard and scheduler checks: `/test/cron` (validate with `CronExpression`; `GET` reads `SchedulerHeartbeat`, which
  `PluginScheduler` and `AvatarRefreshService` beat every round and every minute of a run, through
  `SchedulerHeartbeat.WhileAsync`) and `/test/path`, `/test/folder` and
  `/test/database`, which only look at HomePort's own data folder and database (admins only; `path` only before the
  first account) and never at a path or server named in the request.
- Implement only from `docs/spec/`. If the spec doesn't say, ask for it to be extended; don't go looking.
- Scoped API tokens (`ApiTokens/`, [api-tokens.md](api-tokens.md)) are a HomePort extra beside the install API key.
  `CompatSession.ResolveApiKeyAsync` checks both; `CompatSession.IsApiKey` and `CompatCaller.From` count a token only
  where `ApiTokenScopes.Covers` says its scopes reach, decided from the matched route's pattern and method (never the
  raw path), and only under `/api/v2`. A token caller is `API token: <name>` at level 0 with no user id; without the
  `admin` scope it also has `CurrentUser.IsScopedToken`, which code that decides by level must treat as below Admin
  (`ConfigUpdate.ScopedTokenMay` is the explicit allowlist for `config:write`). A new route that
  a narrow scope should reach goes in `ApiTokenScopes`; anything else needs the `admin` scope.
- Housekeeping routes are mapped from `OpsCompatEndpoints.MapOpsCompat`: tab images and the icon catalogue
  (`ImagesCompatEndpoints`), backups, the journal mode and logs (`MaintenanceCompatEndpoints`, Admin only except the
  log routes; HomePort keeps no log files, so those answer an empty list), host ping (`PingCompatEndpoints`, Admin
  only, at most 10 hosts, through `HostPing`, which never dials loopback, link-local, multicast or metadata
  addresses), the custom CA upload, PHP Mailer (`Mail/MailCompatEndpoints`, Admin only) and the homepage item debug
  dump. Routes for things HomePort deliberately doesn't do (self-update, the setup wizard, marketplaces, sponsors,
  upstream help content, Organizr's own pages and settings forms, mailing users) answer **501** with a "not supported
  in HomePort" message after the spec's level check, and never fetch or run anything.
- Account routes (`TwoFactorCompatEndpoints`, `LockCompatEndpoints`, `RegisterCompatEndpoints`, `PlexCompatEndpoints`)
  reuse HomePort's own rules. **2FA**: `POST /2fa/google` first wants the person to confirm it's them
  (`Auth/Oidc/SignInProof.cs`, as on the account page): `current_password` in the body, or what its 403 says to do. The
  set-up then only works for that session and security stamp. It's kept for 15 minutes in the secret
  `users.<id>.totpPending` (never the stored secret; refused with 409 once 2FA is on), `POST /2fa` checks a code
  against it, `PUT /2fa` turns 2FA on only after a checked code (or with `code` in its body) and answers the recovery
  codes once, `DELETE /2fa` needs a current or recovery code in its JSON body, counts towards the sign-in lockout, and checks
  and removes in one serialized write.
  Set-up codes are limited per account (`2fa-code:<user id>` in `RequestLimits`). Each route reads, checks and writes
  the set-up in one serialized write, so a set-up replaced meanwhile is never used or written back, and the checked
  step only moves forward (it becomes `TotpLastStep`, so no checked code works again at sign-in). **Lock screen**:
  `POST /users/lock` sets `Session.ScreenLocked` on the caller's session (`Auth/ScreenLock.cs`) and deletes the app SSO
  cookies in its own response; `FindActiveAsync` then doesn't find the session, so pages, compat routes, forward auth
  and open admin pages treat the browser as signed out, but the HomePort and compat cookies stay (a compat cookie only
  counts from the browser and address `matchUserAgent`/`matchUserIp` bind it to).
  `POST /users/unlock` takes the account's password through `PasswordSignIn.CheckPasswordAsync` (same backends,
  lockout and audit) and runs the signed-in hooks again with it, so the compat cookie and the app SSO cookies the lock
  cleared come back. The unlock's update itself requires the account to be neither blocked nor disabled and its
  security stamp to be the one the password was checked under, and reads the time after the password check; an
  imported Organizr token whose user's group changed is revoked rather than unlocked. Signing in again replaces the locked session; signing out ends it. **Registration** goes through
  `Registration.RegisterAsync`. **Plex**: `GET /plex/servers` (Admin only) lists plex.tv's servers for the admin's
  linked Plex token, else the Plex settings' token, without tokens or addresses; `POST /plex/register` and
  `POST /emby/register` answer 501 (they'd create third-party accounts for anonymous callers).

### Admin API

HomePort's own API for admins, scripts and AI agents lives under `/api/admin/v1` (`AdminApi/`, reference in
[admin-api.md](admin-api.md)). New admin features get a route there, never under `/api/v2`.

- Every change happens in one `<Area>Admin` class that takes an `AdminCall` (`Admin/AdminCall.cs`: the scope's
  services, the caller, `AdminVia` and a token's scopes). A change that a person confirms first
  calls `AdminCall.ConfirmAsync` there; an API route gets what was sent through `SignInProof.ForCallAsync`, a page through
  `ConfirmYouDialog.TryAsync`. `AdminConfirmListTests` lists every admin page and route: add a new one there.
  Pages build the call with `AdminCall.ForPage`, the CLI with
  `AdminCall.ForCommandLine`, API handlers take it as a parameter. See [admin-api.md](admin-api.md#one-code-path).
- Every route calls `.RequireAdminApi(scope, level, risk)` once (`AdminApiTests` checks it): the token scope
  (`AgentScopes`), the lowest session group, and `AdminRisk.High` for changes that need `admin:high` from a token.
- Errors are problem details: return `AdminError` with a `Code` and answer `error.ToProblem()`. Single resources answer
  an `ETag` (`ETags.For`, `ETags.With`) and check `If-Match` with `ETags.Mismatch`. `POST`s that are safe to replay add
  `.WithIdempotency()`; never on an answer that carries a secret, since answers are stored.
- With a token, `call.Caller` is the token's Admin, with the Admin group and marked `IsScopedToken`. Level checks
  such as `CurrentUser.Meets` look only at the group, so they pass for it: refuse `call.IsToken` explicitly for
  anything only a person may do, and check `call.Allows(scope)` for anything beyond the endpoint's scope. A token can
  never make tokens (`ApiTokensAdmin` refuses any call that came with one).

### Settings

Each feature owns a plain settings class (for example `LdapSettings`) and stores it as one JSON section through
`SettingsStore` (System.Text.Json, web defaults, so property names are camelCase and unknown properties are ignored):

```csharp
var ldap = await settings.GetAsync<LdapSettings>("ldap", ct);   // new LdapSettings() if never saved
await settings.SaveAsync("ldap", ldap, ct);
```

Settings that are always needed together come in one query with `ReadTogetherAsync`, as `OidcConfig.LoadAsync` does for all
sign-in providers. Whoever needs more than one answer about following SHIP asks `ShipMode.NowAsync` once. Use what they return
in the same piece of work and never keep it: whether somebody may do something is always read again. `PageReadsTests` limits how
often the account pages and Users read the database.

Give properties sensible defaults; a missing section returns `new T()`. **Secrets never go in settings classes**; see
the naming rule under [Secrets](#secrets).

### Audit log

Record who did what in `AuditLog` (`AuditEntry`), in the same `SaveChanges` (and transaction) as the change itself:

- Changes made by a signed-in caller or the API key: `AdminAudit.Add(db, caller, time, action, detail)`
  (`Admin/AdminAudit.cs`). It stamps the time and caller and caps the detail at 2000 characters. Changes made through an
  `AdminCall` use `AdminAudit.Add(call, action, detail)`, which also stamps `Via`: `ui`, `api:<token id>` (`api` for a
  session), `cli`, `setup`, later `mcp:<token id>` and `plan:<id>`. Other writers (sign-in,
  the importer, background jobs) add an `AuditEntry` with the same fields; `UserId` and `Username` are null for
  anonymous or system actions.
- `Action` is a short lower-case dotted key, `<area>.<verb>`: `signin.ok`, `user.update`, `tab.reorder`, `oidc.link`,
  `import.organizr`, `audit.export`. The area is the prefix the audit page filters on, so reuse an existing one.
- Entries have no result column. An action that records a refusal or a failure **ends in** `failed`, `refused`,
  `denied`, `rejected`, `collision`, `unreadable`, `error` or `blocked` (`signin.failed`, `signin.directory-refused`);
  anything else counts as a success (`Admin/Audit/AuditOutcomes.cs`).
- A new account's entry ends in the group it starts in (`AdminAudit.InGroup`: `User 5 'bob'; in group 4`), so a new
  Admin can be told from an ordinary account.
- `Detail` names what changed (`User 5 'bob': email, password`), never a value that could be a secret: no passwords,
  tokens, keys, cookies or URLs with credentials. Don't name an account from what someone typed at sign-in either (a
  mistyped user name is sometimes a password): a failed sign-in for a name that matches no account is recorded without
  one and reads "Unknown account". The audit page and its CSV export also mask values that look like
  secrets, but that is only a safety net.

The audit log is at `/admin/audit` (Admin and Co-Admin; only admins export CSV or change retention). The `audit`
settings section holds `retentionDays` (default 365, 0 keeps everything; alerts about a new Admin look back 30 days, as far as the log goes); a background job deletes older entries daily
in small batches and leaves an `audit.prune` entry. It and the other jobs that delete by age (the Logbook,
the chat, HealthChecks results, the list of sent alerts) first ask `Hosting/CleanUpGuard.cs`, so
a server whose clock is wrong doesn't take new entries for old: nothing is deleted in the first hour after a start, and
when the clock went more than two days further or less than HomePort was running since (settings section `cleanup.clock`), all
gaps together and measured from where the clock was furthest back or ahead (so a step back doesn't hide later steps ahead), or nothing was known yet, nothing until HomePort has run for another 24 hours, with a line in the log. A server that's off for days again before those are over (on for an
evening a week, say) cleans up at its next start, with ages counted from the start before. That only happens
at the first look after a start: when the clock jumps by more than two days in all while HomePort runs, or the server slept, it waits
again. Two starts with a clock that's far ahead, also days apart, can still delete too early. It only sees the clock when a job asks, so a jump there and back between two looks goes unnoticed.
A clock that stays wrong for the whole 24 hours is believed afterwards. A server that always restarts within its first hour
never cleans up. Entries written while the clock was far behind keep that date. They go early once it's right again only when
that date could be real. From before HomePort existed it can't be (`Hosting/UndatedEntries.cs`: a server without a battery
clock starts in 1970 until it gets the time), so those go a full retention period after the clean-up first saw them (settings
sections `cleanup.undated.*`), or up to two when more came meanwhile. That period is counted from look to look, at most two days each time and nothing when the clock went back, so a clock that's put right doesn't end it early and a server that's rarely on keeps them longer. The day is fixed, not the version's build date, which
every update would move past real entries. While the clock itself is before it, nothing is deleted at all. For chat messages it's before 2018, because imported ones keep their real dates.
A new job that deletes by age asks the guard and uses this too.

The page shows each entry in words (`Components/Admin/Audit/AuditText.cs`): the action as a phrase ("Changed homepage
widget") with an icon for its area, and the detail without ids, `True`/`False` or group numbers (a widget's type is its
title, "Custom HTML 1"; an account's `group 4 to 3` is "group: User → Power User", so record group changes that way).
When you add an action key, add its phrase there; an unknown key reads as "Area: verb". The CSV export keeps the stored
text.

Its filters apply as soon as they change: When (Any time, Today, Last 7 days, Last 30 days), Who, From and To (whole
days in the viewer's time zone, from `BrowserZone`; `AuditFilter` carries the zone as `tz`, so the CSV export matches),
Area (a multi-select of `AuditText.Areas`, sent as repeated `area=` prefixes; an entry in any of them matches), user
name, action prefix and result.

### Security alerts

`SecurityAlerts/` tells admins about security events at once, built on the audit log so nothing on the request path
waits for it. *Admin > System > Security alerts* (`/admin/security-alerts`, Admins only) switches each event and
channel; settings section `securityAlerts`. The webhook address (Discord and Slack put a token in it), its signing
secret, the ntfy topic (on ntfy.sh, a read credential) and token are write-only secrets (`securityAlerts.webhookUrl`,
`.webhookSecret`, `.ntfyTopic`, `.ntfyToken`); the section only keeps the webhook's host and the ntfy server, and
nothing but the page's save writes it. A topic or token only stays with the ntfy server it was saved for (scheme and host compared without case, the path (a
trailing slash aside) and query exactly: `SecurityAlertNetwork.SameServer`).

- **Logbook alerts** (`Logbook/LogbookNotifier.cs`) from Rigging and SHIP go through the same delivery, with their own
  limits and switches ([section 9 of the contract](logbook-events.md)). Their state is on the entry, and
  `/admin/logbook` lists them. "Rigging disconnected itself" isn't one of them: it comes from the audit entry
  `logbook.source.disconnect`, written with the revocation, so no limit or switch holds it back.
- **Watcher** (`SecurityAlertWatcher`, a hosted service): every 5 seconds it reads the audit entries after its cursor
  in order (`AuditAlerts` turns them into alerts, and follows `user.create`/`user.update`/`invite.redeem`/`user.delete`
  group changes, `gate.proxy` switches and `config.tls-weakened`, so a change undone before the next look still
  alerts). Whether an account is an Admin or Co-Admin, for a lockout or two-factor change, is its role as the entries
  before it left it (the checkpoint keeps the admins' names too, so one deleted since is still named; a failing
  account's alert stays an admin's when they're demoted later in the same look). Every path that changes an account's
  group writes it as `user.update` "group A to B" (`AdminAudit.GroupChange`); a sign-in's group mapping writes
  `AdminAudit.MappedGroup` ("..., from keycloak group mapping", no actor) and an account a sign-in creates
  `AdminAudit.CreatedAtSignIn` ("...; in group N"). Then, as a fallback for changes no entry describes, it compares
  the Admin and Co-Admin accounts (an import), `gate.proxyEnabled` (the config API; audit retention can't hide it; a section with a null network list is off, as `GateConfig` reads it) and the stored `ldap`, `sso.jellyfin`
  and `sso.seerr` sections (a save that `CredentialBindings.WeakensTls` calls weaker, https to plain http included, is
  "protection turned off") with what it last saw. The admin pages of those sections write `config.tls-weakened` (the
  section only, no values: `TlsChanges`) when they save weaker TLS; the comparison covers the config API and an
  import. The batch and what those fallbacks compare are read in one snapshot (`SettingsSnapshot`), so a change committed with its entry just after the batch is missing from both. Its checkpoint, `<DataPath>/security-alerts.json` (not the database, so its bookkeeping never reads as a
  changed setting), holds the cursor, those snapshots, and the alerts the sender hasn't finished plus its held-back
  count, which are taken up again after a restart (each skips the channels and recipients already recorded for it, see
  Delivery). It's saved again on the next look whenever that set changed, and right after a restart takes it up. So a
  restart (an import run, or a weaker TLS setting saved, while HomePort was stopped) neither repeats nor skips events;
  entries more than a day old when it catches up don't alert, but the admins and the gate still follow them. While it
  works through a backlog the fallbacks only alert and add (a new admin, the gate switched off); taking a role away or
  the gate back on from the database waits until it's caught up, since a later batch may be judged by it. A look that fails part way still queues what it raised
  and moves the cursor only past the entries it finished. Failed sign-ins are counted by their own times, and old ones
  only dropped once the backlog is read; at a start, every one before the cursor still within the window is counted
  again (read in pages), so failures either side of a restart add up. While it works through a backlog (batches of 500), the
  throttle's windows end by the time of the entries read so far, and by the clock once caught up.
- **Events**: a new Admin or Co-Admin (naming a new email address, a linked sign-in, a password or second-step reset, a second step they turned off themselves, or a deleted account of the same name from the last 30 days: `AdminHistory`; the resets it names don't alert again when their entries are read later); N failed sign-ins (`signin.failed`) for one account or from one address within
  a window, and every lockout (`signin.blocked`, written by the sign-in for the key the failure locked: an account's
  entry names it and says `locked=account`, an address's names no account and says `locked=address`, and is alerted
  and throttled by the address); an Admin's sign-in (`signin.ok`, `signin.oidc`, whose entry names the session it
  started in `AuditEntry.SessionId`) with that session's browser family and network (IPv4 /24, IPv6 /64) not in
  `KnownDevices` for them (the first check seeds it from their sessions started before that one, and an admin with
  nothing to go on learns the first one quietly; a sign-in whose session can't be read, from before entries named it
  or deleted since, is skipped: no alert and nothing learned, since its browser is unknown); two-factor sign-in removed from an Admin (`user.2fa.off`, `user.2fa.reset`), their new recovery codes (`user.2fa.codes`), the password of an Admin or Co-Admin reset by somebody else, a script, an import or an emailed link (`user.password-reset`, `user.password_reset`, or `password` in the list of a `user.update` that isn't their own), a new email address of an
  Admin or Co-Admin, also one from the last 30 days (`user.admin-email`, which `HomePortDb` writes with any save that changes one; those of one sync are one alert), the built-in gate switched
  from on to off, a new API key (`config.apikey`, or `organizrAPI` through the config API); an Organizr
  import (`import.organizr`); an app made public (`gate.app.public`, written next to a gated app's create or update entry
  whenever that save leaves it public and it wasn't before, by the gate page, the tab editor, the admin API, an import
  or a plan: `GateAdmin.IsPublic` is *Anyone on the internet, no sign-in*, or *Sign-in only on some paths* unless `/` is one, and `GateAdmin.Opening`
  compares the app with what it was before the save, as the question does (`GateReach`); one alert per entry, naming the app's host);
  paths made public (`gate.app.public-paths`, written instead when the save doesn't make the whole app public but leaves
  paths open that weren't: `GateReach` asks `GatePathRules.Access` about every path a rule or the paths mode names,
  before and after; all of them in one entry and one alert, naming the host, the count and up to three paths that don't
  look like secrets; same switch as an app made public, and so for paths that may have opened, `gate.app.maybe-public-paths`; what opens on
  the LAN only is audited as `gate.app.lan-paths`, without an alert; `GateAdmin.ReadPaths` reads the entry back, and when
  it can't, the alert says there may be more); a backup restore staged (`database.restore.staged`) and applied (`database.restore`, written at the start that applied it, right after the watcher took its fresh baseline from the restored database); confirming sensitive actions loosened (`stepup.weaken`, [sso.md](sso.md#confirming-sensitive-actions)). A feature whose change should alert writes an audit entry with one of these keys.
- **Throttle**: one alert per event and account (or address, IPv6 by /64) per 10 minutes; what's held back follows as
  one summary with a count. Failed sign-ins and lockouts are capped across keys too: a look with 4 or more failing
  accounts or addresses raises one "N accounts or addresses" alert, and at most 5 such alerts go out per window; the
  first one over that goes out at once as a note naming it, and the window's summary names the rest. Those about an
  Admin or Co-Admin are never capped or merged (always their own alert, queued as urgent), and merged alerts list them
  first, so decoys can't hide an attack on an admin; a look where every one is about an admin raises no merged alert. A summary only goes out while its event is still switched on.
  In memory.
- **Delivery** (`SecurityAlertSender`): a bounded queue of 100 with 20 places only urgent alerts (new admin,
  protection off, an app made public, a backup restore, an admin's failed sign-ins or lockout) may take, started before everything else, new or due for a retry (new urgent ones, then urgent retries, then the rest; what has waited longest is passed over at most 8 times in a row). Each channel has its own line and four workers, so one that hangs doesn't hold up the others; an alert keeps its place until every channel is done with it. Alerts no switch turns off (`Always`), protection off and backup restores have 50 more places of their own, 20 of them only for urgent ones, and new admins have 20 that nothing else takes, so a full queue doesn't keep them out of any channel's line. An app made public has none of its own: one import can make any number of them. What doesn't fit is
  counted into one "held back" summary sent as soon as there's room (also when deliveries finish), never silently
  dropped. The bound counts every alert not finished: queued, being sent or waiting to retry. A few at a time, each delivery
  with one snapshot of the settings and secrets (`SecurityAlertConfig`) that every retry reuses, so a retry never
  sends one server's token to another. Two retries with backoff, waited out without holding a worker and then in line with the rest, through email
  (`Mailer`, to each address of each chosen account still in the Admin group separately, so only a refused address is
  retried and audited; each account's further addresses go after everything else without holding a worker; each try first checks the
  account is still an Admin, enabled, unlocked and has that address), a webhook (JSON `POST`, header
  `X-HomePort-Signature-256: sha256=<hex HMAC-SHA256 of the body>`) and ntfy (JSON publish, optional bearer token).
  Webhook and ntfy are https only and go through `SecurityAlertNetwork`: the frame check's connection rules, plus
  private LAN addresses only with the channel's "Allow LAN addresses". Each delivery is listed on the page
  (`SecurityAlertDeliveries`, 30 days); a failure is audited as `alerts.delivery-failed` with the channel and reason,
  never the payload. Each channel's (each recipient's, for email) outcome is recorded with the alert's id and the job
  (`SecurityAlertDelivery.AlertId`, `.Target`: `webhook`, `ntfy`, or for email
  `email:<user id>:<address hash>`), once, and the alert is only
  finished when every job's outcome is recorded; an alert taken up again after a restart, clean or not, only runs the
  jobs not recorded yet, so a recorded delivery is never sent again. A failure to prepare a delivery (reading the
  settings, secrets or recipients, or for email the mail settings and password read before each try) or to record an outcome keeps the alert (or that job) pending and tries again a minute later without using up a try; a
  delivery that went out is then only recorded. "Send test" sends one right away with the saved settings (10 per
  admin per 10 minutes); it stays disabled ("Turn it on and save first") until the channel is on and saved.
- **Status** (`SecurityAlertStatus`): whether the saved settings reach anyone, in words, from the settings and
  secrets as the sender reads them (`SecurityAlertConfig`: one that can't be decrypted counts as missing), whether email is set up as `Mailer` would send (with a readable password when it signs in with a user name) and reaches a chosen admin now (`SecurityAlertChannels.RecipientsAsync`)
  and each channel's latest alert. A channel is Off, Needs setup (on but missing something), Problem (its latest alert
  failed; for email, for any admin it went to: whole alerts newest first, all rows of one `AlertId`, or by time for rows without one; an email alert
  the sender still has pending, or a test still being sent, that hasn't failed for anyone yet leaves the one before it to decide) or OK,
  with a dash until something went through it. The page shows it as a strip under its title ("Not delivering: turn on
  email, a webhook or ntfy" in amber, "Delivering to ntfy · webhook has a problem"), its channels first with their
  status beside the title and their fields folded while off, then what to alert on. Switching a channel off puts its
  fields back to the saved values (and says so), and the save keeps a channel that's off as it was saved (secrets, the
  ntfy server and email's chosen admins included, unfiltered), so nothing folded away is checked or saved. The Overview shows the same line
  under Health and a "Send security alerts somewhere" step (done once something delivers, or no alert is on), both for
  Admins only.
- Alert text is built from account names (through `AuditRedaction`), addresses, counts and HomePort's own words; never
  an audit detail, password, token or key.

### HomePort's own operations

`Health/` ([deploy.md](deploy.md#12-monitoring-and-reminders)): `/healthz` is liveness only (no checks run, so a
slow database never gets the container restarted), `/healthz/ready` runs the checks tagged `ready`
(`DatabaseReadyCheck`, a query on `Users`), and both answer only `Healthy` or `Unhealthy`. `/metrics`
(`HomePortMetrics`) checks the bearer token with `ApiTokenAuth.CheckAsync` (failures throttled and audited like
everywhere else) and needs `metrics:read`, one of `ApiTokenScopes.Own`: scopes for HomePort's own endpoints, which
cover no `/api/v2` route. All three work on any host (`UnknownHosts`).

`UpdateCheck` (a hosted service, typed client `homeport-update-check`) compares Docker Hub's `sha-<commit>` tag of the
running build with `latest` once a day and keeps the answer in memory for the Overview's *Version* line and the
metrics; builds without a published tag skip it. `CredentialReminders` lists API tokens ending within 14 days (script and service tokens made to last longer) and
stored secrets that are credentials for something else and a year old (`Describe` decides which: never people's own
secrets, single sign-on secrets, the install secret or addresses kept as secrets). `CredentialReminderWorker` writes
each one once to the audit log as `credential.due`, keyed by token or secret and date in the
`health.credentialReminders` setting (so audit retention can't bring a reminder back, and two tokens that read the same
each get one), and `AuditAlerts` turns that into a *Credential due* alert through `CredentialReminders.AlertText`: a
token's name was typed by someone, so the alert gives only its date; a stored credential is named in `Describe`'s words.

MudBlazor's stylesheet is linked by its fingerprinted name, which the SDK doesn't precompress for package assets, so
`UiSetup` runs response compression (gzip) for `/_content/...` only.

### Announcements
`Announcements/` puts banners at the top of the portal (*Admin > Portal > Announcements*, `/admin/announcements`,
**Admins only**: an announcement speaks to everyone, the sign-in page included, so Co-Admins can't manage them).
Tables `Announcements` and `AnnouncementDismissals`.

- An announcement has a title, short text, a severity (`Info`, `Warning`, `Critical`: the `--hp-info`, `--hp-warn` and
  `--hp-error` status colours), optional start and end (UTC; empty means at once and until deleted), its audience
  (`GroupIds`, empty for everyone signed in, else the exact groups whose members see it), `Public` and `Dismissible`.
  `AnnouncementRules` decides who sees what (`ForCallerAsync`, most severe first, then newest) and refuses a public
  announcement that isn't for everyone.
- The editor binds Starts and Ends as the `datetime-local` input's own text and reads it with `AnnouncementTimes`
  (exactly `yyyy-MM-ddTHH:mm`, optional seconds, in the viewer's zone; a time the clocks skip is refused). The text has
  no offset, so a field whose text is unchanged since the editor opened keeps the stored UTC time exactly (unless the
  admin picks the other occurrence of a repeated time), and an
  edited time in the hour the clocks go back uses the original's offset if that was in the same repeated hour, else
  asks which of the two (radios under the field; the helper names the one used). A half-typed
  input reports an empty value, so before saving (and on blur) `js/announcements-admin.js` asks the browser for
  `validity.badInput`; if the browser can't be asked, nothing is saved. Save stays disabled while either field has an
  error, including an end not after the start.
- `Components/Layout/AnnouncementBanner.razor` draws them (plain HTML, `css/announcements.css`). In `PortalLayout` it
  is the "bar" at the top of the content column (`.hp-column`, beside the sidebar, before `#hp-main`) for the caller
  (guests get the public ones): with scripts (`html.hp-scripted`) only the first shows, on one line (title, then
  `AnnouncementText.ToPlain` of the text; the title alone up to 600px), about 58px tall, and a chip, "2 more", opens
  the whole stack in place (`data-expanded`, `aria-expanded`). `js/announcements.js` shows the chip only when the line
  hides something and keeps its count as banners close. Without scripts every banner shows in full. Above the sign-in
  card on `/signin` (public only, never closable) and as the admin editor's live preview they always show in full. The
  text is markdown-lite (`AnnouncementText`: `**bold**`,
  `*italic*`, `` `code` ``, `[label](https://…)` or `/path` links, `- ` lists, blank-line paragraphs); everything
  typed is HTML-encoded, only those tags are ever written, and links are http(s), mailto or a local path.
- Closing one is a form post to `/announcements/{id}/dismiss` (antiforgery token, signed in) stored per user, so it
  stays closed on every device. `js/announcements.js` sends it in the background (`X-HomePort-Fetch: 1`, redirects not
  followed) and only removes the banner on the endpoint's 204, then moves focus to the next banner's close button or
  the content; anything else brings the close button back. A failed write only counts as closed when the dismissal row
  is there afterwards (another tab got there first). Without script the post redirects back to the local page it came
  from. An admin can show an edited announcement again to the people who closed it.
- Group ids are reused (the next custom group gets the highest free one), so deleting a group calls
  `AnnouncementRules.ForgetGroupAsync` in the same transaction (the Groups page and `DELETE /api/v2/groups/{id}`): the
  group leaves every announcement's audience, and an announcement left without groups is deleted, never widened to
  everyone.
- Changes are audited as `announcement.create`, `announcement.update` (with the fields that changed) and
  `announcement.delete`; closing one isn't audited.

### Installable app

HomePort is a small progressive web app, on by default; the "Installable app" card on *Admin > Portal > Portal settings*
(shown to Admins only; settings section `pwa`, `enabled`) turns it off.

- **On:** `App.razor` links the manifest and loads `js/pwa.js`, which registers `/sw.js` (scope `/`,
  `updateViaCache: 'none'`) from the top window only, and only on the origin of `HomePort__PublicUrl` when that is set.
  **Off:** no manifest link, `js/pwa.js` unregisters the worker and deletes its caches, and `/sw.js` serves
  `Pwa/service-worker-off.js`, which does the same for a browser that only checks for an update.
- **Install HomePort.** While it's on, `js/pwa.js` sets `data-hp-installable` on `<html>`, which shows "Install HomePort"
  in the account menu: `prompt` when the browser fires `beforeinstallprompt` (the item calls its `prompt()`, then
  hides; `appinstalled` hides it too), `ios` once on iPhone and iPad outside an installed app, where the item shows
  Safari's steps ("tap Share, then Add to Home Screen") and is never offered again (`localStorage`
  `homeport.installHint`).
- **Manifest.** `background_color` is the dark page colour `#0b1220` (a manifest can't vary by scheme, and a dark
  splash is less jarring in light mode than a white one in dark); the pages' media-scoped `theme-color` metas colour
  the title bar.
- **The worker** (`Pwa/service-worker.js`, embedded and served by `Pwa/PwaEndpoints.cs` with `Cache-Control: no-cache,
  no-store`) only handles the root page and paths whose first segment is one of HomePort's own (`OWN`, filled in from
  `PwaEndpoints.OwnSegments`; anything else, such as a path-mode app, goes to the browser untouched), keeps one cache, `homeport-static-<version>` (a hash of the build and the worker), and drops older ones
  when it activates. It stores only same-origin `GET`s without a query or `Authorization` header for files whose name
  carries `MapStaticAssets`' fingerprint (`app.<10 letters and digits>.css`), requested by the top-level portal window
  (`clients.get(event.clientId)`, `frameType` `top-level`; a same-origin page in a tab's iframe, or a requester it
  can't identify, goes to the network), fetched again without cookies (`credentials: 'omit'`), keyed by address, and
  whose answer is a 200 marked `immutable` and not `private`, `no-store`, varying by cookie or setting one; plus the
  offline page (`wwwroot/pwa/offline.html`) and its one script at install. The script, `wwwroot/pwa/offline-theme.js`
  (a file, since CSP is `script-src 'self'`; the worker answers it from its cache), reads the `homeport_theme` cookie
  and sets `data-theme` and the matching `theme-color`, so the offline page is light or dark like the rest of HomePort
  (without the cookie it follows the system); its button has the brand gradient. It never answers paths under `/api`, `/auth`,
  `/.homeport`, `/gate`, `/_blazor`, `/_framework`, `/signin`, `/signout` or `/sso` (whole first segments of the
  decoded, lower-case path, as the server routes them, so `/API/x`, `/%61pi/x` and `/api?x` count), never stores a
  page, and only steps into top-level page loads (never a tab's iframe) to show the offline page when the network fails. Because it only ever serves files that
  can't change, it takes over at once (`skipWaiting`, `clients.claim`) without mixing versions.
- `PwaTests` checks these rules in the served worker; change them together.

### Integrations

One folder per app in `HomePort.Integrations`, written from that app's public API docs. Register the client from the
feature's `<Feature>Setup` (for a homepage widget, its `AddServices` hook). See `src/HomePort.Integrations/README.md`.

Every call to an app goes through the shared plumbing in `HomePort.Integrations/Shared/`:

```csharp
builder.Services.AddIntegrationClient("speedtest");                       // once, at startup
var server = IntegrationServer.Create(settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate); // null when the URL is empty or invalid
var client = context.Services.GetRequiredService<IntegrationClients>().Create<SpeedtestClient>("speedtest", server);
```

`SpeedtestClient` is a plain class whose constructor takes an `HttpClient`; it gets `BaseAddress` = the app's
normalized URL with a trailing `/` (so request paths are relative, without a leading `/`), a 5 s connect timeout, a
1 to 120 s request timeout (30 s by default; widgets keep the default rather than deriving it from their refresh
interval, which can be a few seconds or many minutes), HomePort's User-Agent, no cookie jar and no automatic redirects (ask
with `followRedirects: true`). TLS follows the app's settings: `DisableCertCheck` (and, as the spec says, any https
URL with a literal IPv4 host) skips verification; `UseCustomCertificate` checks the chain against the CA uploaded on
the Homepage admin page (`<DataPath>/certs/custom-ca.pem`), host name not checked but the certificate must allow server authentication. Each mode is a separate pooled
client, so an unverified connection is never reused for a verified one. Exception messages can contain URLs with
tokens in them: log the exception type, never its message.

For a body of unknown size, `CappedResponse.SendAsync(http, request, maxBytes, ct)` reads at most `maxBytes` within the
client's timeout (the body included) and gives no body for anything too big, undecodable or cut off. `CappedJson.SendAsync` does the same for a JSON API and gives a `JsonAnswer` (status, parsed body or none, `IsRejected` for 401/403). A widget whose
data every viewer asks for can share one reading with `UpstreamCache<T>` (a singleton per widget, see
`Homepage/UpstreamCache.cs`): one fetch at a time, with its own timeout, cached for a few seconds, failures too.
`PrometheusText.Parse` reads an app's Prometheus metrics page (Uptime Kuma, SHIP), skipping what it can't read.

### Homepage widgets

A widget is one folder, `src/HomePort.Web/Homepage/Widgets/<Name>/`, and nothing outside it changes. Its
`<Name>Widget.razor` is both the card's markup (static server rendering, like the rest of the portal) and its data:

```razor
@attribute [HomepageWidget("hello", "Hello", Order = 1000, RefreshSeconds = 300,
    Description = "Greets whoever is looking.")]
@inherits HomepageWidgetComponent

<p data-hp-text="greeting">Hello</p>
<p class="hp-muted" data-hp-hide="signedIn"><a href="/signin">Sign in</a> to see your apps.</p>

@code {
    public override Task<object?> LoadAsync(HomepageWidgetContext context) =>
        Task.FromResult<object?>(new { greeting = "Welcome back", signedIn = CurrentUser.From(context.Http).IsSignedIn });
}
```

The component is only the card's body: the homepage draws the same chrome around every widget (below), so a widget
doesn't render its own title, loading state or error message.

The homepage keeps an empty polite live region per card outside the card, so a failure can be announced without
hiding and revealing the region itself, even when the card collapses to a chip. Its collapsed-details button names
the problem and body IDs it controls; the "Not answering" chip copies those IDs. IDs are unique even when two
homepage panes render the same card.

A card that shows a few lines from one app with an optional key (Home Assistant, Immich, Nextcloud, RSS,
Vaultwarden) is an *app card*: its widget inherits `AppCardWidget`, declares an `AppCardApp` (names, the secret, how to
read the app into `AppCardLine`s) and renders `<AppCardMarkup />`; its settings page is `<AppCardSettingsForm Type="..."
/>`. The shared parts (`Homepage/Widgets/AppCards/`) give it the cached reading, the failures, the settings rules (the
URL, the secret, Home Assistant's entities and the link are an admin's) and the card's markup. Add its secret to
`CredentialBindings`.

The attribute is the registration; widgets are found at startup. Its `Type` is the widget's id (`HomepageItem.Type`,
lower case, the importer's names: `plex`, `emby`, `jellyfin`, `speedtest`, `unifi`, `qbittorrent`, `tautulli`, `bookmarks`). Optional
properties: `Order` (position until an admin orders the homepage), `DefaultGroupId` (who sees the card until an admin
picks a group, User by default; SHIP's card starts at Admin), `RefreshSeconds` (default interval, 0 = load once),
`SettingsSection` (default `homepage.<type>`), `RefreshSetting` (the property in that section holding the interval in
ms, default `refreshMs`), `EnabledKey` (Organizr's key named in "module is not enabled", for example
`homepagePlexEnabled`), `SettingsPage` (the widget's admin page, linked from the card's "Fix in settings"), `Script`
(an extra script under wwwroot), `Icon` (the logo in the card's header, an icon reference; by default the
dashboard-icons logo named after the type, without a `queue` suffix) and `PageHeader` (rendered above the cards as the
page header instead of as a card, without loading data: the Welcome greeting).

How it fits together:

- **Which cards show.** Each widget has one `HomepageItems` row (its first by order, then id) with `Enabled`, `Order`
  and `RequiredGroupId`, edited on *Admin > Portal > Homepage* (or at the top of the widget's settings page). A card is shown when its row is enabled, the caller's
  group id is at most `RequiredGroupId` (998 any signed-in user, 999 everyone) and `MissingSettingAsync` returns null.
  Without an enabled homepage tab nobody sees any of it (`Homepage/HomepageTab.cs`): *Admin > Portal > Homepage*, the
  settings page of a widget that's on and the Overview say so, and the first two offer to add the tab or turn it on.
  An Admin who doesn't want it says "I don't use the homepage" on the Overview: its tabs go off, nothing asks about it
  any more, and `HomepageGate` answers for its widgets as if they were off, so no app is asked. The choice is the
  `overview` settings section (`Admin/Overview/SetupChoices.cs`, which also holds the hidden import and gate steps) and
  counts only while no tab shows the homepage. *Admin > Portal > Homepage* has the way back.
  Cards are in ascending `Order`, ties by id. Widgets that are switched on but can't show (`MissingSettingAsync` says
  so) get no card at all: Co-Admins and up see one compact **"needs setup" strip** above the cards instead, "2 widgets
  need setup: Plex, Bookmarks" with each name linking to its `SettingsPage` (or `/admin/homepage`; the reason, "<Title>
  isn't set up yet." or, for a plugin switch such as Bookmarks' `BOOKMARK-enabled`, "The <Title> plugin is switched
  off.", is its tooltip), then *Homepage settings* and a close button. The strip is rendered `hidden` with the
  widget types (`data-hp-setup`, sorted) and a per-account key (`data-hp-store`, a hash, not the id); homepage.js shows
  it unless that person closed it while it named the same widgets (local storage
  `homeport.homepage.setup.<key>`), so it comes back as soon as the list changes. It loads no data and nobody else
  ever sees it.
- **Card chrome** (`Components/Portal/HomepageView.razor`, `wwwroot/css/homepage.css`, `wwwroot/js/homepage.js`).
  Every card is `article.hp-widget` with a header row: the app logo on a 24px tile, the name (a custom title the
  widget shows in a `.hp-widget-title` element is copied in, and that element is hidden), a status dot (`loading`,
  `ok`, `warn`, `error`, with an `aria-label`), "Updated 2m ago" (refreshed every 30 s; it takes focus, and the exact
  local time shows as a tooltip on hover and focus, stays while the pointer is on it, Escape hides it, and it is read out with the text) and a refresh button. Card icon buttons
  (`.hp-widget-icon-button`: refresh, show details, the strip's close) are 32px round hit areas with a 20px icon and
  a focus ring inside them. Until the first load the body is replaced by skeleton lines (a shimmer, off under
  `prefers-reduced-motion`); the skeleton never comes back: a card refreshing over data or over a problem keeps
  showing it, and its refresh icon spins while the card or any region inside it is loading (`aria-busy`; under reduced motion it only changes colour). When a load
  fails, an amber panel says what happened in plain words picked from the status code alone (never text from the
  response) with *Retry* and, for Co-Admins and up, *Fix in settings*: 5xx,
  timeouts and network errors are `warn` (amber, earlier data stays visible below, retried after 5 s and then twice as long each time up to 5 minutes, even on a card that loads once); 401, 403, 409 and
  422 need someone to act, so they're `error` (red) and wait for Retry. When nothing in a card worked, nothing is
  `error`, and every failing region has failed `warn` three times in a row (automatic retries and Retry both count),
  the card **collapses** (`data-hp-collapsed`) to a 56px row: logo, name, "not answering since 14:02" (the first
  failure of the run, in the browser's time) under it, *Retry*, and a toggle (`data-hp-expand`, `aria-expanded`) that
  shows the whole card again (`data-hp-expanded`). A collapsed card then leaves the grid (`data-hp-chipped`), so it
  leaves no hole, for a chip in one **"Not answering (N)" strip** under the grid (`section.hp-down-strip[data-hp-down]`,
  rendered empty and `hidden`; homepage.js fills it in the cards' order and hides it when it's empty): the logo, the
  name, "since 14:02", *Retry* (spins while the card or any region it owns is loading, until all of them are done) and a details toggle that brings the whole card back into
  the grid; the card's own toggle folds it back into its chip, and focus follows. A card counts as visible for its
  refreshes while its chip is. It keeps retrying and opens up by itself once anything works;
  keyboard focus on a part that disappears moves to the card's refresh or Retry, or its chip's Retry. The page header (`PageHeader` widget) greets
  "Good morning/afternoon/evening, <name>" with today's date from the browser's clock. The grid is columns of at least
  320px, 16px apart, at most 1600px wide, filled in the configured order (no dense backfilling, so a narrow card never
  jumps ahead of a wide one and Tab order matches what you see); a card body taller than 36rem scrolls. A card with its own `data-hp-src`
  regions inside (Plex, Emby, Jellyfin) shows its body from the start instead of the skeleton, so they load on their own.
  The card's status, "Updated" time and panel come from every region that carries data: its own answer (unless it's
  an empty `{}` framing regions, as Emby's and Jellyfin's, and Plex's when now playing is off or hidden) and each region
  inside. "Updated" is the latest success of any of them, so it never goes back when one region then fails. All fine is green; all failed shows
  the panel; some failed is amber "Part of this couldn't refresh", the failed regions saying so in their own line. A
  200 answer whose body can't be read (or times out while it's read) is a failure too, not empty data.
- **Data.** `homepage.js` fetches `GET /homepage/data/<type>` when the card is shown and then every refresh interval
  while it's visible. The route runs the same gate (401 guest, 403 signed in but not allowed, 409 off, 422 not set
  up) and returns `LoadAsync`'s result as JSON. It also needs the `X-HomePort-Homepage: 1` header, which homepage.js
  sends on every fetch (400 without it), so another site can't make HomePort call your app with a visitor's cookie;
  give a widget's own `data-hp-src` routes `.RequireHomepageHeader()`. Give every route a widget maps itself (native
  and compat) `.WithWidgetErrors("<type>")`: whatever it throws becomes a 502 (`/api/v2` routes: Organizr's error
  envelope, 500 `"Homepage item request failed"`) with only the exception's type logged, never its text. Data is loaded on the server, so API keys never reach the browser:
  never put a secret in it. Anything LoadAsync throws (an app that can't be reached, a response it can't parse)
  gives 502 and the card shows its problem panel; only the exception's type is logged, never its text.
  When the app answered but the card has nothing to show, return 200 with a `failure` field (`HomepageCardFailure`):
  `credentials` (the app refused the saved key or password) and `settings` (the settings can't work as they are) are
  red and not retried, `unavailable` (try again later) is amber and retried. homepage.js words the panel itself; keep a
  `problem` line for the widget's own markup if you like. A card made of several sources may add `failureNames`, the
  names HomePort gives the ones that failed (app names, an admin's labels; never an address, a key or an app's text),
  and the panel names them instead of the card: "Sonarr and Holidays didn't answer." A card whose own fields explain the
  problem in HomePort's words (SHIP's setup steps) adds `failureExplained: true`: homepage.js fills those fields in and
  shows them instead of the panel; the card still counts as failed (red or amber dot, widget health) but keeps
  refreshing on its own interval, since some of those fields stay live (SHIP's broker line). A card that shows some data
  with a note (one of two servers down) has no `failure`.
- **Markup.** Mark elements with `data-hp-*` and `homepage.js` fills them in from the JSON (text and checked attribute
  values only, never HTML): `data-hp-text="path"`, `data-hp-datetime`, `data-hp-date` (a short date), `data-hp-attr="href:url; title:name"`
  (http(s) URLs only, no `on*` or `style`), `data-hp-show`/`data-hp-hide` (truthiness, an empty list is false),
  `data-hp-class="name:path"`, `data-hp-percent` (for `<div class="hp-bar"><span data-hp-percent="progress"></span></div>`)
  and `data-hp-list="path"` with a `<template>` child repeated per item (paths inside are relative to the item, `.` is
  the item). An element with its own `data-hp-src` and `data-hp-interval` is a separately refreshing region (Plex's
  now playing and recently added in one card). For anything richer, set `Script` and listen for the `hp:data` event
  (detail = the JSON) on the card. Style the card's content under `.hp-widget-<type>`; add a child with class
  `hp-widget-wide` to span two columns (once the grid has two). A region inside the card shows its own failures in a
  `[data-hp-error]` element (class `hp-widget-error`, amber), in the same plain words. Status text and indicators use
  the status colours below, never hard-coded colours.
- **Hooks** (override in `@code` or a `<Name>Widget.razor.cs` partial class): `MissingSettingAsync` (Organizr's
  not_empty check, return the missing key's name), `AddServices` (register its integration client), `MapEndpoints`
  (extra HomePort routes), `MapCompat` (its Organizr routes on the `/api/v2` group, such as
  `homepage/speedtest/data`, guarded with `HomepageGate.CheckCompatAsync(http, "speedtest")`, which returns the gate's
  failure as Organizr's envelope via `failure.ToCompatResult()`; pass `HomepageGateRule`s for sub-blocks with their
  own switch and group), `LoadImageAsync`, `CanServeCachedImageAsync` and `ImageCacheScopeAsync` (artwork for the image proxy, below). Hooks run on a fresh instance,
  outside rendering, so use `context.Services` rather than `[Inject]` in them. `context.GetSettingsAsync<T>()` reads
  the widget's settings section. A widget that sends a credential reads its settings and secrets with
  `context.SnapshotAsync(...)` in `MissingSettingAsync` (and any gate rule) and again when it loads: the gate runs in one
  read snapshot, and later calls in the request return the same values, so the data is loaded from what was authorized.
- **Settings page.** Add `Widgets/<Name>/<Name>SettingsPage.razor` with `@layout AdminLayout`,
  `@rendermode InteractiveServer`, `@attribute [RequireGroup(GroupLevels.CoAdmin)]`,
  `@attribute [AdminNav("<Name>", Icon = Icons.Material.Filled.<Icon>, Group = "Homepage", Order = <n>)]` and `@inherits AdminPage`, and point the
  widget's `SettingsPage` at it. Secrets use `SecretStore` as `homepage.<type>.<name>`. *Test connection* shows its
  result with `<ConnectionResult Result="_test" Test="Connection" />`: it scrolls clear of the unsaved-changes bar, and a
  test of the saved settings also sets the widget's status. For that the page injects `ConnectionTest`, calls
  `ReadingAsync()` first in `LoadAsync` and `Start(unsaved)` when the test starts. A refusal, a missing field and a page
  somebody else saved over don't count (nobody asked the app, or not with what's saved).
  Under the address goes `<TabAddressButton App="<Name>" @bind-Value="_form.Url" Disabled="!_isAdmin" />`: it fills the
  field in from the app's tab (the address behind the gate, else the tab's local one, else its public one, with a warning)
  and saves nothing. A widget with several servers uses `<ServerRows>` instead of the two fields: one row per server, still
  stored as two comma-separated lists. A row nobody typed a key in sends `***Secure***@<place>.<version>`, and the save fills in
  the stored key with `ServerKeys.Fill`, only for the same address and with at least as strict a certificate check. The version
  is `SecretStore.VersionAsync`, which the page reads before the URLs, so a page opened before the keys were last saved is
  refused. `ServerKeys.Problem` refuses lists that no longer pair: a comma in a key, or a key without a URL.
- **Status on the admin pages.** OK means the app answered the last time it was asked, by the homepage or by a test of
  the saved settings (`WidgetHealth`). Every outcome belongs to a fingerprint of the settings it was reached with
  (`WidgetPrints`: the widget's section and secrets, except how often it refreshes), so an answer from an address that
  was replaced meanwhile never counts. A widget that keeps its address or key in another section names it in
  `AlsoReads` on `[HomepageWidget]`. Until its app answered with the settings it has now, a widget shows
  a dash ("Not checked yet" on hover and to a screen reader). One made of HomePort's own data overrides `ReadsAppAsync` with false and is OK at once.
- **Images.** `GET /api/v2/homepage/image?source=<type>&img=..&height=..&width=..&key=..[&type=..]` checks the gate of
  the widget named by `source` (Organizr's is open; HomePort's isn't), then calls its `LoadImageAsync`. Height and
  width are rounded up to one of a few sizes (100, 150, 200, 300, 400, 600, 800, 1200, 1600, 2400) and `type` must be
  `Primary`, `Backdrop`, `Thumb`, `Logo` or `Banner` (else 422), so the request a widget gets is already one of those.
  Results are cached in `<DataPath>/cache/images` for 7 days under a hash of the request (a `$` in `key` forces a
  refresh), within a total size cap (`ImageCacheMaxMegabytes`), and only served through this route. Only a request that is known to come from HomePort's own pages (`Sec-Fetch-Site: same-origin` or `none`, or, without that header, an `Origin`/`Referer` on HomePort's origin or `PublicUrl`) may make HomePort call the app; any other request (another site's page, a script) only gets cached copies. Browsers only send `Sec-Fetch-Site` to HTTPS and localhost, so on a plain-HTTP install the `Origin`/`Referer` decides: HomePort's pages send their own (`Referrer-Policy: strict-origin-when-cross-origin`, and widget images don't turn it off), while a page on a sibling subdomain, whose requests still carry HomePort's `SameSite=Lax` cookies (it's the same site), sends its own origin or none at all and so only gets cached copies. Only JPEG, PNG, GIF and WebP bytes are passed on; anything else, or no image, gives the
  placeholder JPEG. A widget's `LoadImageAsync` must only ask its own app for the image (for Plex, an `img` that is a
  path on the server), never fetch a URL from the query. When the app is down (null or an exception), an expired
  cached copy is served instead. When the caller may not have the image (it belongs to something the widget hides),
  `LoadImageAsync` throws `HomepageImageRefusedException`: that's final, the placeholder is served, never a cached copy,
  and the cached file is deleted. A widget whose rules depend on more than the gate (Plex's library exclusions and
  hidden playlists) also overrides `CanServeCachedImageAsync`, which the route calls before serving any cached copy,
  fresh or expired: false deletes the copy and serves the placeholder, an exception only serves the placeholder. Such
  a widget gets the placeholder for requests from another site, since checking might mean asking its app. When the
  same `img` means different images on different servers (Plex paths repeat across servers), override
  `ImageCacheScopeAsync` to return the server's identity (Plex: its URL and machine id); it's part of the cache file's
  hash, so after the app moves or is replaced, the old server's artwork is never served.

- **Admin HTML (custom HTML blocks).** `Homepage/Widgets/CustomHtml/` holds Organizr's eight `customHTML01`...`08` blocks,
  one widget each (`customhtml01`...), so every block has its own switch, group and place. Their HTML is never put into a
  HomePort page: it's its own document at `/homepage/customhtml/<type>` (same gate as the card), shown in an
  `<iframe sandbox>` and served with `Content-Security-Policy: sandbox ...` that replaces HomePort's policy for that
  response. Neither ever has `allow-same-origin`, so the block runs in an opaque origin (no HomePort cookies, storage or
  DOM, and its requests to HomePort are cross-site, so the `SameSite` session cookie stays home), even when the URL is
  opened directly; there's no `allow-top-navigation` and no `allow-forms`. By default there's no `allow-scripts` and the
  policy says `script-src 'none'`, so scripts, inline event handlers and `javascript:` links don't run at all. An admin can
  allow scripts per block (`allowScripts`): then they run, still in the opaque origin. Every block's frame fits its
  content, up to the block's height setting (the frame's `height` attribute; taller content scrolls inside it):
  `js/widgets/customhtml.js` sizes it from a height message (matched by `event.source`, only a clamped number is read).
  A block that may run scripts sends it from a small script in its own document. One that may not gets a hidden
  measuring copy beside its frame (`iframe[data-hp-sizer]`, `visibility: hidden`, `inert`, at the card's width) from
  `/homepage/customhtml/<type>?size=1` (the frame's own address plus a query parameter, so relative addresses in the block resolve the same; same gate as the card; its URL is the card data's `sizer`): `sandbox="allow-scripts"`
  but a policy whose `script-src` is only the hash of HomePort's height script (so the block's own scripts, handlers and
  `javascript:` links still don't run), `frame-src 'none'`, nothing to fetch, no forms or popups, and every `<meta>`
  tag in the block rewritten to an empty `<hp-meta></hp-meta>` (closed at once, so nothing after it changes parent) so
  a refresh can't take it to a page whose scripts would run. The copy runs a script, which would hide `<noscript>`
  content the block's frame shows, so there `<noscript>` becomes an ordinary `<hp-noscript>` element. The
  block's own frame is unchanged, exactly as strict. Links open in a new tab (`<base target="_blank">`, `allow-popups-to-escape-sandbox`); images, styles,
  fonts, media and frames load from any http(s) address. Only admins change a block's HTML or its script switch (the
  page ignores a co-admin's, the config API refuses `customHTML0n` from them); every save is audited by field name.
  `/homepage/customhtml/<type>/preview` serves the saved block to co-admins and up for the settings page, whether it's on.
  To an admin it's one widget with blocks: *Portal > Homepage > Custom HTML* lists the blocks in use (switched on, or
  with HTML or a title) as cards, each with its title, who sees it, on/off, the HTML, the script switch, the maximum height (the card fits its content, up to it), its refresh (`RefreshField`, kept in the block's `refreshMs`) and
  a preview of the saved block, plus *Add block* (the lowest free number) and *Remove block* (admins; emptied and
  switched off on Save). The whole page saves through one bar (`CustomHtmlAdmin.SaveBlocksAsync`, one transaction), writing only the blocks and fields changed since the page loaded, so a change made elsewhere meanwhile (another tab, the config API, an import) stays; a
  block switched on moves right after the last block that's on, so the blocks stay together on the homepage. This is
  only the admin view: the storage is still one settings section and one homepage item per block, so the importer
  and the config API are unchanged.
- **Routes without a card.** Organizr's Misc settings only hold the YouTube key for `/api/v2/homepage/youtube/{query}`;
  `HomepageSetup` registers its client and `HomepageCompatEndpoints` maps it (`Homepage/Widgets/Misc/`); admins set the
  key in the *Integrations and API keys* card on *Admin > Portal > Homepage* (`YouTubeSettingsCard`; the old
  `/admin/youtube` redirects there). Answers are cached by query for an hour, and searches that reach
  YouTube are limited per person (5 a minute with `RequestLimits`, 20 a day) and for everyone together (90 a day by default,
  set in that card; `YouTubeQuota`), so the free quota of about 100 searches a day can't be drained.
- **Scrape.** `POST /api/v2/homepage/scrape` (fetch a URL the caller names, a Later route) is a stub: 501 "Scrape is
  disabled" to everyone, body unread, nothing fetched. Fetching arbitrary URLs is a request-forgery risk and the spec
  doesn't narrow it down enough to offer it safely.
- **Coverage.** Every Organizr homepage route in docs/spec/api/index.md is mapped except `scrape` (above).
  `plex/search/{query}` searches the configured Plex server (`/search?query=`, at most 50 items, shaped like
  `plex/metadata`'s list). Beyond the Plex item it needs Organizr's media search switch and group (`mediaSearch`,
  `mediaSearchAuth`, read from the unmapped bag over Organizr's defaults, off and 1, exactly as `/api/v2/launch` reads
  them for the search box): `409 mediaSearch module is not enabled` when off, `401` below the group (or when the group
  isn't a number). Then the caller needs at least one Plex block, and nothing comes from libraries excluded from now
  playing, recently added or search (`homepage.plex` `searchExclude`). A query is 1 to 100 characters without control
  characters, sent to Plex escaped in the query string and never logged. ASP.NET Core leaves an encoded slash (`%2F`)
  in a route value, so the query is the raw target's last segment decoded exactly once ("AC/DC" works, a typed "%2F"
  stays as typed). The card shows a search box (`js/widgets/plex.js`) to exactly those the route lets in; an Admin
  switches it on and picks the group under *Search* on the Plex page, which writes those same keys (and
  `mediaSearchType` `plex` when none is set).
  `HomepageCompatRouteTests` calls the media server, PVR, download client, request, indexer and Donate routes as a guest,
  a user, an admin and the API key and checks the gate's envelopes (409 off, 401 below the item's group, 422 not set up)
  before anything reaches the app; each widget's own tests cover its answers. Routing ignores a trailing slash, so
  `jackett/download/` is `jackett/download`; `GET donate/` (no amount) is a checkout for the minimum, not the history.
- **Donation history** is matched only by the tag HomePort puts on each checkout it creates (`client_reference_id` and
  `metadata[homeport_donor]` = `homeport-<install>-<donor>`, plus `metadata[homeport_product]`). Both ids are random: the
  donor id is `Users.DonorId`, made on a person's first donation and cleared by the importer when it gives the row to
  someone new; the install id is in the settings section `homepage.donate.install`. Never the user id or the email.
`Homepage/Widgets/UptimeKuma/` is a small complete example; the homepage tests use their own widgets
(`tests/HomePort.Tests/HomepageTestWidgets.cs`).

### Calendar events

Apps that have a calendar (Sonarr, Radarr and Lidarr in `Homepage/Widgets/Arr/`; CouchPotato, SickRage and Trakt, whose
upcoming cards share `Homepage/Widgets/Upcoming/`) turn it into
`CalendarEvent`s, one shape for every source, so a calendar can merge them by concatenating and sorting. It's what
`/api/v2/homepage/<app>/calendar` returns as `data`:

```json
{ "source": "sonarr", "kind": "episode", "id": "sonarr-0-123", "title": "Show", "subtitle": "S01E02 · Episode title",
  "start": "2026-12-18T01:00:00Z", "allDay": false, "hasFile": false, "monitored": true, "releaseType": null }
```

| Field | Meaning |
| --- | --- |
| `source` | The app (`sonarr`, `radarr`, `lidarr`, `couchpotato`, `sickrage`, `trakt`), or `ical` for an iCal feed. |
| `kind` | `episode`, `movie`, `album` or `event` (iCal). |
| `id` | Unique across apps and servers: `<source>-<server index>-<app's id>`, plus `-<releaseType>` for movies (Trakt: `trakt-0-e<episode id>` or `trakt-0-m<movie id>`); iCal: `ical-<feed index>-<hash of UID and start>`. |
| `title`, `subtitle` | The main line (series, movie with year, artist) and the second one (episode code and title, release type, album), or null. |
| `start` | A UTC time (`2026-12-18T01:00:00Z`), or a date (`2026-12-18`) when `allDay`. |
| `allDay` | The app only knows the day (movie and album releases, SickRage episodes, Trakt movies). |
| `hasFile`, `monitored` | Already downloaded; the app is looking out for it. |
| `releaseType` | Movies: `cinema`, `digital` or `physical` (one event each, as Radarr's settings choose; CouchPotato gives `cinema` and `physical`); else null. |
| `end` | iCal events that last only: when they end, exclusive, in the same form as `start`. Left out otherwise. |

The window is the `homepage.calendar` section (`pastDays`, `futureDays`: Organizr's `calendarStart` and `calendarEnd`),
whole days in HomePort's time zone (`TimeProvider.LocalTimeZone`, the container's `TZ`); `CalendarWindow` works it out
and `CalendarEvent.StartsAt(zone)` / `Day(zone)` sort and group events in that zone. A merged calendar widget calls
`ArrSource.CalendarAsync(services, ArrApp.Sonarr, ct)` (and Radarr, Lidarr) for each source whose own gate passes,
concatenates the `Items` and sorts by `StartsAt`. Reads are shared and cached per app (`ArrFeed`), so that costs the
apps nothing extra.

The other sources plug in without the calendar knowing them: each registers a `CalendarFeed` (`Homepage/Widgets/Upcoming/CalendarFeed.cs`:
`Type`, `Label`, `ReadAsync(context)`) in its widget's `AddServices`. A merged calendar takes
`services.GetServices<CalendarFeed>()`, runs each feed's own card gate (`HomepageGate.CheckAsync(http, widgets.Find(feed.Type), callerGroupId)`)
and calls `ReadAsync` with the context that gate gave, so a feed only reads what its settings and group allow. The result is an
`ArrResult<CalendarEvent>` like `ArrSource.CalendarAsync`'s (per-server outcomes, the events in the feed's window). CouchPotato and
SickRage use the shared window; Trakt has its own (`homepage.trakt` `pastDays`/`futureDays`, Organizr's `calendarStartTrakt` and
`calendarEndTrakt`), so trim its events with `CalendarWindow.Contains`.

Trakt's account is linked once, by an admin, with OAuth's authorization code flow at `GET /api/v2/oauth/trakt` (the redirect URI to
register in the Trakt app; the settings page shows it). The page's **Link a Trakt account** button starts it, with a one-time ticket. The tokens are secrets (`homepage.trakt.accessToken`, `.refreshToken`);
`TraktTokenKeeper` renews them a day before they run out or when Trakt refuses them, one renewal at a time for the whole app (Trakt
replaces the refresh token each time), and the card says `failure: credentials` when Trakt won't renew them.

### Calendar card and iCal feeds

`Homepage/Widgets/Calendar/` is Organizr's calendar item (`calendar`, `homepageCalendarEnabled`/`Auth`): one card that
merges Sonarr, Radarr and Lidarr (through `ArrSource`), every other app's `CalendarFeed` (CouchPotato, SickRage, Trakt)
and the admin's iCal feeds, in the `homepage.calendar` window. Each app is only read for callers who pass that app's own
card gate, and an app feed's events (Trakt reads its own window) are trimmed to the calendar's; an app or feed that
fails, or throws, is that source's failure, never the whole card's: the grid stays and one line under it names the
failed sources with Retry ("Sonarr and Holidays didn't answer"; "Work needs a look in settings" for a refused key).
Only when every source fails does the card show its problem panel, `unavailable` (or `credentials`/`settings`) with
`failureNames`, the sources' labels, so it says "Sonarr and Holidays didn't answer." Labels are app names and the
admin's feed names, never a feed's address. Any set-up app counts as a source when
the calendar decides whether it's set up. Settings (`CalendarSettings`, merged into the section the *arr pages share):
`defaultView` (`month`, `week`, `agenda`; Organizr's FullCalendar names are mapped), `firstDay` (0 Sunday), `timeFormat`
(`h(:mm)t` and the other moment-style tokens in `CalendarTimeFormat`), `limit` (the events nearest today are kept),
`refreshMs`, a colour per app (labels and defaults in `CalendarColors.Apps`), and per feed a name, colour and group
(`icalFeeds`, by position). The feed addresses are the secret `homepage.calendar.ical` (comma separated, as Organizr's
`calendariCal`), since a private calendar address carries its own key: they're write-only on *Admin > Homepage >
Calendar* (only the host is shown) and never logged. Only admins add, remove or re-address feeds or change their
certificate options; co-admins change the rest.

- **Routes.** `GET /homepage/data/calendar` is the card. `GET /api/v2/homepage/calendar` (every source, behind the same
  gates) and `GET /api/v2/homepage/ical/calendar` (feeds only; 422 `calendariCal was not supplied` without one) answer a
  sorted list of `CalendarEvent`s; 409 or 500 `Calendar connection error` when no source could be read.
- **Fetching.** One GET per feed through the `ical` integration client (HomePort's User-Agent, no cookies, the feeds'
  certificate switches), 10 seconds at most (or the integrations' timeout when shorter), 2 MB at most, up to 3
  redirects on the same host (http to https allowed), in a service scope of its own. `webcal://` means https; a user
  name and password in the address go as basic authentication. Each feed's events for the window are shared by every
  viewer (`IcalFeedCache`) for 5 minutes (a failure for 1), keyed by the address hash, certificate options and window.
- **What's read** (`IcalReader`, `IcalRule`, `IcalZones`, `IcalCalendar`, RFC 5545):
  - VEVENT `DTSTART`, `DTEND` or `DURATION` (its days are calendar days, so a `P1D` event keeps its time of day across a
    clock change), `SUMMARY`, `LOCATION`, `UID` (kept whole; one over 1,000 characters is replaced by its hash),
    `STATUS:CANCELLED` (left out), `CLASS:PRIVATE`/`CONFIDENTIAL` (shown as "Busy" without a location), `RDATE` (one
    repeating an instance is shown once), `EXDATE` and `RECURRENCE-ID` (changed or cancelled instances; an exception
    keeps the id of the instance it replaces, and one without `DTSTART` starts there). Lengths aren't capped: the API
    reports an event's real end and a long event overlaps the window it reaches into; only the card caps how many days
    it draws.
  - `RRULE`: `FREQ` DAILY/WEEKLY/MONTHLY/YEARLY with `INTERVAL`, `COUNT`, `UNTIL`, `BYDAY` (ordinals within a month),
    `BYMONTHDAY` (with WEEKLY too, as a filter on every day of the week), `BYMONTH`, `WKST`. Anything else (`BYSETPOS`,
    `BYWEEKNO`, `BYYEARDAY`, `BYHOUR`..., HOURLY and finer), a `COUNT` or `INTERVAL` that can't be read, or a `BY` list
    longer than a rule can need (53 days, 31 month days, 12 months; repeats are dropped) shows only the first instance.
    A repeat in a time the clocks skip is left out and doesn't count towards `COUNT`.
  - Times: all-day dates, UTC, `TZID` (a system zone by IANA or Windows name, or the last three or two parts of a
    Mozilla-style id; else the feed's own `VTIMEZONE`) and floating times (`X-WR-TIMEZONE`, the feed's own zone of that
    name first, else HomePort's zone). An explicit time the clocks skip is read with the offset from before the change,
    so it lands as far past the change as it is past its start (30 minutes on Lord Howe Island).
  - `VTIMEZONE`: up to 100 `STANDARD`/`DAYLIGHT` parts with 100 `RDATE`s each (more mark the feed partial); yearly rules
    honour `INTERVAL`, `COUNT` (the changes that happen, from the part's start: a 29 February rule with `COUNT=2`
    changes in 2024 and 2028) and `UNTIL`. A `TZOFFSETTO` beyond ±14 hours leaves that part out and marks the feed
    partial; a `TZOFFSETFROM` that far (the local mean times old histories start with) is brought within range. Fixed
    changes are sorted once; yearly rules are worked out for the window's years and one either side, and exactly for an
    event's instances, their ends and its `RDATE`s whatever their year (a long event can start years before the window).
    An `EXDATE` or `RECURRENCE-ID` on the event's own clock is matched by wall-clock time, and every one by the exact
    moment too (so an `RDATE` written in UTC can't bring back an instance taken out).
  - Bounds, so a hostile feed can't tie up the server: 10,000 VEVENTs per feed (more mark it partial), 10,000 periods per
    rule, a rule stops after 1,000 empty periods in a row once 8 years have passed without a day (leap days still
    work), and a `COUNT` that would take more than 20,000 steps to reach the window shows only its first instance (the
    feed is partial unless the rule plainly ended before the window). One budget of 500,000 steps per feed covers rule
    periods (each costs what building its candidate days does), candidate days, events, exception dates, system zone
    lookups (250 each, once per `TZID`) and the feed's own zones, with 5,000 events at most; after that it stops and the
    card says the feed is too big to show in full. The expansion checks the fetch's cancellation as it goes, and the
    settings page's test stops after 30 seconds. Lines it can't read are skipped.
- **Card.** `js/widgets/calendar.js` draws month (a keyboard grid: arrows, Home/End, Page Up/Down; the chosen day's
  events listed below it; titles in the cells once the card is 600px wide), week and agenda views from the card's
  JSON (days and times worked out on the server, in HomePort's zone; an overnight event shows "from 11p" and
  "until 1a", a stretch of days ending at midnight no "until" on its last day). Rendering is bounded: the agenda lists
  an event once, on its first day from today, with its whole span ("Fri 18 Dec – Sun 20 Dec", "11p – Sat 19 Dec 1a"; one still going names its start day too, "Fri 18 Dec 11p – Sun 20 Dec 1a"),
  150 rows at a time with "Show more" (offered only when something is left; it moves focus to the first new row); a
  day in the month or week view shows what the event is that day, 40 rows and "and N more". Phones start in the agenda; each browser remembers the last view chosen
  (`localStorage` `homeport.calendar.view`). Every event names its source in text beside its colour, and the palette
  (`CalendarColors`) keeps 3:1 against the card in both themes.

### Plugins

Bookmarks (`Bookmarks/`) and Speed test (`Plugins/Speedtest/`) are described above. Chat, HealthChecks, Invites and
ShuckStop live in `Plugins/<Name>/` (admin docs: [plugins.md](plugins.md)), registered by `Plugins/PluginsSetup.cs`;
their Organizr routes are mapped from `Compat/PluginsCompatEndpoints.cs`, which also lists them.

- Each has a settings class with `ReadAsync` (an unreadable section reads as off), an admin page under *Plugins* and
  `PluginCompat.RequirePlugin` on its Organizr routes (off: the default envelope, as Bookmarks). Settings forms for
  `GET /api/v2/plugins/<name>/settings` are built with `PluginCompat.Form`.
- Outside requests (HealthChecks, ShuckStop) go through the typed client `PluginHttp`, whose handler comes from
  `PluginNetwork`: the frame check's connection rules (no loopback, link-local, multicast or metadata addresses, on the
  address dialled), no redirects, no cookies or proxy. Tests replace `PluginNetwork` with a stub
  (`tests/HomePort.Tests/Plugins/StubPluginNetwork.cs`).
- Scheduled runs: `PluginScheduler` (a hosted service) reads the cron settings every 30 seconds and runs what's due
  (`CronPlan`, the avatar refresh's `CronExpression`); `PluginRuns` keeps it to one run per plugin, whoever starts it.
  It also deletes chat messages past the retention once a day.
- The chat's live updates are server-sent events from `ChatHub` (in memory, bounded); its text is only ever set as
  text in `wwwroot/js/chat.js`.

### Database changes and migrations

**Only the coordinator adds migrations.** Feature branches that need a schema change must not add or edit files in
`src/HomePort.Data/Migrations/`. Describe the change in the pull request instead (tables, columns, types, indexes,
defaults, why), and the coordinator folds it into one migration. This keeps parallel branches from producing
conflicting migrations. The coordinator runs:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/HomePort.Data --startup-project src/HomePort.Data
```

At startup, `DatabaseSetup` copies an existing database to `<DataPath>/backups/homeport-<yyyyMMddHHmmss>.db` before
it applies pending migrations.

### Backup and restore

`Backups/` ([backup.md](backup.md)): the *Backup & restore* admin page (`Components/Admin/BackupsPage.razor`, Admins
only) calls `BackupsAdmin`, which checks the caller is still an Admin and audits each step (`database.*`). Copies of
the database go through `Compat/DatabaseBackups.cs` (with a `BackupNote` beside each); encrypted exports are
`BackupExport` + `BackupArchive` (a gzip tar inside `BackupCrypto`'s chunked AES-256-GCM). A restore is opened and
previewed (`RestoreChecks.OpenAsync`), rehearsed on a throwaway copy (`RestoreChecks.RehearseAsync`) and staged
(`PendingRestore.Stage`); `app.ApplyPendingRestoreAsync()` in Program.cs swaps it in before the migrations, so a live
database is never replaced. A new table that holds sign-ins or one-time links (anything that must not come back from
an old copy) goes in `PendingRestore.ClearedTables`; a new folder of uploads under the data folder goes in
`BackupArchive.FileFolders`, or exports leave it out.

### Certificates

`Certificates/` ([certificates.md](certificates.md)) holds the certificates HomePort serves on [its own HTTPS](#https).

- `CertificatesAdmin` makes every change: an Admin on the page, confirmed with `FreshCode`, never a token. The `certificates`
  settings section (`CertificateSettings`) holds only public facts.
- `CertificateFiles` is the only code that reads or writes private keys, in `<DataPath>/tls/`. File names are made there;
  an id someone typed is never part of a path. Don't add `tls` to `BackupArchive.FileFolders`: a test checks it stays out.
- `CertificateReader` reads uploads. It limits sizes, counts and passphrase rounds before decoding, and answers with its own
  sentences, never an exception's text.
- `CertificateUploads` lets one upload be read at a time, and an upload has one passphrase at most.
- Changes run one after the other (`AdminWrite` takes the database's write lock first), and each takes what the page showed
  (`StoredCertificate.Version`), so an out-of-date page is refused instead of deleting a newer key.
- `CertificateChooser` has the rules for which certificate a name uses.
- A change that lets go of a key puts its file in `CertificateSettings.Discard` in the same save, and its caller runs
  `CertificateHousekeeping.RunAsync` after the commit, which deletes it. A crash in between only delays that to the next
  start.

### HTTPS

`Https/` ([https.md](https.md)) opens HomePort's own HTTPS port and a plain http port beside it, off by default.

- They're Kestrel endpoints in a configuration source of their own (`EdgeEndpoints`), added once HomePort has started. Any
  endpoint that's there at startup would take the place of `ASPNETCORE_URLS` and `ASPNETCORE_HTTP_PORTS`. So don't add one in
  code or in `Kestrel:Endpoints`.
- Nothing about them may keep HomePort from starting or its http port from working. Kestrel doesn't report a port it couldn't
  open, so `EdgeListeners` connects to it and looks whether that arrives.
- `EdgeRequests` is the first middleware. A request on these ports has its forwarded headers dropped and the connection's
  own address, or **none** when `HostNetworks` says it can't be a visitor's. So code that reads `RemoteIpAddress` must take
  `null` as "unknown", never as "this machine". `EdgeRequests.Is(http)` tells the two doors apart.
- Tests set `Address` to `127.0.0.1`, so nothing listens on other addresses, and `HostNetworks.Read` to made-up networks.

## Secrets

- Never commit secrets, tokens, real user data or anything from a real Organizr install, not even in tests.
- Integration keys and tokens go through `SecretStore` (Data Protection, purpose `HomePort.Secrets`). A setting can
  instead hold `file:/run/secrets/<name>`; `SecretStore.ResolveAsync` then reads that file and nothing is stored.
  `SecretFileRule` decides which files count (one folder, `HomePort__SecretFileFolder`). A new setting that takes one
  asks `ProblemWithChange(saved, submitted)` before it saves and puts `<SecretFileNote>` under its field; never open the
  path yourself. Tests put their files in `HomePortFactory.SecretFilesPath`.
- Name a feature's secrets `<section>.<name>` after its settings section, for example `ldap.bindPassword` or
  `plex.token`.
- Secret fields are write-only in the UI and API: they can be replaced, never read back. Show `***Secure***`
  (`SecretStore.Masked`) when a value is stored. When a form or API call sends `***Secure***` back (spaces around it
  ignored), keep the stored value; an empty string clears it; anything else replaces it. `SecretStore.ApplyAsync(name, submitted)`
  does exactly that; decide "keep the stored secret" (and "type it again for a new URL") with `SecretStore.KeepsStored`,
  never with your own comparison, so the check and the save always agree.
- `ApplyAsync` takes the spaces and line breaks off the ends of keys, tokens and client secrets, which come along when
  they're pasted. It goes by the name, so end it in `apiKey`, `token` or `clientSecret`. Passwords stay as typed, since a
  space can be part of one. Check or compare a typed value after `SecretStore.Cleaned(name, value)`, as it will be stored.
- A stored credential only stays with the address it was saved for (`Settings/CredentialBindings`): a change to the URL
  (the directory's servers, an OIDC discovery URL or tenant) or weaker TLS needs it typed again or cleared. The config
  API, the importer and the settings pages all apply it; a page compares its form with the stored settings using
  `CredentialBindings.NeedsSecretsAgain(section, stored, form)` and says why before the save is refused.
- Never log a secret value, never put one in an exception message, an audit entry, an export or a diagnostics page.
- The Data Protection keys in `<DataPath>/keys` are what make the stored secrets readable. Back them up with the
  database; without them every stored secret has to be entered again. Encrypted exports can carry them inside the
  encryption ([backup.md](backup.md)).

## Clean room

If you write HomePort code, don't read Organizr's source code or website. Work from `docs/spec/`, public docs of the
apps HomePort integrates with, and black-box tests. See [CONTRIBUTING.md](../CONTRIBUTING.md).
