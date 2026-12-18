# Developing HomePort

How to build, run and test HomePort, and the conventions every feature follows. Read
[CONTRIBUTING.md](../CONTRIBUTING.md) (clean-room rules) and [design.md](design.md) first.

## Build, run, test

Requires the .NET 11 SDK (see `global.json`). Docker is only needed for the image and the parity tests.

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

### Bootstrap settings

Read from the `HomePort` configuration section, so environment variables are `HomePort__<Name>`. Everything else is
edited in the UI and stored in the database.

| Setting | Default | Meaning |
| --- | --- | --- |
| `DataPath` | `/config` in the image, else `App_Data` under the content root | Database, `keys/` (mode 700) and `backups/`. |
| `TrustedProxyNetworks__0..n` | loopback only (`127.0.0.0/8`, `::1`) | Only these may set `X-Forwarded-For/-Proto/-Host`. |
| `PublicUrl` | empty | Absolute URL people use, for links HomePort builds for others. |
| `CookieDomain` | empty (host-only) | Set `.example.com` to share the session, and the Organizr-compatible `organizr_token_<uuid>` cookie the nginx gate reads, with sibling subdomains. Never derived automatically; the sign-in settings page suggests a value. |
| `FrameAncestors__0..n` | empty (HomePort only) | Origins allowed to frame HomePort. |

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
  `Sessions.StartAsync(...)`; sign-out calls `Sessions.EndAsync(...)`.
- Code that changes a user's password, locks or disables the account, or changes two-factor sign-in calls
  `user.RotateSecurityStamp()` (`UserRules.RevokeSessionsAsync` does it for "sign out everywhere"). A pending
  two-factor challenge is void once the stamp changed.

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
or log it, and keep secrets out of exception messages.

Every request is authenticated by the HomePort cookie or, failing that, the Organizr-compatible
`organizr_token_<uuid>` cookie (`Auth/CompatAuthenticationHandler.cs`), so `CurrentUser.From` works the same for
both. A feature that protects other hosts (a gate) lists them with `builder.SignInReturnHosts().Add(...)` so the
sign-in page may send people back there (`?rd=`); any other host is refused.

### UI

- Everyday pages (`Components/Portal/`) are static server-rendered HTML in `PortalLayout`. No live connection.
- Admin pages (`Components/Admin/`) use MudBlazor in `AdminLayout` and declare `@rendermode InteractiveServer`.
- **Add an admin page = add the attribute, never edit AdminLayout.** The admin menu is built from the pages
  themselves:

  ```razor
  @page "/admin/tabs"
  @rendermode InteractiveServer
  @attribute [RequireGroup(GroupLevels.CoAdmin)]
  @attribute [AdminNav("Tabs", Icon = Icons.Material.Filled.Tab, Group = "Portal", Order = 10)]
  ```

  Links without a `Group` come first; groups sort by their lowest `Order`, links inside by `Order` then title. Pages
  whose route has parameters aren't listed, and links the caller's group can't open are hidden.
- Colors and fonts are CSS variables in `wwwroot/app.css`; `HomePortTheme.cs` mirrors them for MudBlazor.
- The tab shell is `Components/Portal/Home.razor` (`/`, `/tab/{name}` and `/#<name>`) in `PortalLayout`; the rules
  behind it (visibility, URL variables, icon references) live in `Tabs/`. `wwwroot/js/portal.js` switches panes
  without reloading iframes and stores the light/dark choice in the `homeport_theme` cookie. Tab icons are image URLs,
  uploads in `<DataPath>/images/tabs` (served at `/images/tabs/<file>`) or dashboard-icons names such as `plex`.

### Organizr-compatible routes

- They live in `HomePort.Web/Compat/`, one file per area (`AuthCompatEndpoints.cs`, `TabsCompatEndpoints.cs`, ...),
  each with a `Map<Area>Compat(this RouteGroupBuilder api)` that `CompatEndpoints.MapCompatEndpoints` calls. The group
  is already mapped at `/api/v2`, with a fallback that answers any unmatched `/api/v2/...` request (any method) with
  Organizr's 404 "Endpoint Not Found or Defined" envelope. Other `/api` paths get bare status codes.
