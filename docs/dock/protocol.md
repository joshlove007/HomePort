# Dock protocol

| | |
|---|---|
| Document revision | **1.0.1** (clarifications of 1.0, see [Changes](#changes)) |
| Wire version | **1** |
| Status | Final text for version 1, 2026-12-21. Changes from here on are additive revisions (§4) |
| Licence | Apache-2.0 (this document, the schema and `dock.js`) |
| Files | `protocol.md` (this document), `dock-app.schema.json` (manifest schema), `example-dock-app.json`, `dock.js` (helper), `conformance.md` |
| Where it lives | In HomePort's `docs/dock/` while version 1 settles. It moves, unchanged, to a standalone repository (proposed: `joshlove007/dock-protocol`) when `dock.js` first ships. Every link inside this folder is relative, so the folder moves as a unit (§19) |
| Implementations | Host: HomePort. App: SHIP. Each records the wire version and document revision it implements in its own docs (SHIP in `docs/integration-contract.md`) |

The key words MUST, MUST NOT, SHOULD, SHOULD NOT, MAY and RECOMMENDED are used as in RFC 2119 and RFC 8174.
Sections 14 and 18, Changes and Appendix A are informative. Everything else is normative.

---

## 1. What it is

The Dock protocol lets a web app shown in an iframe tab of a portal (the **host**) feel like part of the portal. It's
small and data-only, and runs over `window.postMessage`.
- An app that implements the protocol is a **dockable app**.
- Once it's paired with a host and shown in one of the host's tabs, it's a **docked app**.

What people get:
- **One top bar**, the host's. The docked app draws no app bar of its own.
- **The app's sections live in the host's bar.** A flat list (for example "My profile · People · Admin"), with the
  current one highlighted.
- **One Ctrl+K.** The host's palette also lists the app's pages and search results under the tab's name. Ctrl+K pressed
  inside the app opens the host's palette.
- **One theme.** The host's light or dark mode applies inside the app, unless the app opts out.
- **Deep links and history.** The host's address reflects the app's page, so refresh, Back, Forward and bookmarks work.
- **Badges.** The app can flag its tab, for example "Recovery not set up".

An app can implement **any subset** of the capabilities, for example theme only, or theme and badges, and everything
else keeps working.

## 2. Principles

1. **Data only.** No message carries HTML, script, CSS, colours, images or absolute URLs. Paths are relative to the
   sender's app origin.
2. **The app never loads host code.**
   - Apps MUST NOT load scripts, styles, workers or frames from a host.
   - That includes `dock.js`: apps vendor a pinned copy and serve it from their own origin (§15).
3. **The host never touches the app's traffic.**
   - The host MUST load the app straight from the app's own origin.
   - It MUST NOT proxy the app, inject anything into it, or put it behind the host's access gate.
4. **Standalone stays untouched.**
   - The app opened directly behaves exactly as without Dock.
   - The app framed by a host that doesn't dock it MAY show its own compact section row inside its page. That's the
     app's choice, and the host adds nothing.
   - Host tabs for apps that don't dock behave as before.
5. **Least privilege, approved at both ends.**
   - Every capability is offered by the app, implemented by the host, and approved by the host's admin and the app's
     admin at pairing (§10).
   - Anything not granted is ignored.
6. **Ignore the unknown.** Unknown message types, fields and tokens are ignored, never treated as errors.
7. **Isolation by default.** Host and app are separate origins with separate sessions, and neither sees the other's
   credentials (§13).

## 3. When an app is docked

All of these MUST hold:

1. **Framing is allowed.** The app's CSP `frame-ancestors` lists the host's origin, normally added by pairing (§10).
2. **The page is framed.**
   - The app's server MAY use `Sec-Fetch-Dest: iframe` to render a frameless layout from the first byte.
   - In the browser, `window.top !== window.self`.
   - The host sets `name="dock-v1"` on the iframe. The app MAY read `window.name` from a small, synchronous, same-origin
     script in `<head>` (never inline) as a **hint** that a Dock host is likely. For example, it can keep its own
     section row hidden while the handshake runs (§7).
   - The hint grants nothing.
3. **The handshake succeeds** (§7). Until it does, and if it never does, the app behaves as if framed by a host that
   doesn't dock it.

## 4. Versioning

- **Wire version.** An integer; this document defines **1**.
  - Every message carries it in `dock`.
  - The app lists the versions it speaks in `supportedVersions`, both in `dock:hello` and in the manifest.
  - The host picks the highest common version and returns it in `dock:welcome.version`.
  - After that, both sides write that version in `dock`.
- **Document revision** (`1.0`, `1.1`, …).
  - Revisions are additive only: new optional messages, fields, capabilities or registered tokens.
  - They never change the wire version, because receivers ignore what they don't know.
  - A third number (`1.0.1`) marks clarifications of existing text, with no new message, field or token.
- **Breaking changes.** A breaking change needs wire version 2. Implementations SHOULD keep speaking 1 for at least
  one release after they add 2.
- **Independence.** The protocol's versions are independent of any host's or app's own version.

## 5. Capabilities

| Token | Enables | Notes |
|---|---|---|
| `theme` | host → app `dock:theme`, and `theme` in `dock:welcome` | Leaving it out opts the app out of the host's theme. The host never sends theme messages to that app |
| `navigate` | app → host `dock:location`; host → app `dock:navigate`; the host's deep links | Address sync, Back and Forward, bookmarks |
| `sections` | app → host `dock:sections` | The app's sections in the host's bar |
| `badge` | app → host `dock:badge` | A marker on the app's tab |
| `search` | host → app `dock:search`; app → host `dock:results` | Sends what the user types in the host's search to the app (§12.4) |
| `shortcuts` | app → host `dock:shortcut` | Ctrl+K inside the app opens the host's palette |

`dock:hello` and `dock:welcome` are always allowed. A host MAY implement fewer capabilities than an app offers, and the
other way round.

## 6. Envelope, delivery and limits

Every message is a plain, JSON-compatible object:

```json
{ "dock": 1, "type": "dock:<name>", "...": "the fields of that type" }
```

**Sending.** Use `postMessage(message, exactTargetOrigin)`:
- the app posts to `window.parent` with the host's origin;
- the host posts to the docked frame's `contentWindow` with the app's origin;
- `"*"` MUST NOT be used.

**Receiving.** A message is processed only if **all** of these hold; otherwise it's dropped silently.
- `event.origin` is exactly the partner origin:
  - for the app, a host origin it's paired with;
  - for the host, the docked tab's origin.

  `"null"` never matches.
- `event.source` is exactly the partner window:
  - for the app, `window.parent`;
  - for the host, that tab's iframe `contentWindow`.

  The host applies every effect **only to that tab**. Messages from nested frames are dropped.
- `dock` is an integer the receiver supports, and `type` is a string starting with `dock:`.
- After the handshake, `type` belongs to a **granted** capability, or is `dock:hello` or `dock:welcome`.
- The serialized size is at most **16 KiB**.
- Fields have the types and limits below. A field with the wrong type drops the whole message. Unknown fields are
  ignored.

**Text.** This applies to labels, titles and details. The receiver:
- replaces tab, LF and CR with a space, and removes the other C0 and C1 control characters;
- removes bidi overrides and isolates (U+202A–U+202E, U+2066–U+2069);
- removes zero-width characters (U+200B–U+200F, U+FEFF);
- collapses whitespace and trims;
- drops the item if the text is then empty.

Text MUST be rendered as text only, for example with `textContent`, never as HTML.

**Limits.**

| Field | Limit |
|---|---|
| `app.name`, `host.name`, section and result `label` | 40 characters |
| `app.version` | 32 characters |
| `title` (location) | 120 characters |
| result `detail` | 80 characters |
| badge `label` | 60 characters |
| `query` | 100 characters |
| paths | 2,048 characters (§9) |
| ids and tokens | `^[a-z0-9][a-z0-9._-]{0,63}$` |
| `requestId` | `^[A-Za-z0-9_-]{1,32}$` |
| sections | 8 |
| results | 20, or fewer when the manifest says so |
| `capabilities` | 16 |
| `supportedVersions` | 8 |

**Rates.** The receiver enforces these and drops anything over the limit silently.

| Direction | Limit |
|---|---|
| App → host, all messages | 20 a second, bursts of up to 40 |
| `dock:hello` | 5 per document |
| `dock:badge` | 1 a second |
| `dock:location` | 10 a second |
| `dock:shortcut` | 2 a second |
| `dock:search` | 4 a second, with one in flight per app. The app MAY set a lower limit, but not below 2 a second |
| `dock:navigate` | 4 a second |

## 7. Handshake

1. **Hello.** On each document load in a frame, the app sends `dock:hello` to **each** host origin it's paired with.
   - The browser delivers it only to the real parent.
   - The app repeats it at 0, 500 and 1,000 ms until a `dock:welcome` arrives.
2. **Welcome.** The host answers **every** valid hello with `dock:welcome`.
   - It picks the highest common version.
   - It grants the intersection of the app's `capabilities`, the host's own, and the grants recorded at pairing on
     both sides.
   - A repeated hello gets the same answer.
3. **No common version.** The host doesn't answer, and the app behaves as if framed by a host that doesn't dock it.
4. **After welcome**, the app:
   - applies `welcome.theme`, if `theme` was granted;
   - hides any frame-only section row, but only if `sections` was granted (otherwise the host has no live sections to
     show, and the app keeps its own row);
   - sends its current `dock:location` and its live `dock:sections` straight away, if those were granted (an empty
     section list when signed out).
5. **No welcome.** If no `dock:welcome` arrives within 1.5 s of the first hello, the app MAY show its own compact
   section row.
6. **Host presentation.**
   - The host SHOULD keep the docked pane covered by its own loading state until the first `dock:location` arrives,
     for at most 1.5 s, so neither a wrong theme nor the app's frame-only row ever flashes.
   - A valid hello proves the app loaded, so no separate reachability check is needed.
   - If no hello arrives within 4 s of the frame's `load` event, the host SHOULD offer "Open in a new window". The usual
     causes: framing was refused, pairing was removed, or the app doesn't dock.
7. **New documents.** Each new document in the frame repeats the handshake. The host resets that tab's sections and
   badge until new ones arrive.

## 8. Messages

### 8.1 Host → app

| Type | Fields | Capability | App behaviour |
|---|---|---|---|
| `dock:welcome` | `version` (integer), `host: { name }`, `granted: [token…]`, `theme?: { mode }` | always | <ul><li>Records the version and grants, and from then on sends only granted types.</li><li>Applies `theme` if `theme` was granted.</li><li>Sends `dock:location` and `dock:sections`.</li></ul> |
| `dock:theme` | `mode`: `"light"` or `"dark"` | `theme` | <ul><li>Applies the mode to this page only, without changing the app's stored preference.</li><li>The host resolves its own "system" setting before sending.</li></ul> |
| `dock:navigate` | `path` (§9) | `navigate` | <ul><li>Validates the path (§9), then navigates inside the app; otherwise ignores it.</li><li>The app MUST ignore host navigation to:<ul><li>**any page that takes a password** (§12.2);</li><li>its pairing and approval pages;</li><li>sign-out;</li><li>any action parameter that opens a dialog or acts by itself (for example `?do=`).</li></ul></li></ul> |
| `dock:search` | `requestId`, `query` | `search` | <ul><li>Searches **as the signed-in user, with their rights**, within the coverage the app's admin approved at pairing.</li><li>Replies with exactly one `dock:results` within the manifest's `search.timeoutMs`, or not at all.</li><li>MUST NOT log or store the query.</li></ul> |

### 8.2 App → host

| Type | Fields | Capability | Host behaviour |
|---|---|---|---|
| `dock:hello` | `supportedVersions: [integer…]`, `app: { id, name, version? }`, `capabilities: [token…]` | always | <ul><li>Answers with `dock:welcome` (§7).</li><li>`app` is for information only: the host labels the tab with the name its admin chose.</li><li>`version` is a release version only, with no build or commit details.</li></ul> |
| `dock:location` | `path` (§9), `title?` | `navigate` | <ul><li>The app sends it on every navigation, including Back and Forward inside the app.</li><li>The host records the path and **replaces** its current history entry so it shows `<tab>/<path>`.</li><li>The host MUST NOT push a new entry: the frame's own navigation already added one to the browser's joint session history.</li><li>`title` goes into the window title.</li><li>The host's "Open in a new window" then goes to the app origin plus this path.</li></ul> |
| `dock:sections` | `items: [{ id, label, path }]` (at most 8), `current`: an id or `null` | `sections` | <ul><li>The **live** list for the signed-in user, already filtered by their rights; an empty list when signed out.</li><li>It's flat, with no nesting and no icons.</li><li>The app sends it right after `welcome` and whenever it changes.</li><li>The host shows it after the tab's own name and icon, and highlights `current`.</li></ul> |
| `dock:badge` | `badge: { count?, tone, label, reason? }` or `badge: null` | `badge` | <ul><li>`count`: an integer from 0 to 999, or absent for a dot.</li><li>`tone`: `info`, `warning` or `danger`.</li><li>`label`: required; the tooltip and the accessible name.</li><li>`reason`: a token from §17.</li><li>`null` clears the badge.</li><li>The host shows it on that tab only, and MAY hide reasons it already covers itself, for example `password-expiry`.</li><li>Not persisted: it clears when the frame unloads.</li></ul> |
| `dock:results` | `requestId`, `items: [{ kind, label, detail?, path }]` | `search` | <ul><li>Exactly one reply per `dock:search`, possibly empty, with no streaming.</li><li>`kind` comes from an open token set (§17). The host groups results by it and labels each group "<tab name> · <kind>".</li><li>At most `min(search.maxResults, 20)` items.</li><li>Navigation only: no actions, and no secrets or sensitive attributes in `label` or `detail`.</li><li>The host drops replies that are late (§11.4) or that don't match its latest `requestId`.</li></ul> |
| `dock:shortcut` | `name`: `"search"` | `shortcuts` | <ul><li>The app sends it on Ctrl+K (Cmd+K on Apple systems) instead of opening its own palette. On Apple systems, plain Ctrl+K inside a text field is left alone.</li><li>The host opens its palette only while that frame has focus.</li></ul> |

## 9. Paths

Both sides check every path in a message or in the manifest:

1. It's a string of 1 to 2,048 characters that starts with `/`.
2. The second character isn't `/` or `\`.
3. It contains no code unit at or below U+0020, no U+007F, and no `\` anywhere. Spaces are written as `%20`.
4. Resolved against the app origin (`new URL(path, appOrigin)`), its origin MUST equal the app origin. This catches the
   URL parser stripping tab and newline characters (`/\t/evil.example` becomes `//evil.example`).
5. The resolved pathname MUST NOT start with `//`. Dot segments can collapse into one (`/a/..//other.example/page`
   normalises to `//other.example/page`), which a router or a second resolution would treat as another origin.
6. Only the resolved pathname and query are used. The fragment is dropped.

A path that fails is ignored, together with the item that carries it.

How HomePort writes deep links (informative):
- `/#<url-encoded tab name>/<path>`. The tab name is percent-encoded, so its first literal `/` starts the path.
- `/tab/<tab name>?at=<path>`, which survives a sign-in redirect.

## 10. Pairing

Pairing lets a host admin and an app admin both approve a docking, with no shared secret and no credentials.

1. **The host admin starts.** They enter the app's address. The host fetches the manifest (§11.4) and shows:
   - the app's name, icon, description and **origin**;
   - the requested capabilities, each with a sentence on what it shares and a checkbox;
   - the requested browser permissions, each with a checkbox (only those on the host's allowlist, §17);
   - the requested extra sandbox tokens (`embed.sandbox`, §13.4): a checkbox only for allow-listed tokens
     (`allow-downloads`, `allow-modals`); any other token is shown as "not grantable" and ignored;
   - a same-site warning where it applies (§13.1);
   - any cookie-scope warning (§13.5).

   The admin ticks what to grant.
2. **The host sends the admin to the app.**
   - It creates `state`: at least 128 random bits, base64url.
   - It stores `state` server-side, bound to the admin and their session, the app origin, the manifest snapshot and the
     ticked capabilities, permissions and sandbox tokens, for 10 minutes and single use.
   - It opens the manifest's `pairing.url` **at the top level**, never in a frame or a popup it controls:

   ```
   <pairing.url>?dock=1&host_origin=<origin>&host_name=<name>&return_uri=<origin>/<fixed path>
                &state=<state>&capabilities=<space-separated tokens>
   ```

3. **The app's admin approves.** The app MUST:
   - serve its approval page with `frame-ancestors 'none'` and `X-Frame-Options: DENY`;
   - require a signed-in app admin with a recent sign-in;
   - show `host_origin` prominently;
   - show each requested capability with what it shares, and let the admin approve a subset;
   - warn when the host isn't on the same site, or uses http;
   - check `return_uri`: same origin as `host_origin`; no user info, query or fragment; https unless `host_origin` is
     http;
   - accept the decision only by POST, with protection against cross-site request forgery.

   The app MAY offer more per-host options that the host never sees, for example how much `search` covers, or which
   parts of the app may be framed.

   On approval, the app:
   - adds `host_origin` to its `frame-ancestors` and to its list of paired hosts, with the approved capabilities and
     options;
   - audits the change;
   - redirects with 303 to `<return_uri>?state=<state>&result=allowed&capabilities=<approved tokens>`.

   On `result=allowed` the app always sends `capabilities`, empty if it approved none. Otherwise it redirects with
   `result=denied` or `result=error` and no `capabilities`. It adds nothing else, and never approves automatically.
4. **The host finishes.** The host MUST:
   - consume `state`: same session, still an admin, not expired, used once, compared in constant time;
   - ignore every other parameter except `result` and `capabilities`;
   - grant only the **intersection** of what it asked for and what came back, so a forged return can only narrow
     grants. An allowed return without `capabilities` grants nothing;
   - **verify**, with no credentials, that the app allows it: one GET of the embed URL whose CSP `frame-ancestors`
     allows the host origin. Apply §11.4's who, how and where rules and its 64 KiB read limit, except that redirects
     are followed only when they stay on the exact app origin (scheme, host and port), at most 3. Don't apply its
     format rules: the embed URL is a normal HTML page, so the host inspects only the response headers. The host MAY
     send `Sec-Fetch-Dest: iframe` and the other Sec-Fetch headers. The app MUST answer the same `frame-ancestors`
     either way, and the host judges the final response after redirects;
   - only then create or update the docked tab, with the permissions and sandbox tokens bound to `state`.

   The return is a hint; the check is the proof.
5. **Both sides enforce grants at runtime.**
   - The app knows what it approved for that host.
   - The host knows what it granted for that tab.
6. **Where the app keeps pairings.**
   - Apps SHOULD store paired hosts where the app's own admin authorization and audit apply.
   - The web tier still sends the `frame-ancestors` header, so a compromised web tier can widen it anyway. Where the
     pairing is stored buys authorization and audit, not containment.
7. **Unpairing.**
   - Either admin removes the pairing on their own side. There's no back channel.
   - A host that later finds framing refused (on a re-check, or when no hello arrives within 4 s) shows "<App> no
     longer allows being shown here" with "Open in a new window".
8. **Manual pairing.**
   - An app without a pairing page MAY be paired by configuration: its admin adds the host origin by hand.
   - The host then skips steps 2 and 3, but still runs the step 4 check.
   - The app SHOULD still record which capabilities it allows for that host.

## 11. The app manifest

### 11.1 Nature
- **Location.**
  - The manifest is served at `https://<app origin>/.well-known/dock-app.json`.
  - For an app under a sub-path, it's served under the app's base path, and the host asks the admin for that base.
- **Static, public and anonymous.**
  - It describes what the app **can** offer.
  - It MUST NOT contain secrets, per-user data, rights-specific data, or build and commit details beyond `version`.
  - The live, rights-filtered state arrives over the message channel after sign-in (§8.2).

### 11.2 Fields

| Field | Type and limits | Meaning |
|---|---|---|
| `manifestVersion` | `1` | The format of this file |
| `supportedVersions` | integers (1-8) | Wire versions (§4) |
| `id` | token. Reverse-DNS recommended | Stable app id. Information only |
| `name` | 1-40 characters | Suggested tab name |
| `version` | ≤ 32 characters, optional | The app's release version only |
| `description` | ≤ 200 characters | Shown on the host's connect page |
| `icons` | 1-4 of `{ src: path, sizes: "any" \| "NxN", type: "image/svg+xml" \| "image/png" }` | Each ≤ 256 KiB. The host copies them at connect time through its own image checks |
| `embed.url` | path, default `/` | What the tab loads |
| `embed.sameSiteRequired` | boolean | `true` when the app's sign-in needs the host and the app to share a registrable domain (§13.1) |
| `embed.permissions` | tokens | Browser features requested. The host grants only those on its allowlist (§17) that the admin approved |
| `embed.sandbox` | tokens | Extra sandbox tokens the app needs. Hosts grant only `allow-downloads` and `allow-modals` (§13.4), when the admin approves; any other token is ignored, never an error |
| `capabilities` | tokens | Everything the app can do (§5) |
| `sections` | ≤ 8 of `{ id, label, path, requires? }` | **Possible** sections. `requires` (for example `signed-in`, `admin`) is a **display hint, never authorization**. Until the live `dock:sections` arrives, a host shows only sections without `requires` |
| `links` | ≤ 8 of `{ rel, path, label? }` | Well-known pages (`account`, `password`, `help`, `status`) a host may link to from its own UI |
| `search` | `{ maxResults: 1-20, timeoutMs: 100-1500, minQueryLength: 1-10 }` | Defaults: 10, 1,000, 2 |
| `pairing.url` | path | The approval page (§10) |
| `oidc` | `{ issuer?: https URL, redirectPath?: path }` | **Information only, for later.** A host never sets up trust from it automatically |
| `homepage` | https URL (any origin) | Shown to admins as text, never as a link inside the docked UI |

- Unknown fields are ignored.
- Every `path` follows §9 against the app origin.
- An icon `src` is a path (§9), resolved against the app origin. Absolute URLs aren't allowed, so icons always come
  from the app's own origin.
- The JSON Schema is `dock-app.schema.json`, and `example-dock-app.json` is a complete example.

### 11.3 Serving rules (app)
- The manifest response SHOULD send:
  - `Content-Type: application/json`;
  - `X-Content-Type-Options: nosniff`;
  - `Cache-Control: max-age=300`;
  - `Access-Control-Allow-Origin: *` (it's public, and this lets browser-based test hosts read it).
- **CORP: or icons break silently.** Icons and any other asset the manifest refers to MUST send
  `Cross-Origin-Resource-Policy: same-site`, or `cross-origin` if hosts on other sites may load them. Every other
  response of the app SHOULD send `Cross-Origin-Resource-Policy: same-origin` (§13.3). Hosts that copy icons
  server-side aren't affected, but browser-based hosts are.

### 11.4 Fetch rules (host)
- **Who and when.**
  - The host's server fetches the manifest, and only when an admin acts (connect, check again, check for updates).
  - Never from a visitor's browser.
  - Rate-limited per admin and audited, recording the host and port only.
- **How.**
  - https only. http is allowed only when the host itself is on http and the app's address is private.
  - One GET, with no cookies, credentials or proxy.
  - **No redirects followed.**
  - 5 s in all, with certificates validated.
- **Where to.**
  - The connection refuses loopback, link-local, multicast and cloud-metadata addresses.
  - The check applies to the address actually dialled, so DNS can't get around it.
  - Private LAN addresses are allowed.
- **Size and format.**
  - Read at most **64 KiB**, then abort.
  - Require `application/json` and UTF-8, and parse strictly (no comments or trailing commas).
  - Validate against the schema and the limits.
  - On any error, tell the admin and don't connect.
- **Caching.**
  - The host stores a **snapshot** at connect time and uses only that.
  - It ignores `Cache-Control` and never refreshes on its own.
  - "Check for updates" shows a diff.
  - New capabilities, new allow-listed permissions or sandbox tokens, or a change to `embed.url`'s origin, need
    approval again; for new capabilities, that means pairing again. Tokens the host ignores never trigger approval.
- **Search timeout.** The host enforces `min(search.timeoutMs, 1500)` ms.

## 12. Security requirements

### 12.1 Host MUST
- Refuse to dock an app on the host's own origin, and refuse an opaque (`null`) origin.
- Load the app straight from its origin: never proxied, never injected.
- Frame it with the attributes in §13.4.
- Never send the user's identity, the host's session data, other tabs' names, or other apps' messages to an app.
- Keep each app's effects to its own tab, and label app content with the tab's name and icon.
- Render app text as text only, in a bounded area of its chrome. Never in account, admin or banner areas.
- Never ask for the host's own password inside a tab pane. The host's sign-in is only ever top-level.
- Not let its session, or any credential it accepts, reach the app's host. If a parent-domain cookie would, the host
  MUST say so at connect and require explicit acceptance (§13.5).

### 12.2 App MUST
- Accept host messages only from `window.parent` and a paired host origin, and only after `welcome`.
- Never execute, evaluate, or render as HTML anything that comes from the host.
- Validate every path (§9), and ignore host navigation to the targets listed in §8.1.
- **Never take a password inside a frame.**
  - Every **page that takes a password** opens at the top level, in a popup or a new tab, at the app's own address.
    That covers sign-in (including any second step), change password, set a new password, registration, and links
    that set a password for someone else.
  - Inside the frame, such a page is replaced by a button that opens it.
  - When the user finishes, the top-level page tells the frame, and the frame reloads.
- **Not rely on `window.opener`** for that signal. With COOP on either side, `window.opener` is null (§13.2).
  - Use a same-origin `BroadcastChannel`, or `storage` events. They work because the frame and the popup share an origin
    and, when host and app are same-site, a storage partition.
  - `opener.postMessage` to the app's own origin MAY be tried as an optional fallback.
  - If no signal arrives, the frame offers "Finished? Reload".
- Serve its pairing and approval page unframeable (§10).
- Keep `dock:results` to names and kind-level details, with no secrets (passwords, keys, recovery data) and no sensitive
  attributes.

### 12.3 App SHOULD
- Prefer phishing-resistant sign-in (passkeys). `publickey-credentials-get` can be granted for it, but only at the top
  level, per §12.2.
- **Run sensitive actions only at the top level**, even where the app allows its admin areas inside a frame.
  - Examples: resetting someone else's password, revealing secrets, changing delegation, saving security settings.
  - A compromised host can cover the frame with misleading UI and steer clicks.
- Treat `search` as a read path a compromised host could use. Let the app's admin choose at pairing how much it covers.
- Never change state on a GET. Sign-out and every action need a POST with CSRF protection, or an explicit
  confirmation, because a compromised host can load any app URL into the frame directly, bypassing `dock:navigate`.
- List paired hosts with their last handshake time, and audit pairing changes.

### 12.4 Privacy of search
- The host sends a query only:
  - to apps granted `search`;
  - while its palette is open;
  - after a 200 ms pause in typing;
  - once it's at least `minQueryLength` characters long.
- Hosts SHOULD offer each user a "Don't search inside apps" preference.
- Neither side stores queries or results, and the host discards results when the palette closes.

## 13. Isolation

Host and app may trust each other in general, but each is built so that a compromise of one doesn't hand over the
other.

### 13.1 Origins, sites and processes
- **Separate origins.** Host and app MUST be different origins.
  - A docked app MUST NOT live on a path of the host's origin. Path mode would share cookies, storage and DOM access.
  - Separate subdomains are RECOMMENDED.
- **Same site, for apps that take passwords in popups.**
  - Apps with `embed.sameSiteRequired: true` need host and app to share a registrable domain (for example
    `homepage.example.com` and `ship.example.com`).
  - Only then do the app's `SameSite=Lax` cookies reach the frame, and do the frame and its popup share a storage
    partition (§12.2).
  - Hosts SHOULD check this with a heuristic (the last two DNS labels, or three under well-known two-level suffixes)
    and ask the admin to confirm.
- **`Origin-Agent-Cluster: ?1`.** Host and app SHOULD send it on **every** response.
  - Browsers isolate by *site*, so same-site subdomains can share a renderer process and an agent cluster.
  - The header asks for origin-keyed agent clusters. That disables `document.domain`, so two same-site pages can never
    agree to script each other synchronously. It also lets the browser place them in separate processes where it can.
  - It doesn't change cookie or storage scoping, which stay site- or host-based.

### 13.2 COOP and the password popup
- **Recommendation.** Host and app SHOULD send `Cross-Origin-Opener-Policy: same-origin` on their top-level pages.
  - COOP has no effect on documents inside iframes, so the docked frame isn't affected.
  - With §12.2's no-opener rule, every combination below keeps the popup flow working.

| Host top-level COOP | App popup page COOP | `window.opener` in the popup | Frame's `BroadcastChannel` (same-site) | Popup flow |
|---|---|---|---|---|
| `unsafe-none` | `unsafe-none` | Set | Works | Works |
| `unsafe-none` or `same-origin-allow-popups` | `same-origin` | `null` (new browsing-context group) | Works | Works |
| `same-origin` | any | `null` or unreliable (a popup opened from a cross-origin frame doesn't share the host's group) | Works | Works |
| any | any, **host cross-site** | — | **Fails** (partitioned) | Doesn't work in the frame: the app opens in a new tab instead |

- **Practical consequences.**
  - The frame's handle to the popup may report `closed` straight away, so apps MUST NOT poll it.
  - `window.open` must run directly in the click handler, or popup blockers interfere.
  - On phones the popup opens as a tab. `BroadcastChannel` still works there.
- **COEP.** Hosts SHOULD NOT send `Cross-Origin-Embedder-Policy: require-corp`. It would force every framed app, and
  every tab icon from other origins, to opt in, and nothing in Dock needs cross-origin isolation.

### 13.3 Response headers

| Header | Host | App |
|---|---|---|
| CSP `script-src 'self'` (no inline script, no `unsafe-eval`), `object-src 'none'`, `base-uri 'self'`, `form-action 'self'` | MUST | MUST |
| CSP `frame-ancestors` | MUST: `'self'` plus any explicitly configured origins | MUST: `'self'` plus paired host origins. Pairing and password pages: `'none'` |
| CSP `frame-src` | SHOULD: limited to its tabs' origins where it can | As the app needs |
| `X-Frame-Options` | SHOULD: `SAMEORIGIN` when nothing else may frame it | SHOULD: `DENY` on pairing and password pages. Leave it out where paired hosts may frame |
| `X-Content-Type-Options: nosniff` | MUST | MUST |
| `Origin-Agent-Cluster: ?1` | SHOULD (every response) | SHOULD (every response) |
| `Cross-Origin-Opener-Policy: same-origin` | SHOULD (top-level pages) | SHOULD (top-level pages) |
| `Cross-Origin-Resource-Policy` | SHOULD: `same-origin` | SHOULD: `same-origin`. MUST: `same-site` or `cross-origin` on manifest-referenced assets (§11.3) |
| `Referrer-Policy` | SHOULD: `strict-origin-when-cross-origin` or stricter | SHOULD: `strict-origin-when-cross-origin` or stricter; `no-referrer` on pages with tokens in the URL |
| `Permissions-Policy` | SHOULD: least privilege, delegating to a docked origin only the features granted to it | SHOULD: least privilege, turning off every feature the app doesn't use |
| Trusted Types (`require-trusted-types-for 'script'`) | SHOULD where feasible (start in report-only) | SHOULD where feasible (start in report-only) |
| `Strict-Transport-Security` | SHOULD (often set at the reverse proxy) | SHOULD |
| `Cache-Control: no-store` on authenticated pages | SHOULD | SHOULD |

### 13.4 The iframe

| Attribute | First-party app (the host's admin marks "I run this app and trust it") | Third-party app |
|---|---|---|
| `sandbox` | MAY be omitted. RECOMMENDED anyway, because it takes top-level navigation away from a compromised app | MUST be the base set `allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox`, plus only the extra tokens from `embed.sandbox` that the admin approved |
| | Same base set and extras when sandboxed | `allow-popups-to-escape-sandbox` is required: without it the password popup inherits the sandbox. `allow-same-origin` is required so the app keeps its own origin; without it the origin is `null` and Dock refuses it |
| Extra sandbox tokens | The manifest's `embed.sandbox` lists extras the app needs, from this allow-list only: `allow-downloads` (file exports, recovery-code downloads) and `allow-modals` (`window.print()`, `alert`). The host shows them at Connect next to the permissions, and adds only the approved ones. Any other token in `embed.sandbox` is ignored | Same |
| `allow-top-navigation*` | Never added | MUST NOT be present |
| `allow` | The manifest's `embed.permissions`, intersected with the host's allowlist (§17) and the admin's approval. Every feature the host restricts that isn't granted is listed as `'none'` | Same |
| `referrerpolicy` | `no-referrer` | `no-referrer` |
| `name` | `dock-v1` (§3) | `dock-v1` |

### 13.5 Cookies
- **Session cookies SHOULD be host-only** (no `Domain` attribute), and MUST be `HttpOnly`, `Secure` and
  `SameSite=Lax`. A host session cookie with a `Domain` attribute MUST NOT reach a docked app's host (for example
  `Domain=.homepage.example.com` while the app is `ship.example.com`), unless the host's weaker-isolation exception
  below applies, which an admin must accept explicitly.
  - They SHOULD use the `__Host-` prefix (which also requires `Path=/`). A sibling subdomain can't set or overwrite a
    `__Host-` cookie, so this also stops cookie tossing and session fixation by a compromised neighbour.
  - `SameSite=Lax` works in same-site frames. `Strict` would sign people out when they arrive from a link.
- **No cross-delivery.**
  - A host MUST NOT let a cookie that authenticates to the host reach a docked app's host.
  - An app MUST NOT let a cookie that authenticates to the app reach the host's host.
  - A parent-domain (`Domain=`) cookie covering the other's host violates this.
  - **Exception, weaker isolation:** a host MAY pair despite its own cookie reaching the app's host, only if the admin
    explicitly accepts, at connect, that the app receives the host's sign-in (§12.1). That pairing doesn't have the
    isolation guarantee in §13.6: a compromised app could reuse the host session. The host MUST show such pairings as
    "weaker isolation" until the cookie scope is fixed. The app's own MUST above has no exception.
- **Parent-domain cookies a feature needs** SHOULD be *sealed hand-offs*:
  - encrypted and `HttpOnly`;
  - bound to the issuing session and naming the target host;
  - redeemable only together with a host-only credential on that target host.

  A host that receives one by accident can't use it.

### 13.6 What a compromise gives (with this design)

| If this is compromised… | …it can | …it can't |
|---|---|---|
| **The app** (server or scripts) | <ul><li>Write text into its own tab's sections, title, badge and palette group.</li><li>Change the host's `#<tab>/…` address with `replaceState`.</li><li>Ask for the palette while focused.</li><li>Show anything inside its own pane, including a fake "host sign-in" (users learn that the host never asks for its password in a pane, §12.1).</li><li>With no `sandbox` (first-party), navigate the host's top window after a click.</li></ul> | <ul><li>Read the host's DOM, storage or other tabs (cross-origin, `Origin-Agent-Cluster`).</li><li>Receive the host's session cookie (§13.5), unless the admin accepted the weaker-isolation exception at connect.</li><li>Toss cookies into the host, if the host uses `__Host-` cookies (§13.5).</li><li>Run code in the host, open windows through it, or reach other apps' messages.</li></ul> |
| **The host** (server or scripts) | <ul><li>Point the frame at any app page by setting its `src` directly. The §8.1 denylist only governs `dock:navigate` messages. Password, pairing and approval pages stay safe because the app makes them popup-only or unframeable (§12.2). Sign-out and other actions are safe only if the app requires a POST with CSRF protection or a confirmation (§12.3).</li><li>Run `search` as the signed-in user, within the coverage the app's admin approved at pairing.</li><li>Cover the frame and steer clicks on non-sensitive pages.</li><li>Swap the pane for a look-alike of the app (§12.2 makes password prompts there stand out).</li></ul> | <ul><li>Read the app's pages, cookies or storage.</li><li>Receive the app's session (§13.5 no cross-delivery, which has no exception for apps; host-only `__Host-` recommended).</li><li>Make the app take a password in a frame, or run sensitive actions there.</li><li>Pair with the app by itself (top-level approval by the app's admin).</li><li>Change the app's pairing list.</li></ul> |
| **The pairing return** (forged) | Narrow grants, or start a check | Widen grants, or dock without the app's `frame-ancestors` |

## 14. Recommended deployment (informative)

- **Addresses.**
  - Give host and app their own subdomains of one registrable domain: `homepage.example.com` and `ship.example.com`.
  - Never put a docked app on a path of the host.
- **Headers.** Both send:
  - the §13.3 set;
  - `script-src 'self'`, with no inline script (a small same-origin `<head>` script is fine for the `window.name`
    hint);
  - `Origin-Agent-Cluster: ?1`;
  - COOP `same-origin` on top-level pages;
  - CORP `same-origin`, except `same-site` on the app's icons;
  - `nosniff`;
  - `Referrer-Policy: strict-origin-when-cross-origin`;
  - a deny-by-default `Permissions-Policy`.

  Turn Trusted Types on in report-only mode first.
- **Iframe.** Use the §13.4 third-party set even for first-party apps that work with it. Allow only
  `clipboard-write` and `publickey-credentials-get` unless more is needed.
- **Cookies.**
  - Both apps use host-only `__Host-` session cookies.
  - A host that shares cookies with sibling subdomains (for a forward-auth gate, or single sign-on into other apps)
    SHOULD keep its *session* cookie host-only anyway.
  - It SHOULD give each sibling host its own host-only credential through a short code exchange (a gate hand-shake).
  - It SHOULD put only sealed hand-offs on the parent domain.
  - If it can't yet, it SHOULD narrow the cookie domain so the docked app's host is outside it. For example,
    `.homepage.example.com` for gated apps at `<name>.homepage.example.com`, while `ship.example.com` stays same-site
    but out of scope.
- **Pairing storage.** The app keeps paired hosts behind its own admin authorization and audit (§10.6). The pairing
  and password pages are never framed.

## 15. Adoption kit

- **`dock.js`.** A dependency-free helper under Apache-2.0. Each release states its version and SHA-256.
  - It MUST be **CSP-safe and Trusted Types-safe**: no `innerHTML`, `outerHTML`, `insertAdjacentHTML`,
    `document.write`, `eval`, `new Function`, string `setTimeout`/`setInterval` or other string-to-code sinks, and no
    inline styles. Apps can then turn on `require-trusted-types-for 'script'`.
  - It validates the envelope, origins, sources, sizes, text, paths (§9) and rates, and repeats `hello` (§7).
  - Its optional history hook sends `dock:location` on each navigation.
- **Vendoring.** Apps **MUST vendor a pinned copy** of `dock.js`, check its SHA-256, and serve it from their own
  origin. They MUST NOT load it, or anything else, from a host or a CDN at runtime.
- **Typical use**, in the app's own script file (never inline):

```js
import { Dock } from './vendor/dock-1.0.0.js';              // pinned copy, served from this app's origin
const dock = Dock.connect({
  hosts: window.APP_CONFIG.dockHosts,                         // this app's paired host origins
  capabilities: ['theme', 'navigate', 'sections', 'badge'],
  onTheme: mode => { document.documentElement.dataset.theme = mode; },
  onNavigate: path => router.navigate(path),                  // already checked by dock.js
  trackHistory: true,                                         // sends dock:location on each navigation
});
dock.sections([{ id: 'me', label: 'My profile', path: '/me' }], 'me');
dock.badge({ tone: 'info', label: 'Recovery not set up', reason: 'recovery-missing' });
```

- **Testing.** A static test host page, and the host's "Test a docked app" page, show every message (accepted or
  rejected, with the rule it broke) and check the §13.3 headers.

## 16. Conformance checklist

**App**
- A1. Sends `dock:hello` only when framed, only to paired host origins, at 0, 500 and 1,000 ms (§7).
- A2. Accepts only `window.parent` with a paired origin, after `welcome`. Never `null`, never `*` (§6).
- A3. Sends only granted types, within the size, text and rate limits (§6).
- A4. Every path passes §9. Ignores navigation to the targets listed in §8.1.
- A5. Sends `dock:location` on every navigation. Sends the live, rights-filtered `dock:sections` right after `welcome`,
  and an empty list when signed out.
- A6. Sends exactly one `dock:results` per search, within the timeout, with navigation items only and no secrets.
- A7. With `shortcuts` granted, forwards Ctrl+K and doesn't open its own palette.
- A8. Applies `theme` to the page only. Leaves `theme` out of its capabilities if it opts out.
- A9. Its manifest is static, public, anonymous and valid. Its icons send a suitable CORP.
- A10. Its pairing page is unframeable, needs an admin, shows the origin and capabilities, checks `return_uri`, echoes
  `state` and returns the approved capabilities.
- A11. Every page that takes a password opens at the top level. It never relies on `window.opener`.
- A12. Sensitive actions run only at the top level.
- A13. Never loads host code. `dock.js` is vendored and pinned.
- A14. Sends the §13.3 headers. Its session cookie is `HttpOnly`, `Secure` and `SameSite=Lax`, and never reaches the host's host (§13.5); host-only `__Host-` is recommended.
- A15. Standalone, and when framed without a Dock host, works as before.

**Host**
- H1. Checks both origin and source for each tab. Never `null`, never `*`. Keeps effects to that tab (§6).
- H2. Enforces the size, text, rate and timeout limits, and renders text only.
- H3. Uses only `replaceState` on `dock:location`. Deep links survive refresh and sign-in.
- H4. Grants are the intersection of what the app offers, what the host implements, and what both admins approved.
  Ungranted messages are ignored.
- H5. Follows the manifest fetch rules (§11.4). Keeps a snapshot, and asks for approval again only on the §11.4
  re-approval triggers.
- H6. Pairing: `state` is bound to the admin and session, used once and short-lived. The credential-free framing check is
  the proof.
- H7. Iframe attributes as in §13.4. Never the host's own origin.
- H8. Sends no user identity or other tabs' data to apps. Search queries go only to granted apps (§12.4).
- H9. Its session cookie is `HttpOnly`, `Secure` and `SameSite=Lax`, and never reaches the app's host (§13.5), or the
  admin accepted the weaker-isolation exception explicitly at connect and the pairing is shown as "weaker isolation".
- H10. Sends the §13.3 headers. Never asks for its own password inside a pane.
- H11. "Open in a new window" is always available for a docked tab.

## 17. Registered tokens

These are open sets. New values arrive with a document revision.

| Set | Values in 1.0 |
|---|---|
| Capabilities | `theme`, `navigate`, `sections`, `badge`, `search`, `shortcuts` |
| Result `kind` | `page`, `person`, `user`, `group`, `device`, `document`, `media`, `item`. Unknown kinds are grouped under the token itself. **`action` is reserved and MUST NOT be used in 1.x** |
| Badge `reason` | `password-expiry` (`warning` while inside the app's notice window, `danger` once expired); `recovery-missing` (`info`); `mfa-setup`; `approvals`; `updates`; `other` |
| Section `requires` (a hint) | `signed-in`, `admin`. Apps MAY use others. Hosts treat unknown values as "don't show before the live list" |
| Link `rel` | `account`, `password`, `help`, `status` |
| Shortcut `name` | `search` |
| Browser permissions a host MAY grant | `clipboard-write`, `publickey-credentials-get`, `fullscreen` |

## 18. Implementer notes for the first pair (informative)

- **SHIP** advertises:
  - capabilities: all six;
  - result kinds: `page`, `user`, `group`, `device`;
  - `search`: `{ "maxResults": 15, "timeoutMs": 500, "minQueryLength": 2 }`.

  It always replies within 500 ms, including the broker round trip. If the directory misses SHIP's internal 400 ms,
  the reply holds page results only.
- **SHIP's pairing** happens at `/connect/dock`.
  - It offers "pages only" or "pages and directory" for `search`, and "Also allow the admin console in <host>" (the box
    starts ticked).
  - Pairings are stored in broker policy (`settings.update`): origin, name, approved capabilities, the console flag,
    paired at and paired by.
  - The CSP is the union of `Ship__Hosting__FrameAncestors` and the paired hosts. `Ship__Hosting__FrameScope` stays a
    global ceiling.
  - Even with the console allowed, these always run at the top level: resetting someone else's password, revealing
    LAPS or BitLocker secrets, delegation writes, and Settings saves.
- **HomePort** hides `password-expiry` badges while its own password-expiry banner shows.

## 19. Where this document lives

- **Now.** While version 1 settles, the canonical copy is HomePort's `docs/dock/` (this folder). SHIP links to it, or
  keeps an identical copy, and records "Dock protocol 1, revision 1.0.1" in its own contract file.
- **Later.**
  - When `dock.js` first ships, the folder moves unchanged to a standalone repository (proposed name:
    `joshlove007/dock-protocol`).
  - There it gets tagged releases of the spec and schema, `dock.js` (with SHA-256 and Subresource Integrity values for
    vendoring), the static test host, a conformance test suite, and the provisional IANA registration of the
    `dock-app.json` well-known URI.
  - HomePort and SHIP then point to a tagged release.
- **Stable identifiers.** The schema's `$id` is a URN, so it doesn't change when the folder moves.

## Changes

- **1.0.1** (2026-12-22). Clarifications from the first host and app; no wire change.
  - §6 Text: tab, LF and CR become a space before whitespace collapses (`a\nb` reads `a b`); other control characters
    are still removed.
  - §10.3 and §10.4: an allowed return always carries `capabilities`, possibly empty, and one without it grants
    nothing. Denied and error returns carry none.
  - §10.4: the framing check MAY send `Sec-Fetch-Dest: iframe` and the other Sec-Fetch headers, the app answers the
    same `frame-ancestors` either way, and the host judges the final response after redirects.
- **1.0** (2026-12-21). Final text for version 1.

---

## Appendix A. Password popup flow (informative)

```
Frame (app origin, inside the host)            Popup or tab (app origin, top level, COOP same-origin)
-----------------------------------            ------------------------------------------------------
click "Sign in" -> window.open('/signin?popup=1')  (in the click handler)
listen: BroadcastChannel('app-auth'), 'storage'
                                               sign-in, second step -> host-only __Host- session cookie
                                               new BroadcastChannel('app-auth').postMessage({ signedIn: true })
                                               (optional: opener?.postMessage(..., appOrigin))
                                               window.close(); if refused: "You're signed in. Close this tab."
on message -> location.reload()
(no message after a while -> "Finished? Reload")
```

The frame and the popup share the app's origin. When the host is on the same site, they also share a storage
partition and the `SameSite=Lax` session cookie. That's why the channel and the reload both work.
