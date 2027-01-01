# Parity tests

`tests/HomePort.Parity` sends the same HTTP requests to HomePort and to throwaway Organizr containers and compares what
comes back. The cases are the black-box list in [spec/compatibility.md §E](spec/compatibility.md#e-black-box-parity-tests).

They are **not part of the default CI run**. Every parity case uses `[ParityFact]`, which skips unless
`HOMEPORT_PARITY=1` is set, so `dotnet test --solution HomePort.slnx` (and CI) only runs the harness's own unit tests
(the comparison logic, cookie parsing, the `config.php` writer), which need no Docker.

## Running locally

You need Docker with BuildKit (Docker Desktop or Engine 23+), network access to GitHub and Docker Hub, and the .NET SDK.

```powershell
$env:HOMEPORT_PARITY = "1"
dotnet test --project tests/HomePort.Parity -c Release
```

```bash
HOMEPORT_PARITY=1 dotnet test --project tests/HomePort.Parity -c Release
```

One case or class: add `--filter-method "*Case13*"` or `--filter-class "*ForwardAuthCases"`.

The first run builds the fork image (a minute or two); later runs reuse it and take about half a minute.

| Variable | Meaning |
| --- | --- |
| `HOMEPORT_PARITY=1` | Run the parity cases. Anything else skips them. |
| `HOMEPORT_PARITY_UPSTREAM_IMAGE` | Upstream image to use, default `organizr/organizr:latest`. Also the base of the fork image. |
| `HOMEPORT_PARITY_CANDIDATE=upstream` | Self-check: the upstream container takes HomePort's place, see below. |

## What a run does

1. **Removes leftovers** from earlier runs on this host that were killed: containers labelled `homeport.parity` whose
   owner label names this machine and boot, and a test process (id and start time, so a reused id doesn't count) that
   no longer runs. The boot is Linux's `boot_id` plus the PID namespace (process ids only mean something inside one),
   macOS's `kern.boottime`, or on Windows the boot time from the uptime counter, within a minute. If it can't be read,
   nothing is swept. Containers started from other hosts or users of the same Docker engine are never touched, and
   neither is anything else. Leftovers from before a reboot need the manual command in step 6.
2. **Starts two Organizr containers**, published on `127.0.0.1` only, on a port Docker picks (the harness refuses 8091,
   the owner's dev container, and never talks to the NAS):
   - **Fork**: The owner's fork at the commit the spec pins, `2853c1385ac6cc0532756faa0af5b47e34636866`. The fork has no
     Dockerfile of its own; it runs on the official image with its own code. The harness builds
     `homeport-parity/organizr-fork:2853c13` with BuildKit's `ADD https://github.com/joshlove007/Organizr.git#<commit>`,
     so the tree comes straight from the Git URL, and swaps it into the web root before installing. Nobody reads it
     (clean room, see [CONTRIBUTING.md](../CONTRIBUTING.md)). `docker rmi homeport-parity/organizr-fork:2853c13` forces
     a rebuild.
   - **Upstream**: the official `organizr/organizr` image.
3. **Installs both** with the same fake data. The spec doesn't document the setup wizard's request, so the harness
   writes `config.php` and the tables from [spec/data-model.md](spec/data-model.md) (§2, §5) with what a fresh install
   holds (built-in groups, "Unsorted", the Settings and Homepage tabs), then adds everything else through the API with
   the API key: a custom group, a category, the users and the tabs.
4. **Starts HomePort in memory** (`WebApplicationFactory`, production settings, its own data folder under the test
   output) and writes the same data into its database the way the importer stores an install ([import.md](import.md)):
   the `compat` settings section's `uuid`, the `compat.organizrHash` and `compat.apiKey` secrets, then groups (the
   built-in ones get the install's names, images and default flag), categories, users and tabs. Requests reach it from
   `127.0.0.1`, like a reverse proxy on the same host.
5. **Runs the cases one at a time.** Organizr rewrites `config.php` on every settings save, so parallel cases would
   read it half-written.
6. **Removes the containers** when the run ends, also when start-up or a case fails. A process-exit hook covers
   Ctrl+C, and step 1 of the next run covers a killed process. By hand:
   `docker rm -f $(docker ps -aq --filter label=homeport.parity)`.

### Fake data

Generated per run, never real: install `uuid`, `organizrHash` and the 20-character API key are random, and so are the
passwords. Users follow compatibility.md §E.

| User | Group | Id |
| --- | --- | --- |
| `admin` | 0 Admin | 1 |
| `alice` | 4 User | 2 |
| `bob` | 1 Co-Admin | 3 |

Groups 0-4 and 999 plus `Family` (5). Categories `Unsorted` (0) and `Streaming` (1). Tabs: `Settings` and `Homepage`
(built in), then `Movies` (group 2), `Photos` (4), `Welcome` (999, new window), `Toolbox` (0) and `Archive` (disabled).

## How answers are compared

`ParityComparer` reports every difference that no documented divergence explains:

- **Status code** and **content type** (media type only; `application/json; charset=UTF-8` equals
  `application/json;charset=UTF-8`).
- **Envelope**: `response.result`, and `response.message` unless a case sets `CompareMessage = false`. Most messages
  are in the spec, so they are compared by default.
- **JSON shape**: the same property names with the same kind of value, recursively. Values aren't compared (ids,
  times, tokens differ) except the paths a case lists in `SameValues`. JSON `null` matches anything. Arrays compare
  their first elements when both have one; an array empty on only one side is a difference. Values of the same JSON kind always match (two strings, whatever they hold); across kinds,
  numbers, numeric strings and booleans are compatible, because Organizr returns 0/1 columns as stored
  ([spec/api/tabs.md](spec/api/tabs.md), "Value encoding notes").
- **Secrets**: HomePort's body must never hold a `password`, `plex_token` or similar field, a bcrypt or ASP.NET Core
  Identity hash, or a `google::` 2FA secret, anywhere. This is checked on every comparison; no divergence relaxes it
  (`§9.2` only lets the *baseline* have those fields).
- **Headers** a case lists in `SameHeaders` (for example `X-Organizr-User`), by value.
- **Cookies**: names, and for each name the distinct variants: set or deleted, domain (the request's own host counts as
  "request host"), path (a cookie without one gets the browser's default, the request path's directory, so after
  `/api/v2/login` it is `/api/v2`, not `/`), `HttpOnly` (not for deletions, which remove the cookie whatever its
  flags), `Secure` (deletions too: a browser drops a `Secure` deletion sent over plain HTTP), `SameSite` (not for
  deletions either; where a divergence allows a stricter cookie, only `Lax` or
  `Strict` count as stricter than none, never `None`), and lifetime to within five minutes. Organizr sends each
  cookie twice (parent domain and host); when both are the same only one variant counts.

When HomePort answers a route with its catch-all 404 ("Endpoint Not Found or Defined") and the baseline doesn't, the
case is **skipped** with "HomePort doesn't answer ... yet". So each case starts running by itself the day its feature
lands; nobody has to remove a `Skip`. Sign-in works the same way: a case that signs in skips until HomePort answers
`POST /api/v2/login` and issues an `organizr_token_...` cookie; one under any name but `organizr_token_<install uuid>`
fails. Whether HomePort accepts the install's API key is decided once per run: `GET /api/v2/auth/0` must answer 200 with
the `Token` header and 401 without it. Until it does, every case sent with the API key skips; once it does, a 401 to
the key is an ordinary failure.

### Documented divergences

`KnownDivergences` is the allow-list. Each entry names the spec section that documents it. These apply to every
comparison:

| Id | Spec | What it allows |
| --- | --- | --- |
| `no-exceptions` | api/index.md, Response envelope | The baseline may send `response.exceptions`; HomePort sending it is always a failure (it leaks file paths). |
| `no-php-session` | api/auth.md, OIDC | The `PHPSESSID` cookie isn't compared. |
| `no-user-uuid-cookie` | compatibility.md §A.10, §C | The `organizr_user_uuid` cookie isn't compared. |
| `own-session-cookie` | design.md, Authentication and sessions | HomePort's `homeport_session` and antiforgery cookies aren't compared. |
| `sso-no-redirect-flag` | auth-and-sso.md §6.3, §6.4 | The `homeport_sso_noredirect` flag HomePort sets at sign-out (so SSO auto-redirect doesn't sign straight back in) and its `homeport_sso_choose` and `homeport_sso_choose_other` cookies (so SHIP shows who's signing in) aren't compared. |

Cases opt into these:

| Id | Spec | What it allows |
| --- | --- | --- |
| `§9.1` ... `§9.10` | auth-and-sso.md §9 | One entry per deliberate security divergence (§9.14 and §9.18 need none; §9.15, §9.16 and §9.17 are `speedtest-access`, `csrf-instead-of-form-key` and `sso-urls-for-allowed-callers` below). `§9.2` lets HomePort leave out `password` and `plex_token`; `§9.10` lets it mark `organizr_token_<uuid>` and `lockout` (not script-readable, §4.2) HttpOnly/Secure/SameSite where Organizr doesn't. The others relax nothing: the case asserts HomePort's documented behaviour itself. |
| `explicit-cookie-domain` | auth-and-sso.md §9.10, development.md (`CookieDomain`) | HomePort never derives the parent domain; without `HomePort__CookieDomain` its compat and SSO cookies are host-only, so their domain isn't compared. |
| `status-host-details` | api/misc.md | HomePort may leave out `php`, `php_user`, `userConfigPath` and the PHP extension lists `dependenciesActive`/`dependenciesInactive`. |
| `later-features` | features.md, import.md (The config API) | `/launch` may leave out `settings.homepage.refresh`/`order` keys and `plugins` keys of features HomePort doesn't have; `/plugins` may list only Bookmark and SpeedTest, and Bookmark's `api` (Organizr's settings form route, which HomePort doesn't have) isn't compared. Members both sides have still are. |
| `sso-urls-for-allowed-callers` | auth-and-sso.md §9.17, api/misc.md | `/launch` sends `settings.sso.<app>.url`/`api` (and Jellyfin's `url`/`ssoUrl`) only to callers the SSO is on for, `false` to everyone else; Organizr sends them to every caller. Those values aren't compared. |
| `csrf-instead-of-form-key` | auth-and-sso.md §9.16, api/index.md FK column, §E #30 | HomePort checks the browser's origin headers instead of a form key and may answer 401 or 403; the body isn't compared then (even when Organizr also answers 401), cookies still are. |
| `masked-config-secrets` | api/settings.md, §E #43 | HomePort returns `***Secure***` instead of ciphertext. |
| `no-forward-auth-cookies` | compatibility.md §A.10, §E #23 | Forward auth sets no cookies, so it doesn't delete a stale `organizr_token_<uuid>`; the case asserts HomePort sends none. |
| `speedtest-access` | auth-and-sso.md §9.15, api/plugins.md, Static test endpoints; §E #60 | Organizr serves the speed test files to anyone at `api/plugins/speedTest/misc/*.php`; HomePort's are at `/api/plugins/speedtest/*` and need the plugin on, a signed-in caller within `SPEEDTEST-Auth-include` and speedtest.js's `X-HomePort-Speedtest` header (`SpeedtestAccess.cs`). Relaxes nothing; case 60 asserts both. |

Add a divergence to `KnownDivergences` (with its spec section) rather than relaxing a single case. Besides ignoring
fields and cookies, a divergence can list JSON paths of objects where HomePort may have fewer members (`SubsetPaths`),
paths not compared at all (`IgnoredPaths`) and cookies whose domain isn't compared (`AnyDomainCookies`).

Cases that switch a module on (50, 56, 57, 60) do it through `PUT /api/v2/config` with the API key on HomePort and the
fork, wait until each reads the value back (Organizr's code cache), and switch it off again afterwards
(`ConfigSwitch`), so cases 51 and 58 still see it off. Case 56's bookmarks, bookmark category and Bookmarks tab
(`BookmarkSeed`) are removed again too.

## Results

Last run: 2026-12-18, fork `2853c13` against HomePort `main` plus the fixes on `test/parity-run`. **52 pass, 0 fail,
12 skipped** (placeholders below); 23 harness unit tests pass too. Rerun with the commands under
[Running locally](#running-locally); a single case with `--filter-method "*Case40*"`.

| Case | Result | Divergence (why HomePort differs) |
| --- | --- | --- |
| 1 ping | pass | |
| 2 status | pass | `status-host-details` |
| 3 unknown route | pass | |
| 4 wrong password | pass | |
| 5 lockout | pass | `§9.10`: the `lockout` cookie is HttpOnly and SameSite=Lax over HTTP |
| 6, 7, 8 sign-in cookie | pass | `§9.10`: session cookie always HttpOnly |
| 9, 10 LDAP | skipped | needs a throwaway directory |
| 11 JWT claims | pass | HomePort adds one claim, `sid` (development.md); the case allows exactly that one |
| 12 token/me | pass | |
| 13-17, 20-22 forward auth | pass | |
| 18, 19 allow/deny lists | pass | `§9.3` (loopback is a trusted proxy) |
| 23 stale cookie | pass | `§9.1`, `no-forward-auth-cookies` |
| 24 logout then gate | pass | `no-forward-auth-cookies` |
| 25, 26 launch | pass | `status-host-details`, `§9.2`, `later-features`, `sso-urls-for-allowed-callers` (§9.17) |
| 27, 29, 31-36, 38, 39, 41, 42, 44, 45 | pass | |
| 40 group with members | pass | none needed; HomePort also refuses deleting built-in groups 1-4 without members (§9.14), which no case covers |
| 28 tab editor | pass | `§9.2` |
| 30 POST without form key | pass | `csrf-instead-of-form-key` (§9.16) |
| 37 self-promotion | pass | `§9.6` |
| 43 masked password setting | pass | `masked-config-secrets` |
| 46-49 OIDC, Jellyfin | skipped | needs a mock IdP, Jellyfin, Seerr and a browser |
| 50 Plex streams above the item level | pass | |
| 51 disabled item | pass | |
| 52-55 Plex, Speedtest, UniFi, qBittorrent data | skipped | needs fake upstream services |
| 56 bookmark page | pass | |
| 57 bookmark colour | pass | |
| 58 bookmarks while disabled | pass | |
| 59 plugin list | pass | `later-features` |
| 60 speed test download | pass | `speedtest-access` (§9.15) |
| 61 Jellyfin plugin status | skipped | needs a throwaway Jellyfin |
| 62 cookie over HTTPS | pass | `§9.10` |
| 63 `.co.uk` cookie domain | pass | `§9.10`, `explicit-cookie-domain`: HomePort stays host-only and only suggests `.example.co.uk` |
| 64 IP blacklist page | skipped | Later feature |

What the first run on `main` found (11 failures) and how each was settled:

| Case | Kind | Outcome |
| --- | --- | --- |
| 12, 25 | HomePort | `tokenList[].id` is a number, as Organizr's row ids are (still derived from a hash of the session id). |
| 23 | HomePort | A stale `organizr_token_<uuid>` gives `X-Organizr-Email: guest@guest.com`, like `data.email` already did. |
| 24 | HomePort, harness, divergence | Logout deletes `komga_token` only when the browser sent it (as Organizr does); the comparer no longer compares `SameSite` on deletions; `homeport_sso_noredirect` is a documented HomePort flag. |
| 25, 26 | HomePort, divergence | `/launch` gained `categories[].count` and `tabs[].access_url`, Organizr's object shapes for `settings.sso.*` and `settings.homepage.{ombi,overseerr,jackett,prowlarr}`, `false` for empty URLs (and, per §9.17, for apps whose SSO isn't on for the caller) and a missing Referer, `[]` for no expiring secrets, and empty install details for non-admins. Keys of Later features stay out (`later-features`). |
| 40 | HomePort | Deleting a built-in group that has members answers "still has users assigned" first, as Organizr does; HomePort's own rules (built-in groups 1-4, §9.14, and the default group) come after. |
| 59 | HomePort, divergence | SpeedTest no longer sends `dbPrefix: null`; other plugins and Bookmark's settings route are `later-features`. |
| 5, 63 | divergence | `§9.10` (lockout cookie), `explicit-cookie-domain`. |
| 11 | harness | The case asked for exactly Organizr's claims; the spec lists the required ones and HomePort's `sid` is documented now. |
| 30 | harness | The forged request didn't look like a browser's; HomePort's CSRF check reads `Origin`/`Sec-Fetch-Site`, so the case now sends a cross-site request. |

## Case status

Implemented: 1-8, 11-45, 50, 51, 56-60, 62, 63. All of them run against HomePort now.

Placeholders, skipped with the reason in the code:

| Cases | Missing piece |
| --- | --- |
| 9, 10 | A throwaway LDAP directory in the harness. |
| 46-49 | A throwaway OpenID provider (and Jellyfin, Seerr, a browser for 47 and 49). |
| 52-55 | Fake Plex, Speedtest-Tracker, UniFi and qBittorrent services that both the Organizr container and HomePort can reach. |
| 61 | A throwaway Jellyfin. |
| 64 | The IP blacklist page (a Later feature). |

## Self-check

`HOMEPORT_PARITY_CANDIDATE=upstream` puts the upstream container where HomePort normally goes and runs every case
against the fork. It checks the harness and the cases' expectations against Organizr itself, without HomePort. Expected
failures: #5, #6 and #7 (over plain HTTP Organizr's session and lockout cookies aren't HttpOnly; HomePort's always
are, §9.10), #11 (no `sid` claim), #23 and #24 (Organizr deletes a stale session cookie on the forward-auth answer;
HomePort sets no cookies there), #25 and #26 (the fork adds `githubRepo`, `installType` and `oidcSecretExpiry` to
`settings.misc`), #43 (upstream returns ciphertext, the case expects HomePort's mask), #60 (Organizr has no
`/api/plugins/speedtest/garbage`) and #63 (Organizr sets the parent domain, the case expects HomePort's host-only
cookie).