- Answer through `OrganizrResponse` (the envelope from docs/spec/api/index.md) and guard with
  `.RequireCompatGroup(level)`, which answers Organizr's 401 "Not Authorized" envelope.
- Implement only from `docs/spec/`. If the spec doesn't say, ask for it to be extended; don't go looking.

### Settings

Each feature owns a plain settings class (for example `LdapSettings`) and stores it as one JSON section through
`SettingsStore` (System.Text.Json, web defaults, so property names are camelCase and unknown properties are ignored):

```csharp
var ldap = await settings.GetAsync<LdapSettings>("ldap", ct);   // new LdapSettings() if never saved
await settings.SaveAsync("ldap", ldap, ct);
```

Give properties sensible defaults; a missing section returns `new T()`. **Secrets never go in settings classes**; see
the naming rule under [Secrets](#secrets).

### Audit log

Record who did what in `AuditLog` (`AuditEntry`), in the same `SaveChanges` (and transaction) as the change itself:

- Changes made by a signed-in caller or the API key: `AdminAudit.Add(db, caller, time, action, detail)`
  (`Admin/AdminAudit.cs`). It stamps the time and caller and caps the detail at 2000 characters. Other writers (sign-in,
  the importer, background jobs) add an `AuditEntry` with the same fields; `UserId` and `Username` are null for
  anonymous or system actions.
- `Action` is a short lower-case dotted key, `<area>.<verb>`: `signin.ok`, `user.update`, `tab.reorder`, `oidc.link`,
  `import.organizr`, `audit.export`. The area is the prefix the audit page filters on, so reuse an existing one.
- Entries have no result column. An action that records a refusal or a failure **ends in** `failed`, `refused`,
  `denied`, `rejected`, `collision`, `unreadable`, `error` or `blocked` (`signin.failed`, `signin.directory-refused`);
  anything else counts as a success (`Admin/Audit/AuditOutcomes.cs`).
- `Detail` names what changed (`User 5 'bob': email, password`), never a value that could be a secret: no passwords,
  tokens, keys, cookies or URLs with credentials. Don't name an account from what someone typed at sign-in either (a
  mistyped user name is sometimes a password). The audit page and its CSV export also mask values that look like
  secrets, but that is only a safety net.

The audit log is at `/admin/audit` (Admin and Co-Admin; only admins export CSV or change retention). The `audit`
settings section holds `retentionDays` (default 365, 0 keeps everything); a background job deletes older entries daily
in small batches and leaves an `audit.prune` entry.

### Integrations

One folder per app in `HomePort.Integrations`, written from that app's public API docs. Register the client from the
feature's `<Feature>Setup`. See `src/HomePort.Integrations/README.md`.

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

## Secrets

- Never commit secrets, tokens, real user data or anything from a real Organizr install, not even in tests.
- Integration keys and tokens go through `SecretStore` (Data Protection, purpose `HomePort.Secrets`). A setting can
  instead hold `file:/run/secrets/<name>`; `SecretStore.ResolveAsync` then reads that file and nothing is stored.
- Name a feature's secrets `<section>.<name>` after its settings section, for example `ldap.bindPassword` or
  `plex.token`.
- Secret fields are write-only in the UI and API: they can be replaced, never read back. Show `***Secure***`
  (`SecretStore.Masked`) when a value is stored. When a form or API call sends `***Secure***` back, keep the stored
  value; an empty string clears it; anything else replaces it. `SecretStore.ApplyAsync(name, submitted)` does exactly
  that.
- Never log a secret value, never put one in an exception message, an audit entry, an export or a diagnostics page.
- The Data Protection keys in `<DataPath>/keys` are what make the stored secrets readable. Back them up with the
  database; without them every stored secret has to be entered again.

## Clean room

If you write HomePort code, don't read Organizr's source code or website. Work from `docs/spec/`, public docs of the
apps HomePort integrates with, and black-box tests. See [CONTRIBUTING.md](../CONTRIBUTING.md).
