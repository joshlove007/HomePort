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
   Josh's dev container, and never talks to the NAS):
   - **Fork**: Josh's fork at the commit the spec pins, `2853c1385ac6cc0532756faa0af5b47e34636866`. The fork has no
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
   the `compat` settings section's `uuid`, the `compat.organizrHash` and `compat.apiKey` secrets, then groups,
   categories, users and tabs. Requests reach it from `127.0.0.1`, like a reverse proxy on the same host.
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
  `/api/v2/login` it is `/api/v2`, not `/`), `HttpOnly` (not for deletions), `Secure`, `SameSite` (where a divergence allows a stricter cookie, only `Lax` or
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

Cases opt into these:

| Id | Spec | What it allows |
| --- | --- | --- |
| `§9.1` ... `§9.10` | auth-and-sso.md §9 | One entry per deliberate security divergence. `§9.2` lets HomePort leave out `password` and `plex_token`; `§9.10` lets it mark `organizr_token_<uuid>` HttpOnly/Secure/SameSite where Organizr doesn't. The others relax nothing: the case asserts HomePort's documented behaviour itself. |
| `status-host-details` | api/misc.md | HomePort may leave out `php`, `php_user`, `userConfigPath`. |
| `csrf-instead-of-form-key` | api/index.md FK column, §E #30 | HomePort may answer 401 or 403; the body isn't compared then (even when Organizr also answers 401), cookies still are. |
| `masked-config-secrets` | api/settings.md, §E #43 | HomePort returns `***Secure***` instead of ciphertext. |
| `no-forward-auth-cookies` | compatibility.md §A.10, §E #23 | Forward auth sets no cookies, so it doesn't delete a stale `organizr_token_<uuid>`; the case asserts HomePort sends none. |

Add a divergence to `KnownDivergences` (with its spec section) rather than relaxing a single case.

## Case status

Implemented (they run as soon as HomePort has the route): 1-8, 11-45, 51, 58, 59, 62, 63. Today only #3 (the
unknown-route envelope) runs against HomePort; the rest skip until their features land.

Placeholders, skipped with the reason in the code:

| Cases | Missing piece |
| --- | --- |
| 9, 10 | A throwaway LDAP directory in the harness. |
| 46-49 | A throwaway OpenID provider (and Jellyfin, Seerr, a browser for 47 and 49). |
| 50, 56, 57 | Turning a module on changes the answer of another case (51, 58); these need their own install. |
| 52-55 | Fake Plex, SpeedTest data, UniFi and qBittorrent services. |
| 60 | The SpeedTest plugin's static test endpoints on both sides. |
| 61 | A throwaway Jellyfin. |
| 64 | The IP blacklist page (a Later feature). |

## Self-check

`HOMEPORT_PARITY_CANDIDATE=upstream` puts the upstream container where HomePort normally goes and runs every case
against the fork. It checks the harness and the cases' expectations against Organizr itself, without HomePort. Expected
failures: #6 and #7 (over plain HTTP Organizr's session cookie isn't HttpOnly; HomePort's always is, §9.10), #25 and
#26 (the fork adds `githubRepo`, `installType` and `oidcSecretExpiry` to `settings.misc`), #43 (upstream returns
ciphertext, the case expects HomePort's mask) and #23 (Organizr deletes a stale session cookie on the forward-auth
answer; HomePort sets no cookies there).

## Observed while building the harness

Black-box notes for the spec owner (from the containers' answers, not their code):

- `GET /api/v2/users` answers `data` as a bare list of user rows, not `{"users": [...]}` as
  [spec/api/users-groups.md](spec/api/users-groups.md) says. The harness accepts both.
- After `PUT /api/v2/config`, reads keep returning the old values for about two seconds (PHP's code cache). Case 43
  waits for the new value.
- A fresh container answers `GET /api/v2/launch` with `version` before it is installed; the harness uses it as
  `configVersion`.