## Observed while building the harness

Black-box notes for the spec owner (from the containers' answers, not their code):

- `GET /api/v2/users` answers `data` as a bare list of user rows, not `{"users": [...]}` as
  [spec/api/users-groups.md](spec/api/users-groups.md) says. The harness accepts both.
- After `PUT /api/v2/config`, reads keep returning the old values for about two seconds (PHP's code cache). Case 43
  waits for the new value.
- A fresh container answers `GET /api/v2/launch` with `version` before it is installed; the harness uses it as
  `configVersion`.
- `/api/v2/launch` **does** send `categories[].count` (the caller's visible tabs in that category) and
  `tabs[].access_url` (the tab's `url` for a local client without `url_local`), which
  [spec/api/misc.md](spec/api/misc.md) expected not to be emitted.
- `settings.misc.installedPlugins`, `docker`, `githubCommit` and `installType` are empty strings for everyone but
  admins; `settings.sso.{tautulli,overseerr,petio,ombi,komga}` are objects (`enabled`, `cookie`, `url`, and `api` where
  the app has a token), with `false` for an unset URL.
- `settings.sso.<app>.url` and `api` (and Jellyfin's `url`) are sent to every caller, guests included, whether or not
  that SSO is on.
- `GET /api/v2/logout` deletes `komga_token` only when the request carries it.
- `GET /api/v2/config/<flag>` reads a flag saved as `false` back as `null` or `""`.
- `GET /api/v2/homepage/plex/streams` needs `homepagePlexStreams` as well as `homepagePlexEnabled` before the level
  check, as [spec/api/homepage.md](spec/api/homepage.md) says; with only the item on it answers 409.
- In `/api/v2/plugins` only Bookmark has `dbPrefix`; SpeedTest leaves it out.
