# Dock protocol

| | |
|---|---|
| Document revision | **1.1.0** (see [Changes](#changes)) |
| Wire version | **1** |
| Status | Version 1 final since 2026-12-21. Revision 1.1.0, 2026-12-22, adds the docked layout principle, surfaces, status reads, re-approval in place, the `agent` field and a framed-password exception (§12.2), and withdraws one browser permission (§17) |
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
- **Surfaces.** Small, borderless frames of the app inside the host's own pages, such as the app's password card on the
  host's account page, or its directory actions in the host's user editor (§8.3).

An app can implement **any subset** of the capabilities, for example theme only, or theme and badges, and everything
else keeps working.

## 2. Principles

1. **Data only.** No message carries HTML, script, CSS, colours, images or absolute URLs. Paths are relative to the
   sender's app origin. The one colour is `dock:theme`'s optional accent: a validated `#rrggbb` value the app derives
   its own tokens from (§8.1).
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
8. **One product when docked, two when not** (since 1.1).
   - After a valid `dock:welcome` inside a paired host's frame, the app SHOULD render a **docked layout**: no app bar
     or branding chrome of its own, the host's theme (§8.1), a transparent page background, and compact spacing, so
     it reads as part of the host.
   - Standalone or in a popup, it renders its full standalone layout. Framed without a handshake, it behaves as §2.4
     and §7.5 describe.
   - Surfaces (§8.3) always use the docked layout.
   - Navigation in a docked app stays in the dock: its links move the docked frame, never a new window, except to the
     pages the app keeps at the top level (§12.2). A surface's links go to the docked tab through `dock:open`, except
     those same top-level pages, which open at the top level as they would from the docked tab.
   - The host, for its part, shows the app's page title and sections in its own chrome (§8.2), drops its "not loading"
     hints once the app has said hello, and lifts its loading cover at the first `dock:location` or after 1.5 s (§7.6).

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
  - One narrowing is allowed without a new wire version: a revision MAY withdraw a grantable browser permission
    (§17). Hosts then stop granting it and drop it from stored pairings, which only takes a feature away from the
    frame's `allow`.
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
| `surfaces` | surface frames (§8.3): app → host `dock:resize` and `dock:open`; host → app `dock:context` | Granted per surface at pairing (§10). Since 1.1 |
| `status` | the host's browser reads account status from the app over HTTP (§8.4), not `postMessage` | Read-only: the signed-in person's own, and the accounts they may manage in the app where it allows its admin areas for that host. Since 1.1 |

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
  - for the host, that tab's iframe `contentWindow`, or that surface frame's (§8.3).

  The host applies every effect **only to that tab or surface frame**. Messages from nested frames are dropped.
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
| surfaces in the manifest | 8 |
| surface names | ids and tokens, as above |
| `minHeight` | 0 to 2,000 (CSS pixels) |
| `height` (resize) | an integer from 0 to 100,000; the host clamps it (§8.3) |
| `accent` | `^#[0-9a-f]{6}$` |
| `status` ids | 100 a request |
| `subject.id` (`kind: "user"`) | the object's `objectGUID` in the 36-character form `xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`, lower case, in the byte order Windows and .NET (`new Guid(byte[])`) use: the first three groups are little-endian. The stored bytes `01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f 10` are written `04030201-0605-0807-090a-0b0c0d0e0f10` |

**Rates.** The receiver enforces these and drops anything over the limit silently.

| Direction | Limit |
|---|---|
| App → host, all messages | 20 a second, bursts of up to 40, per frame (the docked tab's, and each surface frame's) |
| `dock:hello` | 5 per document |
| `dock:badge` | 1 a second |
| `dock:location` | 10 a second |
| `dock:shortcut` | 2 a second |
| `dock:search` | 4 a second, with one in flight per app. The app MAY set a lower limit, but not below 2 a second |
| `dock:navigate` | 4 a second |
| `dock:resize` | 10 a second, per surface frame |
| `dock:open` | 2 a second, per app origin |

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
   - A valid hello proves the app loaded, so no separate reachability check is needed, and the host SHOULD NOT show
     its own "not loading" hints for that document.
   - If no hello arrives within 4 s of the frame's `load` event, the host SHOULD offer "Open in a new window". The usual
     causes: framing was refused, pairing was removed, or the app doesn't dock.
7. **New documents.** Each new document in the frame repeats the handshake. The host resets that tab's sections and
   badge until new ones arrive.
8. **Surface frames** (§8.3) run their own handshake per document, as in steps 1 and 2, bound to that frame's `source`
   window. Several frames of one app on a host page never share a handshake, grants or messages.

## 8. Messages

### 8.1 Host → app

| Type | Fields | Capability | App behaviour |
|---|---|---|---|
| `dock:welcome` | `version` (integer), `host: { name }`, `granted: [token…]`, `theme?: { mode, accent? }`, `subject?: { kind: "user", id }` | always | <ul><li>Records the version and grants, and from then on sends only granted types.</li><li>Applies `theme` if `theme` was granted.</li><li>Sends `dock:location` and `dock:sections`.</li><li>`subject` (since 1.1) names the host's signed-in person by `objectGUID` (§6), as an **account-mismatch hint, never authorization**. When the app's own session belongs to someone else, the app says "You're signed in to <app> as <name>" with "Switch account", instead of showing that account inside the host. The host omits it for accounts that aren't from the directory, and sends it only when its admin chose to at pairing (§10.1).</li></ul> |
| `dock:theme` | `mode`: `"light"` or `"dark"`; `accent?` (since 1.1) | `theme` | <ul><li>Applies the mode to this page only, without changing the app's stored preference.</li><li>The host resolves its own "system" setting before sending.</li><li>`accent` is the host's accent colour, `#rrggbb` in lower case (§6). The app derives its own accent tokens from it, keeping its contrast rules, and ignores a value that doesn't match. Without it, the app uses its own accent.</li></ul> |
| `dock:navigate` | `path` (§9) | `navigate` | <ul><li>Validates the path (§9), then navigates inside the app; otherwise ignores it.</li><li>The app MUST ignore host navigation to:<ul><li>**any page that takes a password** (§12.2). With the §12.2 exception enabled for that host, its own password-change and account pages are allowed; sign-in, links that set a password, registration and the rest of this list stay denied;</li><li>its pairing and approval pages, and the other pages §12.2 keeps never framed;</li><li>sign-out;</li><li>any action parameter that opens a dialog or acts by itself (for example `?do=`).</li></ul></li></ul> |
| `dock:search` | `requestId`, `query` | `search` | <ul><li>Searches **as the signed-in user, with their rights**, within the coverage the app's admin approved at pairing.</li><li>Replies with exactly one `dock:results` within the manifest's `search.timeoutMs`, or not at all.</li><li>MUST NOT log or store the query.</li></ul> |
| `dock:context` | `surface` (a surface name), `subject?: { kind: "user", id }` | `surfaces` | <ul><li>Surface frames only (§8.3). The host sends it right after `welcome`, and again whenever the subject on screen changes.</li><li>`subject` is sent only to `admin.user` (§12.1), never to `account.*` surfaces, where the subject is whoever is signed in to the app. It names the directory object the host's admin page is about, for example the user open in its user editor. `id` is that object's `objectGUID` (§6). It's a **hint, never authorization**: the app resolves it with the signed-in person's own rights.</li><li>The app re-renders. There's no reply, so the host learns nothing about the subject from it.</li></ul> |

### 8.2 App → host

| Type | Fields | Capability | Host behaviour |
|---|---|---|---|
| `dock:hello` | `supportedVersions: [integer…]`, `app: { id, name, version? }`, `capabilities: [token…]` | always | <ul><li>Answers with `dock:welcome` (§7).</li><li>`app` is for information only: the host labels the tab with the name its admin chose.</li><li>`version` is a release version only, with no build or commit details.</li></ul> |
| `dock:location` | `path` (§9), `title?` | `navigate` | <ul><li>The app sends it on every navigation, including Back and Forward inside the app.</li><li>The host records the path and **replaces** its current history entry so it shows `<tab>/<path>`.</li><li>The host MUST NOT push a new entry: the frame's own navigation already added one to the browser's joint session history.</li><li>`title` goes into the window title.</li><li>The host's "Open in a new window" then goes to the app origin plus this path.</li></ul> |
| `dock:sections` | `items: [{ id, label, path }]` (at most 8), `current`: an id or `null` | `sections` | <ul><li>The **live** list for the signed-in user, already filtered by their rights; an empty list when signed out.</li><li>It's flat, with no nesting and no icons.</li><li>The app sends it right after `welcome` and whenever it changes.</li><li>The host shows it after the tab's own name and icon, and highlights `current`.</li></ul> |
| `dock:badge` | `badge: { count?, tone, label, reason? }` or `badge: null` | `badge` | <ul><li>`count`: an integer from 0 to 999, or absent for a dot.</li><li>`tone`: `info`, `warning` or `danger`.</li><li>`label`: required; the tooltip and the accessible name.</li><li>`reason`: a token from §17.</li><li>`null` clears the badge.</li><li>The host shows it on that tab only, and MAY hide reasons it already covers itself, for example `password-expiry`.</li><li>Not persisted: it clears when the frame unloads.</li></ul> |
| `dock:results` | `requestId`, `items: [{ kind, label, detail?, path }]` | `search` | <ul><li>Exactly one reply per `dock:search`, possibly empty, with no streaming.</li><li>`kind` comes from an open token set (§17). The host groups results by it and labels each group "<tab name> · <kind>".</li><li>At most `min(search.maxResults, 20)` items.</li><li>Navigation only: no actions, and no secrets or sensitive attributes in `label` or `detail`.</li><li>The host drops replies that are late (§11.4) or that don't match its latest `requestId`.</li></ul> |
| `dock:shortcut` | `name`: `"search"` | `shortcuts` | <ul><li>The app sends it on Ctrl+K (Cmd+K on Apple systems) instead of opening its own palette. On Apple systems, plain Ctrl+K inside a text field is left alone.</li><li>The host opens its palette only while that frame has focus.</li></ul> |
| `dock:resize` | `height` (integer, CSS pixels) | `surfaces` | <ul><li>Surface frames only. The content height the surface needs.</li><li>The host sets the frame's height, clamped to at least the surface's `minHeight` and at most a maximum of its own (4,000 px RECOMMENDED).</li><li>It never changes the frame's width or position, so a surface can't grow over the host's own UI.</li></ul> |
| `dock:open` | `path` (§9) | `surfaces` | <ul><li>Surface frames only. "Show this page in the app's docked tab", for example from an "All security settings" link.</li><li>The host checks the path (§9) and opens the tab that docks this app origin at that path, the way it follows its own deep links: through `dock:navigate` when that tab is loaded and granted `navigate` (so the app's §8.1 denylist applies), otherwise by loading the tab's frame at that path.</li><li>The host ignores it when the person can't open such a tab. It never navigates the host's own window anywhere else.</li></ul> |

### 8.3 Surfaces

A **surface** is a small page of the app that the host shows inside one of its own pages, in a borderless frame, so
that the app's part of a task sits where people look for it. For example, the app's password card on the host's
account page.

- **Declared** in the manifest's `surfaces` (§11.2): a name, the path of the page, and a `minHeight`.
  - Standard names (§17): `account.profile` (the signed-in person's profile details), `account.security` (their
    password and sign-in security) and `admin.user` (one person's directory actions, for the host's user editor).
  - A host shows a surface only where its own page has a place for that name, and ignores names it doesn't know.
- **Granted per surface** at pairing (§10): the `surfaces` capability, plus each surface the admins approved.
- **Who sees it.** The host shows a surface only to people who can open the app's docked tab, and `admin.user` only in
  its own admin pages.
- **The frame** has the same attributes as the docked tab's (§13.4): the same sandbox, extras, `allow`,
  `referrerpolicy` and `name`. It's loaded straight from the app origin plus the surface's `path`, with nothing added:
  the app knows which surface it is from its own route. The host labels the frame's box with the tab's name and icon.
- **Handshake.** Each frame runs its own handshake per document (§7.8). The welcome's `granted` lists `surfaces`, plus
  `theme` when granted; the other capabilities don't apply in a surface frame, and the host ignores their messages
  from it. Then the host sends `dock:context`.
- **Size.** The frame starts at `minHeight`, and follows `dock:resize` within the host's clamp. It's as wide as the
  host's layout makes it.
- **No hello.** If no valid hello arrives within 4 s of a surface frame's `load`, the host removes that surface from
  its page, or replaces it with a compact "Open <tab name>" link, and MAY re-check the pairing (§10.7). It never
  leaves a box around a refused frame.
- **Signed out.** A surface MUST NOT show anyone's data without the app's own session. Without one, it shows a compact
  "Sign in to <app>" prompt: in the frame when the §12.2 exception is enabled for that host (judged as in §12.2, from
  the welcome's origin), otherwise as a button that opens the app's sign-in at the top level (§12.2).
- **The app decides everything.** Who is signed in, what they may see and change, and what a `subject` resolves to are
  the app's own decisions. A subject the person can't read, or that doesn't exist, shows the same neutral "Not
  available here", so the surface never tells the two apart.

### 8.4 Status reads

With `status`, the host shows a few facts about directory accounts in its own UI, read-only, for example a "Locked"
column in its user list, or "Password expires in 12 days" on the person's own account page. It reads them from the
app, from the person's own browser, with the person's own rights in the app.

- **Declared** in the manifest as `status: { path }` (§11.2), and granted per pairing as the `status` capability
  ("Share account status with <host>"). The path has no query or fragment; a manifest whose `status.path` has one fails validation (§11.4).
- **The request.** Only from a host page in the browser, never from the host's server:

  ```js
  fetch(appOrigin + statusPath + '?ids=' + ids.join(','), {
    credentials: 'include', headers: { 'Dock-Request': '1' } })
  ```

  - `ids` is up to 100 `objectGUID`s (§6), comma-separated, or `self` for the signed-in person.
  - The `Dock-Request: 1` header makes the request preflighted, so the app's CORS answer decides before anything
    runs. GET only, with no body and no other parameters.
  - The host asks for the accounts its page shows, and only from its admin pages, or with `self` from the person's
    own account pages. It SHOULD batch, and keep to a few requests a minute.
- **The app MUST, for the preflight** (`OPTIONS`, which carries no cookies and no `Dock-Request` header): decide only
  from `Origin` (a paired host granted `status`), `Access-Control-Request-Method: GET` and
  `Access-Control-Request-Headers` naming only `dock-request`. If they fit, answer `204` with the exact origin,
  `Access-Control-Allow-Credentials: true`, `Access-Control-Allow-Methods: GET`,
  `Access-Control-Allow-Headers: Dock-Request` and `Vary: Origin`; otherwise answer without CORS headers.
- **The app MUST, for the GET:**
  - refuse one without `Dock-Request: 1`, or whose `Sec-Fetch-Site` is missing or anything but `same-site`, so
    `status` works only for a host on the same site, from that host's pages. Browsers send `Sec-Fetch-Site` only over
    https (and to localhost), so `status` needs an https app and host; the host doesn't offer it otherwise;
  - require its own session: without one, answer `401`. With one, answer `self` for anyone signed in. Return another
    account only when the app lets the signed-in person **manage** it (an admin console or helpdesk scope, say, not
    merely read it in a directory) **and** the app allows its admin areas for that host. Any other id is simply absent,
    so "doesn't exist" and "no rights" look the same. Reading rights aren't enough: many apps let everyone browse the
    directory, and status would then show everyone's MFA and recovery gaps;
  - rate-limit per session (`429` over the limit), and send `Cache-Control: no-store`;
  - send the same CORS headers on every answer to a granted origin, `401` and `429` included, so the host can tell
    them apart;
  - return only the fields below: never recovery addresses, phone numbers, security answers or authenticator
    details.
- **The answer** is JSON, `{ "users": [ … ] }`, one object per account it may show:

  | Field | Type | Meaning |
  |---|---|---|
  | `id` | `objectGUID` (§6) | The account; for `ids=self`, the signed-in person's |
  | `locked` | boolean | Locked out now |
  | `lockedUntil` | RFC 3339 UTC time, optional | When a lockout ends, if known |
  | `disabled` | boolean | The account is disabled |
  | `passwordExpiresAt` | RFC 3339 UTC time, or `"never"` | When the password expires; absent when unknown |
  | `mustChangePassword` | boolean | Must change it at next sign-in |
  | `recoveryReady` | boolean | Meets the app's recovery policy |
  | `mfaEnrolled` | boolean | Has a second factor in the app |
  | `lastSignIn` | `YYYY-MM-DD`, optional | Last sign-in, to the day, and approximate: Active Directory's `lastLogonTimestamp`, for one, can be up to 14 days behind. Hosts show it as "about" |
  | `protected` | boolean | A protected account: changes happen in the app itself |

  Only `id` is required. Any other field may be absent, which means "unknown, or not shown to you", and the host shows
  nothing for it. Unknown fields are ignored. An object with a field of the wrong type is dropped.
- **The host MUST:**
  - fetch and render the facts with its own page script, into its page, as text. On pages its server renders or
    drives (server-side interactive UI, say), the facts still go from the fetch straight into the page's DOM, which
    the server never reads back;
  - show them read-only, next to its own data, labelled as coming from the app;
  - for `self`, show the answer only when its `id` is the host's signed-in person's `objectGUID`. Otherwise the app's
    session is someone else's, and the host shows "You're signed in to <app> as someone else" instead. For accounts
    that aren't from the directory, the host doesn't read `self`;
  - on `401`, show "Sign in to <app> to see status" instead. It opens the manifest's `signin` link (§11.2), or the
    app origin plus `embed.url` without one, at the top level in a new tab, and the host reads status again when its
    page gets focus back or becomes visible;
  - keep the answers in the page: never send them to its own server, store them, or pass them to another app.
- **The host's server** never holds an app credential for `status` in 1.1.
- **The host's own CSP** needs `connect-src` to allow the app origin for the fetch (§13.3).

Informative, future work: once the app is the host's OpenID Connect provider, a later revision may define a
server-side read with the signed-in admin's own short-lived access token (an app-defined scope, such as SHIP's
`ship.status.read`), for server-side filters: a delegated token that ends with the admin's session, never a standing
service credential. The person's own status could then come as claims in their ID token or from userinfo. Until such a
revision, every rule above applies unchanged, and no status read comes from the host's server.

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

**One docked tab per app origin** (since 1.1). The app keeps one approval per `host_origin`, so a host docks a given
app origin in at most one tab, and that tab's grants also govern the app's surfaces and status reads. Pairing that
origin again is re-approval of the existing tab (§10.9) only when the manifest's base path and `id` match that tab's
snapshot. Otherwise, including a second app under another sub-path of the same origin (§11.1), the host refuses and
tells its admin which tab already docks that origin.

1. **The host admin starts.** They enter the app's address. The host fetches the manifest (§11.4) and shows:
   - the app's name, icon, description and **origin**;
   - the requested capabilities, each with a sentence on what it shares and a checkbox;
   - with `surfaces`, each surface the host has a place for, with where it would appear and a checkbox;
   - with `status`, which pages would read account status from the app, and which facts (§8.4), with a checkbox;
   - a host-side option, "Tell <app> which directory account is signed in here", for `dock:welcome`'s `subject`
     (§8.1). It isn't a capability: the app doesn't approve it, and only the host's admin decides;
   - the requested browser permissions, each with a checkbox (only those on the host's allowlist, §17);
   - the requested extra sandbox tokens (`embed.sandbox`, §13.4): a checkbox only for allow-listed tokens
     (`allow-downloads`, `allow-modals`); any other token is shown as "not grantable" and ignored;
   - a same-site warning where it applies (§13.1);
   - any cookie-scope warning (§13.5).

   The admin ticks what to grant.
2. **The host sends the admin to the app.**
   - It creates `state`: at least 128 random bits, base64url.
   - It stores `state` server-side, bound to the admin and their session, the app origin, the manifest snapshot and the
     ticked capabilities, surfaces, permissions and sandbox tokens and the `subject` choice, for 10 minutes and single
     use.
   - It opens the manifest's `pairing.url` **at the top level**, never in a frame or a popup it controls:

   ```
   <pairing.url>?dock=1&host_origin=<origin>&host_name=<name>&return_uri=<origin>/<fixed path>
                &state=<state>&capabilities=<space-separated tokens>
                [&surfaces=<space-separated surface names>][&permissions=<space-separated tokens>]
   ```

   `surfaces` is sent when `surfaces` is among the capabilities. `permissions` lists the browser features the host
   would delegate in the frame's `allow` (§13.4), so the app's admin sees them; the app doesn't return it, because
   its own `Permissions-Policy` decides what its pages may use. Both are new in 1.1, and a 1.0 app ignores them.

3. **The app's admin approves.** The app MUST:
   - serve its approval page with `frame-ancestors 'none'` and `X-Frame-Options: DENY`;
   - require a signed-in app admin with a recent sign-in;
   - show `host_origin` prominently;
   - show each requested capability with what it shares, and let the admin approve a subset; the same for surfaces;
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
   - redirects with 303 to `<return_uri>?state=<state>&result=allowed&capabilities=<approved tokens>`, plus
     `&surfaces=<approved surface names>` when `surfaces` was requested.

   On `result=allowed` the app always sends `capabilities`, empty if it approved none, and `surfaces` likewise when it
   was requested. Otherwise it redirects with `result=denied` or `result=error` and neither. It adds nothing else, and
   never approves automatically.
4. **The host finishes.** The host MUST:
   - consume `state`: same session, still an admin, not expired, used once, compared in constant time;
   - ignore every other parameter except `result`, `capabilities` and `surfaces`;
   - grant only the **intersection** of what it asked for and what came back, so a forged return can only narrow
     grants. An allowed return without `capabilities` grants nothing, and one without `surfaces` grants no surface;
   - **verify**, with no credentials, that the app allows it: one GET of the embed URL whose CSP `frame-ancestors`
     allows the host origin. Apply §11.4's who, how and where rules and its 64 KiB read limit, except that redirects
     are followed only when they stay on the exact app origin (scheme, host and port), at most 3. Don't apply its
     format rules: the embed URL is a normal HTML page, so the host inspects only the response headers. The host MAY
     send `Sec-Fetch-Dest: iframe` and the other Sec-Fetch headers. The app MUST answer the same `frame-ancestors`
     either way, and the host judges the final response after redirects;
   - run the same check on each granted surface's `path`. A surface that fails isn't granted, and the docking itself
     still succeeds;
   - only then create or update the docked tab, with the permissions, sandbox tokens and `subject` choice bound to
     `state`.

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
9. **Re-approval in place** (since 1.1). To change what an existing docking may do, for example to add a surface or a
   permission the app now asks for, a host MAY run steps 1 to 4 again for the same tab, without undocking it.
   - The app treats a request from a `host_origin` it's already paired with as a replacement: what its admin approves
     now replaces that origin's capabilities, surfaces and options, which can also be fewer than before.
   - The app's approval page starts from that host's current approval. In particular, the §12.2 exception starts
     ticked only if it's on for that host now: a re-approval never turns it on by default.
   - On `denied` or `error`, the app keeps the previous approval unchanged.
   - The host keeps the tab's previous grants and `subject` choice until step 4 succeeds, then replaces them with the
     new intersection and choice.

## 11. The app manifest

### 11.1 Nature
- **Location.**
  - The manifest is served at `https://<app origin>/.well-known/dock-app.json`.
  - For an app under a sub-path, it's served under the app's base path, and the host asks the admin for that base.
    Since a host docks one app per origin (§10), two apps sharing an origin can't both be docked by one host.
- **Static, public and anonymous.**
  - It describes what the app **can** offer.
  - It MUST NOT contain secrets, per-user data, rights-specific data, or build and commit details beyond `version`.
  - The live, rights-filtered state arrives over the message channel after sign-in (§8.2).

### 11.2 Fields

| Field | Type and limits | Meaning |
|---|---|---|
| `manifestVersion` | `1` | The format of this file |
| `supportedVersions` | integers (1-8) | Wire versions (§4) |
| `id` | token. Reverse-DNS recommended | Stable app id. It grants nothing: a host uses it only to tell re-approval of its docked tab from a different app on the same origin (§10) |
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
| `links` | ≤ 8 of `{ rel, path, label? }` | Well-known pages (`account`, `password`, `help`, `status`, and since 1.1 `signin`) a host may link to from its own UI |
| `search` | `{ maxResults: 1-20, timeoutMs: 100-1500, minQueryLength: 1-10 }` | Defaults: 10, 1,000, 2 |
| `surfaces` | object, ≤ 8 entries: `{ "<surface name>": { path, minHeight? } }`. `minHeight`: 0-2,000, default 80 | The app's surfaces (§8.3). Display only: no `requires`, and the app decides what each shows. Since 1.1 |
| `status` | `{ path }` | Where the host's browser reads account status (§8.4). Since 1.1 |
| `pairing.url` | path | The approval page (§10) |
| `oidc` | `{ issuer?: https URL, redirectPath?: path }` | **Information only, for later.** A host never sets up trust from it automatically |
| `homepage` | https URL (any origin) | Shown to admins as text, never as a link inside the docked UI |
| `agent` | `{ mcp?: path, openapi?: path }` | **Discovery only, since 1.1.** Where the app describes itself to automation: an MCP endpoint and an OpenAPI document, on the app's own origin. A host MAY show them to its admin. It never connects to them, sends credentials to them or grants anything from them automatically |

- Unknown fields are ignored.
- Every `path` follows §9 against the app origin.
- An icon `src` is a path (§9), resolved against the app origin. Absolute URLs aren't allowed, so icons always come
  from the app's own origin.
- The JSON Schema is `dock-app.schema.json`, and `example-dock-app.json` is an illustrative example, including fields that are planned for SHIP rather than live.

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
  - A changed `id` or base path means a different app: the host doesn't take the update, and docking it means
    undocking the existing tab first.
  - New capabilities, new surfaces, new allow-listed permissions or sandbox tokens, or a change to `embed.url`'s
    origin, need approval again; for new capabilities or surfaces, that means pairing again, which a 1.1 host MAY do in
    place (§10.9). A changed surface `path` is checked again (§10.4) before it's used. Tokens and surface names the
    host ignores never trigger approval.
- **Search timeout.** The host enforces `min(search.timeoutMs, 1500)` ms.

## 12. Security requirements

### 12.1 Host MUST
- Refuse to dock an app on the host's own origin, and refuse an opaque (`null`) origin.
- Load the app straight from its origin: never proxied, never injected.
- Frame it with the attributes in §13.4.
- Never send the user's identity, the host's session data, other tabs' names, or other apps' messages to an app. The
  exceptions are both called `subject`, and both carry only an `objectGUID` (§6):
  - `dock:context`'s (§8.1) names the directory object an admin page of the host is about (which may be the admin's
    own account), and goes only to a granted `admin.user` surface frame, never to `account.*` surfaces;
  - `dock:welcome`'s names the host's signed-in person, as an account-mismatch hint, only for directory accounts and
    only when the host's admin chose it at pairing.

  A `status` read (§8.4) sends the `objectGUID`s on an admin page of the host, from the admin's browser to an app
  granted `status`.
- Keep each app's effects to its own tab, and label app content with the tab's name and icon.
- Render app text as text only, in a bounded area of its chrome. Never in account, admin or banner areas. Surfaces
  (§8.3) aren't app text in the host's chrome: they're the app's own framed pages, each in a bounded box labelled
  with the tab's name and icon, which the app can't draw outside of.
- Never ask for the host's own password inside a tab pane. The host's sign-in is only ever top-level.
- Not let its session, or any credential it accepts, reach the app's host. If a parent-domain cookie would, the host
  MUST say so at connect and require explicit acceptance (§13.5).

### 12.2 App MUST
- Accept host messages only from `window.parent` and a paired host origin, and only after `welcome`.
- Never execute, evaluate, or render as HTML anything that comes from the host.
- Validate every path (§9), and ignore host navigation to the targets listed in §8.1.
- **Never take a password inside a frame**, except as below.
  - Every **page that takes a password** opens at the top level, in a popup or a new tab, at the app's own address.
    That covers sign-in (including any second step), change password, set a new password, registration, and links
    that set a password for someone else.
  - Inside the frame, such a page is replaced by a button that opens it.
  - When the user finishes, the top-level page tells the frame, and the frame reloads.
- **Exception: framed passwords, per paired host** (since 1.1).
  - An app MAY take passwords and run sensitive actions inside a frame for a paired host, only when the app's own
    admin explicitly enabled it for that host, at the app. It's decided host by host. The app MAY offer it pre-ticked
    when pairing a same-site https host, but never for a cross-site or http host.
  - The app then MUST:
    - send in `frame-ancestors` of its password pages only the hosts it's enabled for, so the browser enforces it;
    - on pages that other paired hosts may also frame (an admin page with a reset button, say), decide whether a
      sensitive action runs in the frame from the origin of the `dock:welcome` it received: only for a host the
      exception is enabled for, and at the top level (§12.3) until a welcome from such a host arrives;
    - guard sensitive submits against clickjacking: a trusted pointer or keyboard event, the document focused, and the
      frame visible for at least 500 ms; otherwise the submit doesn't go through. "Visible" means IntersectionObserver
      v2 reporting `isVisible` throughout. Where the browser can't report that (it can't see what covers the frame),
      the app MAY use intersection and page visibility instead, and then MUST ask for step-up on that submit even
      where it otherwise wouldn't;
    - require step-up as it would at the top level, plus a second factor where the person has one. When that factor
      can't run in the frame (a passkey or security key, §17), the action falls back to the top-level flow;
    - keep its pairing pages, the settings that change framing or admin trust, first-run setup and session-revocation
      links never framed;
    - still ignore host `dock:navigate` to sign-in, links that set a password, registration, pairing, the other
      never-framed pages above, and sign-out (§8.1);
    - inside a frame, replace each never-framed page with a button that opens it at the top level, also when the app
      reaches it by client-side routing, where `frame-ancestors` isn't checked again.
  - Where this list says "top level" elsewhere in this document (§12.3, §13.3, §16), the exception applies for that
    host only.
- **Not rely on `window.opener`** for that signal. With COOP on either side, `window.opener` is null (§13.2).
  - Use a same-origin `BroadcastChannel`, or `storage` events. They work because the frame and the popup share an origin
    and, when host and app are same-site, a storage partition.
  - `opener.postMessage` to the app's own origin MAY be tried as an optional fallback.
  - If no signal arrives, the frame offers "Finished? Reload".
- Serve its pairing and approval page unframeable (§10).
- In a surface (§8.3), show nobody's data without its own session, and treat `dock:context` as a hint resolved with
  the signed-in person's own rights.
- Answer `status` reads (§8.4) only as that section says: CORS for granted host origins only, same-site, a session,
  `self` plus only accounts the person may manage where the app allows its admin areas for that host, and only the
  listed fields.
- Keep `dock:results` to names and kind-level details, with no secrets (passwords, keys, recovery data) and no sensitive
  attributes.

### 12.3 App SHOULD
- Prefer phishing-resistant sign-in (passkeys). Passkeys inside a frame are left to a later revision (§17); until
  then they run at the top level.
- **Run sensitive actions only at the top level**, even where the app allows its admin areas inside a frame, unless
  the §12.2 exception is enabled for that host, with its click guard, step-up and second factor.
  - Examples: resetting someone else's password, revealing secrets, changing delegation, saving security settings.
  - A compromised host can cover the frame with misleading UI and steer clicks.
  - Some actions SHOULD stay top-level even under the exception, where clickjacking pays off most: delegation,
    bulk imports and revealing other people's secrets, such as recovery keys.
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
| CSP `frame-ancestors` | MUST: `'self'` plus any explicitly configured origins | MUST: `'self'` plus paired host origins; a surface's page lists only hosts granted that surface. Pairing pages and the other pages §12.2 keeps never framed: `'none'`. Password pages: `'none'`, or `'self'` plus only the hosts the §12.2 exception is enabled for |
| CSP `frame-src` | SHOULD: limited to its tabs' origins where it can | As the app needs |
| CSP `connect-src` | SHOULD: `'self'`, plus only the origins of apps granted `status` (§8.4) on the pages that read it | As the app needs |
| `X-Frame-Options` | SHOULD: `SAMEORIGIN` when nothing else may frame it | SHOULD: `DENY` on pairing pages and the other pages §12.2 keeps never framed, and on password pages unless the §12.2 exception applies. Leave it out where paired hosts may frame |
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

Surface frames (§8.3) use the same attributes as the docked tab of their app.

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
| **The app** (server or scripts) | <ul><li>Write text into its own tab's sections, title, badge and palette group.</li><li>Change the host's `#<tab>/…` address with `replaceState`.</li><li>Ask for the palette while focused.</li><li>Show anything inside its own pane, including a fake "host sign-in" (users learn that the host never asks for its own password in a pane, §12.1).</li><li>With no `sandbox` (first-party), navigate the host's top window after a click.</li><li>With surfaces: show anything inside its surface boxes on the host's account and admin pages (each labelled with the tab's name), resize them within the host's clamp, and open its own docked tab at a path.</li></ul> | <ul><li>Read the host's DOM, storage or other tabs (cross-origin, `Origin-Agent-Cluster`).</li><li>Receive the host's session cookie (§13.5), unless the admin accepted the weaker-isolation exception at connect.</li><li>Toss cookies into the host, if the host uses `__Host-` cookies (§13.5).</li><li>Run code in the host, open windows through it, or reach other apps' messages.</li></ul> |
| **The host** (server or scripts) | <ul><li>Point the frame at any app page by setting its `src` directly. The §8.1 denylist only governs `dock:navigate` messages. Pairing and approval pages stay safe because the app makes them unframeable. Password pages do too, unless the app's admin enabled the §12.2 exception for this host: then they can be framed, and the click guard, step-up and second factor stand between steered clicks and a change. Sign-out and other actions are safe only if the app requires a POST with CSRF protection or a confirmation (§12.3).</li><li>Send any `subject` to an `admin.user` surface. The app resolves it with the signed-in admin's own rights, so it learns nothing the admin couldn't see in the app.</li><li>With `status` granted, read the §8.4 facts about the person in front of it, and about the accounts they may manage in the app where the app allows its admin areas for this host, while they have an app session.</li><li>Run `search` as the signed-in user, within the coverage the app's admin approved at pairing.</li><li>Cover the frame and steer clicks on non-sensitive pages.</li><li>Swap the pane for a look-alike of the app. Without the §12.2 exception, a password prompt there stands out. With it, a look-alike password form in the pane is believable, and what's typed into it goes to the host, not the app: the exception trades that cue away, which is why it's per host and the app's admin decides.</li></ul> | <ul><li>Read the app's pages, cookies or storage.</li><li>Receive the app's session (§13.5 no cross-delivery, which has no exception for apps; host-only `__Host-` recommended).</li><li>Make the app take a password in a frame, or run sensitive actions there, unless the app's admin enabled the §12.2 exception for it.</li><li>Even with the exception: read what's typed in the frame, or get past the app's click guard, step-up and second factor.</li><li>Pair with the app by itself (top-level approval by the app's admin).</li><li>Change the app's pairing list.</li></ul> |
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
  `clipboard-write` unless more is needed.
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
  pages are never framed, and password pages only for a host the app's admin enabled the §12.2 exception for.
- **Signing out together.** Once the app is the host's OpenID Connect provider, the host (the relying party) ends the
  app's session on sign-out through RP-initiated logout at the app, and the app (the provider) ends the host's through
  back-channel logout when someone signs out of the app. Until then, a docked app keeps its own "Sign out of <app>"
  inside its account page, and the host's sign-out leaves the app's session alone.
- **Framed passwords.** Turn the §12.2 exception on only for a same-site https host you run yourself, and plan to
  move the host's own sign-in to the app as its identity provider, so the host holds no directory password at all.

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
- A11. Every page that takes a password opens at the top level, unless the §12.2 exception is enabled for that host
  with all its conditions. It never relies on `window.opener`.
- A12. Sensitive actions run only at the top level, unless the §12.2 exception is enabled for that host, with its
  click guard, step-up and second factor.
- A13. Never loads host code. `dock.js` is vendored and pinned.
- A14. Sends the §13.3 headers. Its session cookie is `HttpOnly`, `Secure` and `SameSite=Lax`, and never reaches the host's host (§13.5); host-only `__Host-` is recommended.
- A15. Standalone, and when framed without a Dock host, works as before.
- A16. With `surfaces`: each surface page lists only hosts granted it in `frame-ancestors`, does its own handshake,
  sends `dock:resize` and `dock:open` only within the limits, shows nobody's data without a session, and treats
  `dock:context` as a hint (§8.3).
- A17. With `status`: CORS only for granted host origins, `Dock-Request` and same-site required, `401` without a
  session, `self` plus only accounts the person may manage where admin areas are allowed for that host, rate limits,
  `no-store`, and only the §8.4 fields.
- A18. Treats `dock:welcome`'s `subject` as a hint, and shows "signed in as" with "Switch account" when its session is
  someone else's. Validates a theme `accent` before deriving anything from it.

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
- H8. Sends no user identity or other tabs' data to apps, apart from the `subject`s and `status` reads §12.1 allows.
  Search queries go only to granted apps (§12.4).
- H9. Its session cookie is `HttpOnly`, `Secure` and `SameSite=Lax`, and never reaches the app's host (§13.5), or the
  admin accepted the weaker-isolation exception explicitly at connect and the pairing is shown as "weaker isolation".
- H10. Sends the §13.3 headers. Never asks for its own password inside a pane.
- H11. "Open in a new window" is always available for a docked tab.
- H12. With `surfaces`: shows only granted surfaces, only to people who can open the docked tab, with the §13.4
  attributes, a handshake bound to each frame, a clamped height that never changes width or position, and a label
  with the tab's name and icon (§8.3).
- H13. Docks one app per origin, in one tab at most; pairing it again is re-approval only for the same base path and
  `id`. Re-approval in place keeps the old grants until the new pairing's check succeeds (§10.9).
- H14. With `status`: reads only from its pages in the browser, at most 100 ids a request, shows the answers
  read-only and keeps them in the page, shows `self` only when it's the host's own person, and shows "Sign in to <app>
  to see status" on `401` (§8.4).

## 17. Registered tokens

These are open sets. New values arrive with a document revision.

| Set | Values in 1.1 |
|---|---|
| Capabilities | `theme`, `navigate`, `sections`, `badge`, `search`, `shortcuts`; since 1.1 `surfaces` and `status` |
| Surface names (since 1.1) | `account.profile`, `account.security`, `admin.user`. Hosts ignore names they don't know |
| `subject.kind` (since 1.1) | `user` (`id`: the directory object's `objectGUID`, §6). A host whose directory has no `objectGUID` (OpenLDAP's `entryUUID`, say) doesn't send `subject` |
| Result `kind` | `page`, `person`, `user`, `group`, `device`, `document`, `media`, `item`. Unknown kinds are grouped under the token itself. **`action` is reserved and MUST NOT be used in 1.x** |
| Badge `reason` | `password-expiry` (`warning` while inside the app's notice window, `danger` once expired); `recovery-missing` (`info`); `mfa-setup`; `approvals`; `updates`; `other` |
| Section `requires` (a hint) | `signed-in`, `admin`. Apps MAY use others. Hosts treat unknown values as "don't show before the live list" |
| Link `rel` | `account`, `password`, `help`, `status`; since 1.1 `signin` (the app's sign-in page, opened at the top level) |
| Shortcut `name` | `search` |
| Browser permissions a host MAY grant | `clipboard-write`, `fullscreen`. Granted per pairing, and delegated in the frame's `allow` only (§13.4) |
| Browser permissions reserved for a later revision | `publickey-credentials-get`, `publickey-credentials-create`. Passkeys inside a frame are left to a later revision; until then apps run passkey ceremonies at the top level, and hosts don't grant either. A host with a stored pairing that still lists `publickey-credentials-get` (granted under 1.0) ignores it: it drops the grant and leaves it out of the frame's `allow`. An app leaves both out of `embed.permissions`, and a host ignores them there |

## 18. Implementer notes for the first pair (informative)

- **SHIP** advertises:
  - capabilities: all six of 1.0 today; `surfaces` and `status` are planned for SHIP 1.2 and later;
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
- **SHIP 1.2 (planned)** implements the §12.2 exception as a per-host option, "Account and password pages", next to
  the console flag. At pairing it starts ticked for same-site https hosts and unticked otherwise; existing pairings
  start off.
  - With it on, the password pages and `/me` with its tabs are framed for that host; for hosts that also have the
    console, admin password resets, new or copied users, family accounts and most of `/settings` too.
  - Never framed for any host: `/connect/dock`, the `/settings` panels that change trust (embedding and Dock, admin
    access networks, Entra sign-in, hosting and the broker connection), `/setup`, `/secure-account`, delegation,
    bulk import, BitLocker key search, and the Microsoft sign-in start and callback.
  - SHIP decides in-frame or top-level from the welcome's origin, and stays top-level until a welcome arrives from a
    host with the option; never-framed pages reached by client-side routing become the top-level button.
  - Sensitive submits carry SHIP's click guard; without IntersectionObserver v2, SHIP asks for step-up on every guarded
    framed submit. Framed changes ask for an authenticator code where the person has one,
    and every framed sensitive action is audited with the host origin.
- **SHIP's surfaces (planned)** are `account.profile`, `account.security` and `admin.user`. For `admin.user`, SHIP
  accepts only an `objectGUID` subject. Protected accounts show their status read-only, with "Manage in SHIP" for
  changes, which opens SHIP at the top level.
- **SHIP copies** recovery codes, authenticator keys and set-password links, so it asks for `clipboard-write`.
- **HomePort** hides `password-expiry` badges while its own password-expiry banner shows.

## 19. Where this document lives

- **Now.** While version 1 settles, the canonical copy is HomePort's `docs/dock/` (this folder). SHIP links to it, or
  keeps an identical copy, and records "Dock protocol 1, revision 1.1.0" in its own contract file.
- **Later.**
  - When `dock.js` first ships, the folder moves unchanged to a standalone repository (proposed name:
    `joshlove007/dock-protocol`).
  - There it gets tagged releases of the spec and schema, `dock.js` (with SHA-256 and Subresource Integrity values for
    vendoring), the static test host, a conformance test suite, and the provisional IANA registration of the
    `dock-app.json` well-known URI.
  - HomePort and SHIP then point to a tagged release.
- **Stable identifiers.** The schema's `$id` is a URN, so it doesn't change when the folder moves.

## Changes

- **1.1.0** (2026-12-22). Additive, except one withdrawn browser permission (§4, §17); wire version 1 and manifest
  format 1 are unchanged.
  - §2.8: one product when docked, two when not. A docked app SHOULD render a docked layout after a valid welcome and
    its full layout otherwise; surfaces always use the docked layout; navigation stays in the dock; and the host shows
    the app's title and sections in its chrome, drops its "not loading" hints after the hello and lifts its loading
    cover as §7.6 says.
  - §12.2: an exception lets an app take passwords and run sensitive actions inside a frame for a paired host, when
    the app's own admin enabled it for that host, with a click guard, step-up and a second factor, and with
    pairing, trust settings, setup and session-revocation pages still never framed. §8.1's navigate denylist, §12.3,
    §13.3, §13.6, §14 and A11 and A12 follow it.
  - §8.1, §12.2: the pages the exception keeps never framed are also off-limits to `dock:navigate`, and are replaced
    by a button inside a frame, client-side routes included.
  - Surfaces (§8.3): the `surfaces` capability and manifest field, standard names `account.profile`,
    `account.security` and `admin.user`, the messages `dock:resize`, `dock:context` and `dock:open`, one handshake per
    surface frame, and a sign-in prompt instead of data without a session. Pairing asks for and returns `surfaces`, and
    the host checks each surface page's framing (§10). A16, H12.
  - Re-approval in place (§10.9): a host may pair an already docked tab again, and the app replaces that host's
    approval. A host docks an app origin in one tab at most (§10). H13.
  - `dock:theme` and `welcome.theme` take an optional `accent` (`#rrggbb`), so the host's accent carries into the app
    (§8.1, §2.1).
  - `dock:welcome` may carry `subject`, the host's signed-in directory person, as an account-mismatch hint, when the
    host's admin chose it at pairing (§8.1, §10.1, §12.1). A18.
  - Status reads (§8.4): the `status` capability and manifest field, a credentialed, preflighted browser GET of up to
    100 accounts or `self` (other accounts only where the person may manage them and the app allows its admin areas for
    that host), with fixed read-only fields, CORS only for granted hosts on the same site, and `401`
    shown as "Sign in to <app> to see status", with a new `signin` link `rel` for where that goes. A17, H14.
  - §14: signing out together, once the app is the host's identity provider (informative).
  - The manifest's optional `agent: { mcp, openapi }` field, for discovery only (§11.2).
  - Pairing may send `permissions`, the browser features the host would delegate, so the app's admin sees them (§10).
    `clipboard-write` and `fullscreen` stay grantable per pairing. `publickey-credentials-get` and `-create` are
    reserved until a revision defines passkeys in frames, and a host drops a stored `publickey-credentials-get` grant
    (§17). That's the one narrowing in 1.1, agreed with the only app that asked for it, which never used it.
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
