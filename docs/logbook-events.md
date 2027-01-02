# Logbook events

| | |
| --- | --- |
| Contract | 1.1 ([what changed](#changes-in-11)) |
| Status | Built in HomePort, with the shared vectors. |
| Owner | HomePort, which owns intake, the Logbook and alerts |
| Senders | Rigging first (its types: [Rigging #39](https://github.com/joshlove007/Rigging/pull/39), `docs/design-events.md`), SHIP's events-out next, later any docked app |
| Files | This page, [`vectors/pairing-words.txt`](vectors/pairing-words.txt), and `vectors/events-v1.json` ([section 11](#11-test-vectors), added with intake) |

HomePort's **Logbook** is where the apps in OwnWaters record what happened to them: a container that mounts the
Docker socket, a burst of failed sign-ins, a plan that was applied. Apps send these as signed events; HomePort checks
them, keeps them, shows them, and turns the serious ones into security alerts. The Logbook is separate from HomePort's
own audit log.

This page is the one contract every OwnWaters app that sends events uses: the envelope, the signature, pairing, keys, delivery, HomePort's
answers and what a sender does with each, the limits, and the event types every sender shares. Each sender's own
event types (their `data`, severity and subject) live in that sender's docs. Where a sender's doc and this page
differ, this page wins.

**Nothing in an event triggers an action in HomePort.** Events only make Logbook entries and notifications.

"Must" and "never" are requirements; "should" is a strong recommendation.

**Contents:** [1. Words](#1-words) ·
[2. Envelope and signature](#2-envelope-and-signature) · [3. Intake](#3-intake) ·
[4. Answers and what a sender does](#4-answers-and-what-a-sender-does) · [5. Pairing](#5-pairing) ·
[6. Rotation and revocation](#6-rotation-and-revocation) · [7. Delivery](#7-delivery) ·
[8. Shared event types](#8-shared-event-types) · [9. What HomePort shows and does](#9-what-homeport-shows-and-does) ·
[10. Threat model](#10-threat-model) · [11. Test vectors](#11-test-vectors) · [12. Versions](#12-versions) ·
[13. Open questions](#13-open-questions) · [Appendix: changes from Rigging's draft](#appendix-changes-from-riggings-draft)

## 1. Words

- **Sender kind** (or kind): what sort of app is sending, as a word of 1 to 16 letters `a-z`. HomePort derives it from
  the owner of the sender's `logbook:write` token ([section 5.1](#51-the-token)). The kinds today are `rigging`
  and `ship`; each later kind needs its own owner scope in HomePort first.
  `logbook` is reserved and is never a kind.
- **Install id**: 32 lowercase hex characters (128 random bits) that a sender makes on its first start and never
  changes.
- **Source**: one install of a sender, named `<kind>://<install id>`, for example
  `rigging://3f9e2c7a41b84d0c9e5f1a2b3c4d5e6f`.
- **Registration**: HomePort's record that pairs one source with one `logbook:write` token and the source's keys. It is
  `pending`, `approved` or `revoked`, and it is **live** while it is pending or approved and its token has been neither
  revoked nor reached its expiry. (A token refused only for a while, because its address is locked out or its Admin is
  disabled, doesn't end a registration.)
- **Intake**: HomePort's routes under `/api/admin/v1/logbook/`.
- **received**: HomePort's clock when it has finished reading a request's body.

## 2. Envelope and signature

### 2.1 The request

```http
POST /api/admin/v1/logbook/events HTTP/1.1
Host: homeport:8080
Authorization: Bearer hp_...
Content-Type: application/cloudevents+json
Logbook-Signature: keyid="k7Vq2xN4pL8sR1tY6wZ0aA", sig="<86 base64url characters>"

{"specversion":"1.0","id":"8f3c2a1e5b7d4c09a6e1f2b3c4d5e6f7","source":"rigging://3f9e2c7a41b84d0c9e5f1a2b3c4d5e6f",
"type":"io.rigging.exposure.changed.v1","subject":"host/9a1c3e5f7b2d4a6c8e0f/container/<64 lowercase hex>",
"time":"2026-12-22T14:30:05.123Z","datacontenttype":"application/json","severity":"alert","data":{"...":"..."}}
```

(The body is wrapped here to fit the page. What is sent is whatever bytes the sender signed.)

One request carries one event: a [CloudEvents 1.0](https://github.com/cloudevents/spec) event in structured mode,
whose JSON object is the whole body. There are no batches in 1.0.

- There is exactly one `Content-Type` header. Its value, after HTTP's usual trimming of leading and trailing
  whitespace, matches `^application/cloudevents\+json([ \t]*;[ \t]*charset=("utf-8"|utf-8))?$` without regard to ASCII
  case. So the only parameter allowed is `charset=utf-8`, and a trailing `;` is refused.
- There is no `Content-Encoding` header. HomePort doesn't decompress on intake routes.
- The body is at most 16,384 bytes. It must be UTF-8 without a byte order mark; a body that isn't is refused by strict
  parsing ([2.4](#24-strict-parsing)).
- `Authorization: Bearer` carries the source's `logbook:write` token. A session cookie never works on intake routes,
  and HomePort's antiforgery header, `Idempotency-Key` and ETags play no part on them.
- `Logbook-Signature` is described in [2.3](#23-signature).

Intake is at the base URL the Admin gives the sender. On a private Docker network that only the two containers share,
that can be `http://homeport:8080`; anywhere else it must be HTTPS ([section 10](#10-threat-model)).

### 2.2 Attributes

Every attribute is required except `subject`, `delivered` and `critical`. They may come in any order, and JSON whitespace between tokens is
allowed: the signature covers the bytes as sent, so the layout doesn't matter.

| Attribute | Exact form |
| --- | --- |
| `specversion` | `"1.0"` |
| `id` | 32 lowercase hex (128 random bits). It is the event's idempotency key: the same on every retry of the same event, and HomePort keeps at most one event per `(source, id)`, so retries can never make duplicates ([7.2](#72-acceptance-records)). An `id` names an event within its source: another source may use the same `id` for a different event. |
| `source` | `<kind>://<install id>`: a kind of 1 to 16 letters `a-z`, `://`, and 32 lowercase hex. Parsing checks only this form; step 8 of [section 3](#3-intake) checks that it is the registration's source. |
| `type` | `io.<namespace>.<area>.<what>.v<n>`: see below |
| `subject` | Optional. 1 to 256 characters from `a-z`, `0-9`, `/`, `.`, `_` and `-`, built only from the source's own ids, never from untrusted text. Each type says whether it has one, and its format. |
| `time` | When it happened, by the source's clock: `yyyy-MM-ddTHH:mm:ss.fffZ`, UTC, exactly three digits of fraction (24 characters), and a real calendar time (no February 30, no second 60). |
| `datacontenttype` | `"application/json"` |
| `severity` | `"info"`, `"warning"` or `"alert"`: the source's suggestion. [Section 9](#9-what-homeport-shows-and-does) says what HomePort does with each. |
| `data` | A JSON object, as [2.4](#24-strict-parsing) and the type allow |
| `delivered` | Optional, from any sender kind: a top-level CloudEvents extension attribute named `delivered` (lowercase), whose only allowed value is `"source"`. It says the source has already notified its own people about this event itself ([Who delivers an app's alerts](#who-delivers-an-apps-alerts)). Any other value is `invalid-envelope`. It's part of the body, so the signature covers it. |
| `critical` | Optional, from any sender kind: a top-level CloudEvents extension attribute named `critical` (lowercase), whose only allowed values are `"integration"` (exception A, the trust of the integration) and `"tier0"` (exception B, tier-0 changes). A sender must set it on its A/B exceptions and only on those ([Who delivers an app's alerts](#who-delivers-an-apps-alerts)). An event with `critical` always has `"severity": "alert"`. Any other value, or `critical` with another severity, is `invalid-envelope`. It's part of the body, so the signature covers it. |

**`type`** is `io.`, then three words and a version, separated by dots:

- `namespace` is the sender's kind, which is the kind of the token's owner (`io.rigging.*` for a `rigging`-owned token
  and its `rigging://` source), or `logbook` for the shared types of [section 8](#8-shared-event-types). Any other
  namespace is refused with `invalid-envelope` during parsing (step 7, before the `source` comparison of step 8), so a
  sender can only send its own types and the shared ones.
- `area` and `what` are each 1 to 32 letters `a-z`.
- `n` is an integer from 1, without a leading zero.
- A new shape of `data` gets a new `v<n>`.

For example `io.rigging.exposure.changed.v1` and `io.logbook.source.heartbeat.v1`.

### 2.3 Signature

**Keys belong to the source.** Each source has its own signing key, which the sender makes fresh for each
registration and can replace at any time by a rotation ([section 6](#6-rotation-and-revocation)). The private key never
leaves the sender: HomePort only ever holds public keys. No answer from HomePort (registration, status read, rotation
or error) carries anything secret: not the token, not a private key, and none of the values a request sent beyond the
public ids each answer lists.

**Keys** are ECDSA P-256. A public key travels as SubjectPublicKeyInfo in DER, with the algorithm `id-ecPublicKey`,
the named curve `prime256v1` (OID 1.2.840.10045.3.1.7) and an uncompressed point: exactly 91 bytes. Any other form (a
compressed point, explicit curve parameters, another curve) is refused when a key is registered or rotated in. In JSON
it's standard base64 with padding, 124 characters.

**`keyid`** is the first 16 bytes of SHA-256 over those 91 bytes, in base64url without padding: 22 characters.

**What's signed** for an event: the 17 ASCII bytes `logbook/event/v1` and a line feed (0x0A), followed by the request
body exactly as sent. Nothing is re-serialised, so neither side depends on how a JSON library escapes text.

**The signature** is ECDSA with SHA-256 over those bytes, in IEEE P1363 form (r, then s, 32 bytes each, 64 bytes in
all), in base64url without padding: 86 characters. HomePort accepts any valid signature; it doesn't require a low s.
ECDSA signatures are randomised, so signing the same bytes twice gives different signatures, and both verify.

**The `Logbook-Signature` header** appears exactly once (its name is case-insensitive, as in all HTTP), and its value,
after HTTP's usual trimming of leading and trailing whitespace, matches
`^keyid="[A-Za-z0-9_-]{22}", sig="[A-Za-z0-9_-]{86}"$`: both parameters, once each, in that order, with a comma and
one space between them, and nothing else. Both values must be canonical base64url: decoding and encoding again gives
the same text (so the unused low bits of the last character are zero). Standard base64 elsewhere in the contract
(`publicKey`, `newPublicKey`) must be canonical in the same way, with its padding.

**Other signing tags.** A key rotation is signed over `logbook/key-rotation/v1` and a line feed (24 bytes) followed by
its body ([section 6](#6-rotation-and-revocation)), and the pairing words hash starts with `logbook/pairing/v1` and a
line feed ([5.3](#53-the-six-words)). The different tags make sure that something made for one purpose can never pass
for another.

### 2.4 Strict parsing

HomePort parses the bytes whose signature it verified, never another copy. It refuses with `invalid-envelope` when:

- the body isn't valid UTF-8, or starts with a byte order mark;
- the body isn't a single JSON object ([RFC 8259](https://www.rfc-editor.org/rfc/rfc8259)) with nothing but
  whitespace after it;
- a member name isn't 1 to 64 ASCII letters and digits written without escapes (so `"\u0069d"` is refused, although
  it means `id`);
- a name appears twice in the same object, at the top level or anywhere inside `data`;
- a top-level member isn't one of the attributes of [2.2](#22-attributes), a required attribute is missing, or a value isn't in its exact
  form;
- any value anywhere is `null` (an optional member is left out instead);
- any number anywhere isn't an integer written without sign, fraction, exponent or leading zero, or is greater than
  2,147,483,647. So `1.0`, `1e2`, `-0`, `01` and `2147483648` are all refused. A type that needs another kind of
  number sends it as a string;
- a string holds a lone surrogate, written directly or through `\u` escapes;
- `data` nests more than 8 levels deep (`data` itself is level 1, and each object or array inside it adds a level);
- `critical` is present and `severity` isn't `"alert"` (for any type, known or not);
- the type is one HomePort knows, and `data` isn't exactly the members that type lists, each in its exact form, or the
  event's `severity`, `subject`, `critical` (present with the type's value, or absent) or `delivered` (a
  channel-change type never allows it) isn't what the type allows,
  or a rule the type states across its members fails.

"Exact form" here means syntax only: the forms in the tables of this page and of each type. Rules that compare a value
with HomePort's state (the registration's source, the current key, the generation) are steps of their own in the
check tables, with their own answers.

**Known and unknown types.** HomePort knows the shared types of [section 8](#8-shared-event-types) (the status at the
top says if one isn't built yet) and every sender type it has implemented from that sender's catalogue. A type it
doesn't know (a new type, or a newer version of a known one, such as a `v2` when HomePort knows `v1`) skips only the
per-type `data` check of the last bullet. Every other rule above still applies to it: the envelope (including `critical`
only on an alert), plain unescaped and unrepeated member names, integers only, no `null`, and at most 8 levels. It's
stored and shown generically ([section 9](#9-what-homeport-shows-and-does)), so a sender may start sending a new type
before HomePort knows it, and nothing is lost.

A sender must only send bodies that pass. HomePort keeps its own small parser held to the test vectors; it doesn't
depend on a sender's code, and a sender doesn't depend on HomePort's.

Everything after parsing (storage, display, notifications) uses the parsed object. HomePort also keeps the raw body,
`keyid` and `sig` with the entry, so the signature can be checked again later.

### 2.5 Names and untrusted text

**Names and ids only.** Events carry names and ids, never secrets: no passwords, recovery data (recovery codes, reset
links, answers to security questions), tokens, keys or session ids, in any member, untrusted or not. A sender that
can't be sure a piece of text isn't one of these leaves it out.

There are two kinds of text in `data`, with different limits:

- **Names the source owns** (the registration's `name`, a host name the sender's admin chose, an admin's user name):
  plain strings of 1 to 64 code points, under the character rules below.
- **Untrusted text**, which the source doesn't control (a container's name, an image reference, a mount path, a
  person's display name): an object with one member, `{"untrusted": "..."}`, whose string is 1 to 128 code points
  under the same character rules.

**Character rules:** no character in the general categories Cc, Cf, Co, Cs, Zl or Zp, and no space separator except
U+0020, which can't be first or last.

- The sender leaves an untrusted member out (never sends it empty or cut short) when the text fails these rules or
  looks like a credential by the sender's own check (a URL with user info, an access key, a token). The event keeps its
  ids, so it still says which thing it is about. Members that hold untrusted text are therefore always optional.
- Each type says which of its members are names and which are untrusted text.
- For a known type, HomePort refuses (`invalid-envelope`) a name or an untrusted string outside its length, and an
  untrusted member that isn't an object with exactly the one string member. It doesn't refuse an event over the
  character categories, since Unicode versions can disagree about a new character: text that fails them on HomePort's
  side is shown as "(hidden: unusual characters)" instead.
- HomePort also runs its own credential check on names and untrusted text before showing them, and shows text that
  looks like a credential as "(hidden: looks like a credential)". It never refuses an event for this, so whether an
  event is accepted never depends on which version of either side's check is running.
- HomePort shows names and untrusted text only as text (HTML-escaped on pages and in HTML email, as is in plain-text
  email), and untrusted text visibly marked as reported by the source and not checked by HomePort. It never builds a
  link, a file name, a query or a command from either.

HomePort treats all of `data` as untrusted anyway. The wrapper tells it, and the person reading, which text came from
outside the source as well.

### 2.6 Links

A type may give a path into the source's own pages in `data.link` (a string). HomePort builds a link only as the
registration's approved `sourceUrl` followed directly by `data.link`, and only when `data.link`:

- is 1 to 256 characters;
- starts with `/`;
- contains no `//`, no `\` and no `:` (so it can't carry a scheme or another host);
- contains only printable ASCII, 0x21 to 0x7E (no spaces, control characters or other characters; the sender
  percent-encodes anything else).

A `data.link` that fails is not an error: HomePort shows the entry without a link and keeps the event. Links open in a
new window, with `target="_blank"` and `rel="noopener noreferrer"`. The same rule applies to a top-level string
`data.link` in a type HomePort doesn't know.

A sender builds `data.link` only from its own ids, never from untrusted text, and only sends values that pass. Each
type says whether it has a `link`; the shared types don't.

## 3. Intake

`POST /api/admin/v1/logbook/events` takes one event ([section 2](#2-envelope-and-signature)). Errors are
`application/problem+json`, as everywhere in [HomePort's admin API](admin-api.md#errors), with a stable `code`. The
answers that aren't errors are `202` with `application/json`: `{"status": "accepted"}` or `{"status": "duplicate"}`.

HomePort checks in this order and answers with the first failure:

| Step | Check | Failure | Answer |
| --- | --- | --- | --- |
| 0 | The body is at most 16,384 bytes. Checked first, before the token, by `Content-Length` and again while reading. | longer | `413 request.too-large` |
| 1 | `Content-Type` as in [2.1](#21-the-request), and no `Content-Encoding` | otherwise | `415 request.media-type` |
| 2 | HomePort accepts the bearer token | it doesn't (unknown, ended, revoked, not allowed from this address, its Admin can't sign in, or the address is locked out after refused tokens); HomePort doesn't say which, also once the rest of the admin API [tells revoked and expired tokens apart](admin-api.md#what-changes-for-todays-calls) | `401` with the bearer layer's code (`auth.required`, `auth.token-refused`) |
| 3 | Per-token limit, before any parsing or verifying (about 300 requests a minute) | over it | `429 rate-limited` |
| 4 | The token has the `logbook:write` scope, and its owner is a sender kind | it doesn't | `403 auth.scope` |
| 5 | The token has a registration, and it is approved | none / pending / revoked | `403 source-unregistered` / `403 source-pending` / `403 source-revoked` |
| 6 | One well-formed `Logbook-Signature` header; its `keyid` is the registration's current or draining key; the signature verifies over the raw bytes | otherwise | `400 bad-signature` |
| 7 | Strict parsing ([2.4](#24-strict-parsing)), including the `type` namespace | fails | `400 invalid-envelope` |
| 8 | The body's `source` equals the registration's `source` (and so its kind is the token owner's kind) | differs | `400 source-mismatch` |
| 9 | Per-source limits ([section 9](#9-what-homeport-shows-and-does)). Heartbeats use their own bucket. | over | `429 rate-limited` |
| 10 | Signed with a draining key: the event's `time` is no later than that key's cutoff ([6.1](#61-rotating-a-key)) | later | `400 bad-signature` |
| 11 | An acceptance record `(source, id)` exists (for a heartbeat: a kept heartbeat id, [7.2](#72-acceptance-records)). Checked before the window, so a retry of an event HomePort recorded is `duplicate`, never `too-old`. | it does | `202 {"status": "duplicate"}` |
| 12 | Time window ([7.1](#71-time-window)) | too early / too late | `400 too-old` / `409 time-ahead` |
| 13 | The source is below its cap of acceptance records within the 7-day window: 100,000 for events without `critical`, and a separate reserve of 1,000 for events with it (heartbeats aren't counted, [7.2](#72-acceptance-records)) | at the cap that applies | `503 store-full` / `503 critical-store-full` |

Then HomePort accepts the event ([7.2](#72-acceptance-records)) and answers `202 {"status": "accepted"}`.

- The per-token limit of step 3 bounds what junk can cost: verifying and parsing only happen within it. On the five
  Logbook routes it takes the place of the admin API's general [read and write limits](admin-api.md#rate-limits), and
  like them it counts every request past step 2, including one then refused for its scope. The per-source buckets of
  step 9 count only verified, parsed requests.
- `429` and `503` carry `Retry-After` in whole seconds, at least 1. For `store-full` and `critical-store-full` it is
  600.
- `413`, `415` and `401` use HomePort's usual codes, so a sender acts on those statuses whatever the code
  ([section 4](#4-answers-and-what-a-sender-does)).

## 4. Answers and what a sender does

A sender reads the status first, then the code. "Pause" means the sender stops sending events, heartbeats and
rotations, keeps everything it has queued, and shows the problem in its own settings. "Backoff" starts at 2 seconds
and doubles up to 5 minutes; each wait is a random time between half and all of the current step, and a
`Retry-After` is honoured when it is longer. "No answer" means a connection failure, or no complete answer within
30 seconds.

| Answer | Meaning | The sender |
| --- | --- | --- |
| `202` `accepted` or `duplicate` | HomePort has the event | removes it from its queue |
| `400 invalid-envelope`, `400 too-old`, any `413` | the event itself can never succeed | drops it, counts it as a loss ([7.5](#75-losses)) and logs the code |
| any `401` | a token problem, whatever the code | pauses and shows "HomePort refused the events token (unknown, ended or revoked)". It reads the status ([5.6](#56-the-status-read)) every 15 minutes and resumes if that answers `200` with `approved` and a current `keyId` it holds. A new token means pairing again ([6.3](#63-revocation-and-ending)). |
| `403 auth.scope`, or a `403` with any code not listed below | the wrong token | as for `401` |
| `403 source-unregistered` | the token has no registration | pauses. If it holds this token but never registered, it registers ([5.2](#52-registering)); otherwise it shows a pairing problem, and, as for `401`, reads the status every 15 minutes and resumes if that answers `200` with `approved` and a current `keyId` it holds. |
| `403 source-pending` | waiting for the Admin's approval | pauses, reads the status every minute, and resumes once it says `approved` with a current `keyId` the sender holds |
| `403 source-revoked` | the Admin revoked the source | pauses and asks for pairing again: a new token, a fresh key and new words ([6.3](#63-revocation-and-ending)). Meanwhile, as for `401`, it reads the status every 15 minutes and resumes if that answers `200` with `approved` and a current `keyId` it holds, so a forged `source-revoked` can't stop it for good. |
| any `415` | the sender builds its requests wrongly (a bug, not this event) | pauses and shows the problem. Every 15 minutes it sends one request again: the first queued event, or a fresh heartbeat when nothing is queued. Any `202` (accepted or duplicate) ends the pause; any answer other than `415` is handled as this table says |
| `400 bad-signature`, `400 source-mismatch` | sender and HomePort disagree about the source or the key, not about this event | pauses, reads the status every minute, and resumes once it says `approved` with a current `keyId` the sender holds. It re-signs the queued events with that key (a new header, the same body bytes) and signs new ones with it. |
| `409 time-ahead` | the event's `time` is more than 5 minutes ahead of HomePort's clock | sets that entry aside while the others keep going ([7.4](#74-time-ahead-and-clock-limits)), and shows a clock warning |
| `429 rate-limited` | over a limit | keeps the event and sends no further event before `Retry-After` has passed (heartbeats keep their own schedule) |
| `503 store-full` | the source has too many recent acceptance records | keeps the event and retries after `Retry-After` |
| `503 critical-store-full` | the source's reserve of recent `critical` events is full | keeps its `critical` events (they are never a loss for this) and sets them aside while ordinary events keep flowing; after each `Retry-After` it retries one of them, earliest first, and releases the rest once one is accepted |
| no answer, `500`, `502`, `503` (other), `504` | HomePort didn't answer usefully | keeps the event and retries the same bytes with backoff |
| anything else | not expected | keeps the event, retries with backoff and logs the status |

A lost answer after HomePort committed is just a retry that comes back `duplicate`, even for a source at its cap of
records.

The codes of the other intake routes are in [5.2](#52-registering) (registration), [5.6](#56-the-status-read) (status),
[5.8](#58-revoking-its-own-token) (revoking its own token) and [6.1](#61-rotating-a-key) (rotation).

## 5. Pairing

### 5.1 The token

In HomePort, an Admin makes a **service token** whose owner is the sender's kind, with the single scope
`logbook:write` (on *Admin > API tokens*, as *A service integration*). HomePort derives the sender kind from that
owner scope: a `rigging`-owned token can only ever speak for `rigging://` sources.

- HomePort's owner scopes today are `rigging`, `ship` and `external`. Each new sender kind needs a
  matching owner scope added in HomePort first. An `external`-owned token can't be a Logbook sender unless a kind is
  defined for it: HomePort doesn't put `logbook:write` on a token whose owner isn't a sender kind, and if such a token
  reaches intake anyway, it is answered `403 auth.scope`.
- `logbook:write` is never combined with another scope, and a token with it works only on the five Logbook routes
  (registration, status, rotation, events, and revoking itself, [5.8](#58-revoking-its-own-token)), plus HomePort's
  usual `DELETE /tokens/{id}` for itself, which [any token may use](admin-api.md#tokens). Anywhere else it gets
  `403 auth.scope`.
- A sender that also reads HomePort's API (Rigging does) keeps a separate read token, so each can be revoked alone.
- The Admin pastes the token into the sender, which stores it encrypted at rest.
- A `logbook:write` token's end date defaults to 365 days ahead, which is also the most it can be. That limit counts
  from when the end date is set: making the token sets it at most 365 days ahead, and the Admin can extend it before
  it ends ("Extend" on the token's page), each time to at most 365 days after the day of extending, as often as needed
  while the token is live. The registration still ends with its token ([6.3](#63-revocation-and-ending)), but a healthy
  source never has to pair again just because of time. HomePort's sources page shows when each source's token ends, and
  its credential reminders warn the Admin 14 days before.
- To pair again before the token ends, the Admin first revokes the old source (or its token), since a live
  registration keeps its `source` (`source-taken`), then gives the sender a new token. Events wait in the sender's
  queue until the new registration is approved.

### 5.2 Registering

The sender makes a fresh key pair for each registration, never reusing one, and keeps the private key readable only by
itself. It registers the public key:

```text
POST /api/admin/v1/logbook/sources        (Bearer: the logbook:write token; Content-Type: application/json)
SourceRegistration { source, name, publicKey, sourceUrl }
201 SourceRegistered { source, state: "pending", homeportId, keyId, generation: 0 }
```

| Member | Exact form |
| --- | --- |
| `source` | The form of an event's `source`. Step 6 checks that its kind is the token owner's kind. |
| `name` | A plain string of 1 to 64 code points, for example `"Rigging on nas"`. The sender keeps to the character rules of [2.5](#25-names-and-untrusted-text); HomePort checks only the length, and shows a name that fails the character rules on its side as "(hidden: unusual characters)". HomePort shows it as text from the source. |
| `publicKey` | DER SubjectPublicKeyInfo as in [2.3](#23-signature), standard base64 |
| `sourceUrl` | Where people open the source, in canonical form (below). At most 256 characters. |
| `homeportId` (answer) | HomePort's install id: 32 lowercase hex, made once and never changed (a restore from backup keeps it) |
| `keyId` (answer) | The registered key's `keyid` |
| `generation` (answer) | `0`; each accepted rotation adds 1 |

**Canonical `sourceUrl`:** `https://`, then a host, then `:<port>` only when the port isn't 443, and nothing after
it (no path, not even `/`, no query, fragment or user info). The host is either:

- a dotted IPv4 address: four decimal numbers from 0 to 255, without leading zeros (`192.168.1.20`); or
- a DNS name: labels of 1 to 63 characters from `a-z`, `0-9` and `-` that don't start or end with `-`, joined by
  dots, at most 253 characters, without a trailing dot, whose last label isn't all digits. A single label (`nas`) is
  allowed.

The port is a decimal number from 1 to 65535 without leading zeros, other than 443. Non-ASCII host names are sent in
their ASCII (`xn--`) form. HomePort refuses anything else with `invalid-envelope`; it never normalises a value for
the sender, because the exact text goes into the six words.

The registration body isn't signed. The token authenticates it, and the Admin's comparison of the words
([5.3](#53-the-six-words)) binds the key. The rules of [2.4](#24-strict-parsing) apply to it (names, no `null`, no
unknown or missing members, integers).

HomePort checks in this order:

| Step | Check | Failure | Answer |
| --- | --- | --- | --- |
| 0 to 4 | As for events, with `Content-Type: application/json` (optionally `charset=utf-8`) | as for events | `413`, `415`, `401`, `429`, `403 auth.scope` |
| 5 | Strict parsing and the exact forms above | fails | `400 invalid-envelope` |
| 6 | The kind of `source` is the token owner's kind | differs | `400 source-mismatch` |
| 7 | The token's registration, if it has one: revoked | revoked | `403 source-revoked` |
| 8 | The token's registration, if it has one: the same `source`, `publicKey` and `sourceUrl`, with `publicKey` compared to the key the registration was created with (generation 0), whatever rotations happened since | the same | `200 SourceRegistered` with the registration's current `state`, `keyId` and `generation` (an idempotent repeat; `name` is ignored here) |
| 9 | The token has no registration yet | it has one with another `source`, key or URL | `409 already-registered` |
| 10 | The key was never registered before, for any source | it was | `409 key-reused` |
| 11 | No other live registration has this `source` | one has | `409 source-taken` |

Then HomePort creates the registration as `pending`, audits it, and answers `201`.

**The sender's side.** It saves the private key and the exact registration body before sending. After no answer, a
`5xx` or a `429`, or after a restart before it has had a `201` or `200`, it sends the same body again, which step 8 answers idempotently. Only a new
token starts a new registration with a fresh key. `409 already-registered`, `409 key-reused` and `409 source-taken`
mean the sender and HomePort disagree about the pairing: the sender shows a pairing problem, and the Admin pairs it
again ([6.3](#63-revocation-and-ending)).

### 5.3 The six words

Both sides show six words so the Admin can see that HomePort holds the key the sender made. They're computed from
SHA-256 over the 19 ASCII bytes `logbook/pairing/v1` and a line feed, followed by four fields, each preceded by its
length in bytes as a 32-bit unsigned big-endian integer:

1. `homeportId` (ASCII);
2. `source` (ASCII);
3. `sourceUrl` (ASCII);
4. the 91 DER bytes of the public key.

Each of the first six bytes of the hash picks a word: byte value `n` is line `n + 1` of
[`vectors/pairing-words.txt`](vectors/pairing-words.txt). The words are lowercase and joined with single spaces, for
example `otter maple comet lunar pilot ember`. The word file has 256 lines of ASCII lowercase words, each ending with a
line feed, and its SHA-256 is `a14e96de73acba501ad72cc3c125f88a839554827c1c5e5ac3cf68d16ff1e5ac`. It's the same list
Rigging uses to pair its agents. A sender copies it unchanged.

### 5.4 Approving

The sender shows the six words in its own settings. HomePort lists sources on its sources page, and each pending one
has an approval page:

- The page only opens as a page of its own, never inside another page (`frame-ancestors 'none'` and
  `X-Frame-Options: DENY`), like the [plan approval page](admin-api.md#approving-an-agents-plan).
- It shows the source's `name` (as text from the source), `source`, `sourceUrl`, the token's name, when it registered,
  and the six words.
- Only a signed-in Admin can approve, after a plain confirmation that the words match the ones the sender shows. No
  token can approve, whatever its scopes, and there is no API route for it.
- Approving and revoking are audited. Revoking is one click on the same page, and also works on a pending source.

### 5.5 While pending

Until approval, intake answers `403 source-pending`. The sender keeps its events queued, reads the status
([5.6](#56-the-status-read)) every minute, and resumes once it says `approved` with a current `keyId` that the sender
holds. It signs with that key from then on.

### 5.6 The status read

```text
GET /api/admin/v1/logbook/sources/{installId}   (Bearer: the source's token)
200 SourceStatus { source, state, homeportId, keyId, generation, drainingKeyId?, oldKeyRetiresAt?, lastHeard? }
```

HomePort resolves `{installId}` within the token owner's kind only: it reads it as `<kind>://<installId>`. Checks:
steps 2 to 4 of [section 3](#3-intake) (`401`, `429`, `403 auth.scope`); then the token has a registration, else
`403 source-unregistered`; then that registration's `source` is `<kind>://<installId>`, else `404 not-found`. So a
token sees only its own source: an install id that isn't its own, including one that belongs to another kind's
source, is a `404`.

- `state` is `pending`, `approved` or `revoked`. The still-valid token of a revoked source reads `revoked`.
- `keyId` and `generation` are the current key's.
- `drainingKeyId` and `oldKeyRetiresAt` are both present while a key drains ([6.1](#61-rotating-a-key)), and both
  left out otherwise.
- `lastHeard` is HomePort's `received` time for the last newly accepted heartbeat, as [7.6](#76-heartbeats-and-silence)
  sets it, left out before the first. It belongs to the registration: a new registration of the same source starts
  without one. A status read doesn't move it.
- The answer is `Cache-Control: no-store` and holds no secrets.

### 5.7 One token, one registration

The first registration binds its token for good. There is at most one live registration per `source`. The approved
`sourceUrl` can't be changed by any request a token makes: changing it means pairing again.

### 5.8 Revoking its own token

A sender usually can't use HomePort's `DELETE /tokens/{id}`, because it doesn't know its token's id. It uses this route
instead:

```text
DELETE /api/admin/v1/logbook/sources/me   (Bearer: the source's token)
204 (no body)
```

Checks: steps 2 to 4 of [section 3](#3-intake) (`401`, `429`, `403 auth.scope`), as problem+json like every other
error. Then HomePort revokes the calling token, which ends its registration if it has one, exactly as an Admin
revoking the token would ([6.3](#63-revocation-and-ending)), audits it, and answers `204`. It's idempotent in effect:
once the token is revoked, a repeat gets `401` as any revoked token does. When an approved source's token revokes
itself, HomePort also adds a `warning` of its own to the Logbook and sends its admins a security alert that the app
disconnected itself, once, whether or not the sender's last event arrived. Only a `204` confirms the revocation: a
`401` can also mean a refusal that is only for a while (section 1), so after a `401`, or any answer other than `204`,
the sender tells its admin to check
the token in HomePort and revoke it there if it's still live.

## 6. Rotation and revocation

### 6.1 Rotating a key

A registration has one **current** key and at most one **draining** key, which only verifies events sent before the
rotation.

```text
POST /api/admin/v1/logbook/sources/{installId}/rotations
     (Bearer: the source's token; Content-Type: application/json; Logbook-Signature: signed by the current key)
RotationRequest { homeportId, source, oldKeyId, newPublicKey, generation, expires }
200 RotationAccepted { keyId, generation, oldKeyRetiresAt }
```

| Member | Exact form |
| --- | --- |
| `homeportId` | 32 lowercase hex: HomePort's install id (step 8 checks it) |
| `source` | The form of an event's `source`. `{installId}` in the path is the install id after `://`, resolved within the token owner's kind, so two kinds with the same install id never collide (step 9 checks both). |
| `oldKeyId` | 22 base64url, the current key's `keyid` (step 9 checks it) |
| `newPublicKey` | DER SubjectPublicKeyInfo as at registration, standard base64 (step 11 checks it was never registered, for any source) |
| `generation` | An integer: the current generation plus 1 (step 13 checks it) |
| `expires` | In the `time` format. The sender sets its own clock plus 5 minutes (step 10 checks it against HomePort's clock). |
| `keyId`, `generation` (answer) | The new key's `keyid`, and the new generation |
| `oldKeyRetiresAt` (answer) | In the `time` format: when the old key stops verifying events |

The request is signed like an event, with its own tag: `logbook/key-rotation/v1` and a line feed, followed by the
exact body. So a rotation can never pass as an event, nor the other way round. It needs both the token and the current
key, and an approved registration.

HomePort keeps, for the last accepted rotation, the SHA-256 of its body, its old public key and its answer, until the
next rotation. It checks in this order:

| Step | Check | Failure | Answer |
| --- | --- | --- | --- |
| 0 to 5 | As for events ([section 3](#3-intake)), with `Content-Type: application/json` (optionally `charset=utf-8`) | as for events | `413`, `415`, `401`, `429`, `403` |
| 6 | A byte-identical retry of the last accepted rotation, whose signature verifies with that rotation's stored old public key (whether or not that key still drains) | (a match) | that rotation's stored `200`, at any time |
| 7 | One well-formed header, its `keyid` is the current key (a draining key can't start a rotation), the signature verifies | otherwise | `400 bad-signature` |
| 8 | Strict parsing and the exact forms above; `homeportId` is HomePort's | fails | `400 invalid-envelope` |
| 9 | `source` and the path match the registration; `oldKeyId` is the current key | differs | `400 source-mismatch` |
| 10 | `expires` hasn't passed and is at most 10 minutes ahead | otherwise | `400 rotation-expired` |
| 11 | `newPublicKey` was never registered | it was | `409 key-reused` |
| 12 | No key is draining | one is | `409 rotation-in-progress`, with `Retry-After` (seconds until `oldKeyRetiresAt`) and `oldKeyRetiresAt` in the problem body |
| 13 | `generation` is the current generation plus 1 | otherwise | `409 rotation-conflict` |

On acceptance the new key becomes current. The old key drains for 15 minutes from the acceptance
(`oldKeyRetiresAt`, which retries never move). While it drains, it verifies only events whose `time` is at most the
acceptance time plus 5 minutes (the future skew intake allows); that is its **cutoff**. HomePort audits each rotation
and records it in the Logbook as a `warning` of its own.

### 6.2 The sender's side of a rotation

- It starts a rotation only when no key of its source is draining (it knows `oldKeyRetiresAt` from the last `200` or
  the status).
- It saves the new private key and the pending rotation (the exact body and header) before sending, and starts no other
  sends while the rotation is unsettled.
- No answer, `5xx` or `429`: it retries the same bytes until `expires`. If `expires` passes without a conclusive
  answer, it settles the rotation as for "any other answer" below: it reads the status (every minute until it gets an
  answer) and follows the same rules.
- `200`: it signs with the new key.
- Any other answer, or doubt after a restart: it reads the status and signs with whichever of its keys the status says
  is current. "The old key is still current" counts as final only once `expires` plus 5 minutes has passed, because
  until then an earlier copy of the request may still commit.
- `400 rotation-expired` also shows the clock warning (the sender's clock is likely off: slow, or fast enough that `expires` lands more than 10 minutes ahead), and the sender doesn't
  start another rotation by itself until its clock is right.
- `409 rotation-in-progress` is a final "not rotated": the sender goes on with the old key, and builds a fresh rotation
  (a new `expires`) only after `expires` plus 5 minutes, and once no key drains.
- **No answer ever makes a sender delete a private key.** It keeps every key of the current registration (they're
  small) until it disconnects, or until a new registration is approved (not merely started). A forged or stale answer
  can stall the sender or make it sign with the wrong one of its keys (which an honest status read corrects), but it
  can't cost it the key HomePort holds.
- Once settled, the sender re-signs each queued event's same body bytes with the key the status names (a new header
  only), and resumes.

### 6.3 Revocation and ending

A registration ends in two ways, and both have the same effect:

- **The Admin revokes the source** in HomePort. Its token stays valid, so intake answers `403 source-revoked` and the
  status reads `revoked`.
- **Its token ends**: an Admin revokes it, or it expires. Every request with it then gets `401`.

Either way, every key the registration ever had stops verifying at once, with no drain, and never verifies again. The
registration is no longer live, so a new token can register the same `source` (it isn't `source-taken`), with a fresh
key and a new comparison of the words. Keys of an ended registration can never be registered again (`key-reused`).

Acceptance records belong to the source, not the registration: an event accepted before is still a `duplicate` after
pairing again.

The sender keeps its queue, asks the Admin to pair again, and keeps the earlier registration's keys until the new one
is approved, so a forged `revoked` costs nothing. After the new approval it re-signs the queued events with the new
key.

A sender's own "Disconnect" deletes its keys, its token and its queue, but first it releases any held A/B events without
`delivered`, queues its own exception A event for the disconnect (or sends that one last, as the final event below,
which this paragraph's question to the admin needn't cover), and sends every queued `critical` event, deleting only once
HomePort has accepted or refused each of them for good. If HomePort doesn't take them within about a minute (no answer, or a
pause), the sender tells its admin that these critical events would never reach HomePort and disconnects only after the
admin confirms. This and the final event below are the only ways a sender gives up a `critical` event other than a
refusal for good. Last, before deleting its token, the sender revokes it with `DELETE /logbook/sources/me`
([5.8](#58-revoking-its-own-token)), so the token can't be used again. Only a `204` confirms it; after any answer other
than `204`, or none, it tells its admin to check the token in HomePort and revoke it there.

**The final event.** The sender's own exception A event for the disconnect may be sent last, once the disconnect is
decided, so HomePort never hears of one that doesn't happen. It isn't held back first
([Who delivers an app's alerts](#who-delivers-an-apps-alerts)): it's sent at once, without `delivered` unless the
sender's own delivery has already succeeded and counts. If HomePort hasn't taken it within about a minute of the first
attempt to send it (or, when the sender is paused or inside a `Retry-After` and so can't try, of when it would have),
the sender may treat it as lost and disconnect anyway. The sender needn't ask its admin about this event, here or in
the paragraph above. It then counts it as a loss and records that in its own audit log. Every other `critical` event still
needs the admin's confirmation above.

## 7. Delivery

### 7.1 Time window

For events, inclusive at both ends: `received - 7 days <= time <= received + 5 minutes`. An earlier `time` gets
`400 too-old`, a later one `409 time-ahead`.

For heartbeats ([8.1](#81-iologbooksourceheartbeatv1)): `received - 5 minutes <= time <= received + 5 minutes`, with
the same two answers.

### 7.2 Acceptance records

- In one transaction, HomePort inserts the acceptance record `(source, id)` under a unique index, the Logbook entry
  (with the raw body, `keyid` and `sig`) and any notification work. Only then does it answer
  `202 {"status": "accepted"}`. A unique conflict is a duplicate: `202 {"status": "duplicate"}`, and nothing new.
- Deduplication is on `(source, id)` only, never on a hash of the body. When two bodies share an `id` (a sender added
  `delivered` to a queued event, [Who delivers an app's alerts](#who-delivers-an-apps-alerts)), the first one accepted
  wins: HomePort keeps its stored data and answers the later one `duplicate`.
- A record is kept until at least `time + 8 days`, a day past the end of that event's window, so a late retry of an
  event HomePort recorded still gets `duplicate` (step 11 comes before the window). Records are never removed to make
  space. A source has two caps: 100,000 records for events without `critical`, and a separate reserve of 1,000 for
  events with `critical`, which ordinary traffic can't use up. Both caps count only records whose `time` is within the
  last 7 days (the window); the extra day a record is kept only serves the duplicate check. So a slot frees as soon as
  an older event leaves the window, which is always before a refused newer event leaves it. A source at its ordinary
  cap gets `503 store-full` for a new ordinary event until older records leave the window. A resend of an event it already recorded is still `duplicate`, because
  that check comes first.
- The critical reserve is also a hard cap on recent critical events per source: at most 1,000 acceptance records
  with `critical` inside the 7-day window. HomePort never removes the oldest to make room, so they all stay shown.
  Once it is full, a new `critical` event gets `503 critical-store-full`
  rather than being dropped, and HomePort sends one "critical backlog full" summary for that source through every
  security alert channel, once each time the reserve fills.
- Heartbeats don't use acceptance records or their cap, so `store-full` never blocks them, and a backlog of events
  can't block "last heard". Instead HomePort keeps each accepted heartbeat's `id`, per source and durably (it
  survives a restart), until HomePort's clock has passed that heartbeat's `time` plus 5 minutes, which covers its whole
  window. That's a few dozen ids per source at most, given the heartbeat bucket. A repeat within that time gets
  `202 {"status": "duplicate"}`, and only a new heartbeat moves "last heard" ([7.6](#76-heartbeats-and-silence)).

### 7.3 The sender's queue

Each sender's doc gives its own queue size, admission rule and age limit. Every sender must:

- write an event to a durable queue, in the same transaction as the change that caused it where it can;
- keep the exact body bytes and the signature header, and resend the same bytes on every retry (after a key change,
  only the header changes; the one change to a body is adding `delivered`, and an A/B exception's body is fixed only
  when it's released, both as [Who delivers an app's alerts](#who-delivers-an-apps-alerts) says);
- age entries out by when they were queued locally, never by the event's `time` (more than 7 days is pointless,
  [7.4](#74-time-ahead-and-clock-limits));
- send one event request at a time, with the backoff of [section 4](#4-answers-and-what-a-sender-does);
- never drop, evict or age out an event that carries or will carry `critical` (except on a Disconnect, as
  [6.3](#63-revocation-and-ending) allows): admit it even when the queue is full, evicting an
  ordinary entry if it must, and keep it until HomePort accepts it or refuses it for good (one stamped behind becomes
  `too-old` within 7 days; one stamped ahead waits until HomePort's clock reaches it);
- send queued `critical` events, once released ([Who delivers an app's alerts](#who-delivers-an-apps-alerts)), before
  any ordinary ones, except while they are set aside after `503 critical-store-full`
  ([section 4](#4-answers-and-what-a-sender-does));
- count every event it gives up on as a loss ([7.5](#75-losses)).

Delivery is **at least once, for the events a sender keeps**, with no ordering: HomePort sorts by `time`.

### 7.4 Time-ahead and clock limits

An entry answered `409 time-ahead` is set aside, and the rest of the queue keeps going.

**Recommended (not required):** all set-aside entries share one retry every 5 minutes, so at most 12 requests an hour
however many wait, and ready events keep the rest of the per-source limit. Each retry sends the set-aside entry with
the earliest `time` (the probe). When a probe is accepted, the set-aside entries go back into the normal queue in
`time` order, earliest first, and the first one that gets `time-ahead` again stops the release and becomes the next
probe. Any other answer to a probe is handled as [section 4](#4-answers-and-what-a-sender-does) says. Without some
such budget, many set-aside entries retried separately can use up the source's limit and hold back ready events with
`429`.

A queued event keeps the `time` it was signed with: fixing the sender's clock doesn't change it, so it doesn't promise
delivery.

- An event stamped ahead (the sender's clock was fast) gets `time-ahead` until HomePort's clock reaches its `time`
  minus 5 minutes. An ordinary one ages out of the queue if that's further away than the sender's age limit; a
  `critical` one stays set aside until HomePort accepts it or refuses it for good (7.3).
- An event stamped more than 7 days behind (the clock was slow), or one that waits until it falls out of the window,
  gets `too-old` and is dropped as a loss.
- A fixed clock lets new events through at once.

While any of this happens, the sender's clock warning should show how far its clock is from HomePort's (from the
`Date` header of HomePort's answers, for display only), how many events wait on `time-ahead`, and how many were lost
as `too-old`.

### 7.5 Losses

A **loss** is an event the sender made that HomePort will never accept: dropped when the queue was full, evicted,
aged out, or refused for good (`invalid-envelope`, `too-old`, `413`). An event with `critical` can only be lost by
being refused for good, or on a Disconnect as [6.3](#63-revocation-and-ending) allows, never by the queue filling,
eviction or age (7.3). Heartbeats are never losses.

- Every loss adds to durable counters per severity, kept outside the queue.
- When the queue has room, no loss report is queued and the sender isn't waiting after a refused one (below), it queues
  one `io.logbook.events.dropped.v1` ([8.2](#82-iologbookeventsdroppedv1)) with the counts so far, and resets them in
  the same transaction. If that report is itself lost, its counts go back into the counters, and the counters' start
  time becomes the earlier of their own and the lost report's `since`, so the next report covers both intervals.
- Reports are coalesced, never one per loss.

**Waiting after a refused report.** When HomePort refuses a loss report itself for good, the sender should wait before
it queues the next one, so a report that can't succeed doesn't become a stream of them. The wait is 1 hour after the
first refusal and doubles with each further one, up to 24 hours. What resets it (ends the wait, and makes the next one
1 hour again) depends on why the latest report was refused:

| The latest report was refused with | What resets the wait |
| --- | --- |
| `400 too-old` | Any `202` after it, a heartbeat's included: HomePort most likely takes what the sender sends now again |
| `400 invalid-envelope`, or any `413` | Only a `202` for a loss report (`accepted` or `duplicate`), or an update of the sender (a restart alone isn't one). Another event's `202` doesn't show that the next report would be accepted. |

The wait and its current length are kept with the counters, so they survive a restart. The counters keep counting during
the wait, so the next report covers everything lost since. The wait holds back loss reports only, never other events or
heartbeats.

### 7.6 Heartbeats and silence

Every 15 minutes a source sends `io.logbook.source.heartbeat.v1` ([8.1](#81-iologbooksourceheartbeatv1)), signed like
any event but sent directly: never through the queue, and never counted as a loss. When a heartbeat gets no answer,
the sender sends a fresh one (a new `id` and `time`) every minute until one is answered. While paused, it sends none.

At HomePort, heartbeats have their own rate-limit bucket (2 a minute), so draining a backlog never starves them, and
their own window ([7.1](#71-time-window)). A heartbeat answered `too-old` or `time-ahead` should make the sender show
its clock warning. HomePort keeps a heartbeat's `id` as [7.2](#72-acceptance-records) says, keeps the heartbeat out
of the Logbook, and moves the registration's `lastHeard` only for a **newly** accepted heartbeat (not a duplicate, and not
any other event or a status read), to the later of its current value and `received`.

HomePort warns when a registration that is approved and live has been silent for an hour: the later of its
`lastHeard` and its approval time is more than an hour old. The hour is a setting. The warning belongs to that
registration. It is a `warning` entry of HomePort's own in the Logbook and a badge on the sources page, raised once
per silence. The next newly accepted heartbeat clears it and notes that the source was heard again; if the
registration stops being live first (revoked, or its token ends), the warning simply ends, with no such note.

### 7.7 When HomePort is unreachable

A sender should show its admins when HomePort isn't answering. Rigging, for example, shows "HomePort unreachable" once
HomePort has given no answer to every request for 10 minutes, counted from the first such failure after the last
answer, and clears it with the next answer of any kind. `429`, `503` and refusals are answers, so they never show it.

Who then delivers the alerts themselves is in [Who delivers an app's alerts](#who-delivers-an-apps-alerts).

## 8. Shared event types

Any sender may send these, in the `logbook` namespace. HomePort knows them, so their `data` is checked exactly (the
status at the top says if one isn't built yet). None has a `link`, and only `io.logbook.security.weakened.v1`
([8.3](#83-iologbooksecurityweakenedv1)) has a `subject`.

### 8.1 `io.logbook.source.heartbeat.v1`

| | |
| --- | --- |
| `severity` | `info`, and nothing else |
| `subject` | left out |
| `data` | `{ "queued": <integer> }`: how many events wait in the source's queue (0 when none) |

Sent every 15 minutes, with HomePort's handling in [7.6](#76-heartbeats-and-silence). It isn't stored in the Logbook:
it moves `lastHeard`, and HomePort shows `queued` beside it on the sources page.

### 8.2 `io.logbook.events.dropped.v1`

| | |
| --- | --- |
| `severity` | `warning`, and nothing else |
| `subject` | left out |
| `data` | `{ "dropped": { "info": <integer>, "warning": <integer>, "alert": <integer> }, "since": "<time>" }` |

The sender's loss report ([7.5](#75-losses)). `dropped` counts the events lost at each severity since `since` (in the `time`
format): when the counters were last reset or, if an earlier report was lost and its counts merged back, that report's
`since`, whichever is earlier. At least one count is above 0. It goes through the
queue like any event. HomePort shows it as a Logbook warning that says how many events, and how many alerts among them,
the source lost.

### 8.3 `io.logbook.security.weakened.v1`

Since 1.1.

| | |
| --- | --- |
| `severity` | `alert`, and nothing else |
| `subject` | required: exactly the value of `data.setting`, and nothing else |
| `critical` | left out |
| `data` | `{ "setting": "<word>", "by": "<name>", "before": "<word>", "after": "<word>" }` |

Someone changed one of the sender's security settings so that it protects less than before: for example, "Confirm it's
you" asks for less, or more proxies are trusted.

| Member | Exact form |
| --- | --- |
| `setting` | The setting's fixed name, from the list in the sender's docs |
| `by` | Who changed it: a name the source owns ([2.5](#25-names-and-untrusted-text)), 1 to 64 code points. Required whenever someone made the change through the sender: its pages, its API or its command line (below). Left out only when the sender read the change from its configuration (a file or the environment) or made it automatically, since it sees no person acting there. |
| `before`, `after` | What the setting was and what it is now, each a fixed word from the sender's docs |

- `setting`, `before` and `after` are 1 to 64 characters: words of letters `a-z`, joined by single hyphens, such as
  `trusted-proxies`, `none` and `any`. They never hold free text, an address or a value someone typed. `before` and
  `after` may be the same word, when a change weakens a setting within what one word covers (one more proxy on a list,
  `listed` to `listed`).
- What decides about `by` is how the change reached the sender. A sender that sends this type keeps track of who changes
  these settings through it, and never leaves `by` out for a change that came through its own pages, API or commands:
  - a change with an API token names the person or key that owns the token;
  - a change from a command line names the account it runs as, if the sender knows it, else a fixed name the sender
    documents;
  - a name longer than 64 code points is cut to its first 64 (and a space that leaves at the end is dropped). It's never
    left out for its length, and it never costs the event.
- One event is one setting. A change that only makes a setting stricter isn't sent as this type.
- It's a routine alert: HomePort delivers it, and `delivered` works as on any other
  ([Who delivers an app's alerts](#who-delivers-an-apps-alerts)). A change on the A or B lists there is sent as the
  sender's own A/B type instead, with `critical`, and never as this one. A change that already has a type of its own
  isn't sent a second time as this one.
- The `subject` is the setting's fixed name as it is, with no prefix, path or anything else added: `"trusted-proxies"`
  for the setting `trusted-proxies`. Every such name already fits the form of a `subject` ([2.2](#22-attributes)).
  HomePort refuses the event with `invalid-envelope` when the `subject` is missing or isn't the same text as
  `data.setting`.
- So each setting is notified on its own, within two limits of [section 9](#9-what-homeport-shows-and-does):
  - the same setting again, from the same source within an hour, is held, and the next one sent mentions it;
  - after 10 ordinary alert notifications in an hour from one source, over all its types and settings, further ones
    aren't sent. HomePort doesn't know a sender's list of settings, so this is also what bounds made-up ones.

  Either way, every event is in the Logbook.

## 9. What HomePort shows and does

**Severities.** The event's `severity` is the source's suggestion, and HomePort applies it like this, for known and
unknown types alike:

| Severity | HomePort |
| --- | --- |
| `alert` | Stored in the Logbook and raised as a HomePort [security alert](development.md#security-alerts), sent wherever security alerts go (email, webhook, ntfy), unless the event carries `delivered` ([below](#who-delivers-an-apps-alerts)). Each sender kind has its own switch on *Admin > System > Security alerts*, named after the app: "Alerts from Rigging", "Alerts from SHIP", on by default. With the switch off, the event is still stored and marked as an alert, but no security alert is raised or sent, except for `critical` events (below). Turning a kind's switch off is itself a security event in HomePort: it is audited and emailed to the Admins, and it never silences `critical` events. |
| `warning` | Stored in the Logbook with a badge |
| `info` | Stored in the Logbook |

**Notifications.** For alerts, HomePort deduplicates per `(source, type, subject)` (a left-out `subject` counts as a
value of its own) per hour, so one install can't silence another's alerts: the first goes out, later ones within the
next 60 minutes are only counted, and the next one sent after that says how many were held. At most 10 ordinary
alert notifications go out per source within any 60 minutes, over all its types and subjects. The one that reaches the limit
says that further ordinary ones are only kept in the Logbook until there's room again, which is within
an hour. The next ordinary one that goes out after that says how many weren't sent. If the source sends no more alerts,
no notification with that number follows.

**Critical events.** An event with `critical` and without `delivered` is always sent, through every security alert
channel, email included. It ignores the kind's alerts switch, the deduplication per `(source, type, subject)` and the
ordinary limit of 10 an hour, and isn't counted towards them. It has its own, higher cap instead: 30 an hour per
source, and the one that reaches it says so. Above that, HomePort sends one summary an hour per source, through every
security alert channel, with the count of critical events it didn't send. So a compromised sender can't send critical
notifications without limit, but it can't hide a critical event behind ordinary ones either. An event with
`critical` and `"delivered": "source"` is recorded and shown, marked "Also delivered by <app>", and not sent.

These alerts go through HomePort's usual security alert delivery (its channels, bounded queue and retries): ordinary
alerts as ordinary ones, and `critical` events as urgent ones. A `critical` event within its cap is never counted
into that queue's "held back" summary: when the queue has no room, it waits for room and is then sent as an alert of
its own. The throttle HomePort applies to its own alerts (per event and account or address) doesn't
apply to them: the deduplication and limit above take its place. How intake hands them to that delivery is HomePort's
own business.

A notification keeps to the rule of [HomePort's security alerts](development.md#security-alerts): only HomePort's own
words and fields it controls or has checked. It says, in HomePort's words, that an app reported an alert ("Rigging
reported an alert"), and gives the sender kind's app name, the first 8 characters of the install id, the `type`
(whose words are letters only), the time, and a link to the entry in HomePort's Logbook, where the Admin sees the
rest. It carries nothing else from the source: not its `name`, not `subject` (which still counts for deduplication),
not `data`, and not the link into the source.

**Retention.** HomePort keeps Logbook entries for 365 days by default (30 to 3,650, set on *Admin > Logbook
sources*) and deletes older ones once a day, far past the 8 days a late retry can still arrive in
([7.2](#72-acceptance-records)).

**Unknown types** (a new type, or a newer version of a known one) with a valid envelope are stored and shown generically: type, subject, time, severity, and `data` as
escaped JSON text, cut to 4,000 characters for display (the stored copy is whole). A known type whose `data` breaks
its schema is refused with `invalid-envelope`.

**Limits**, per source unless said otherwise:

| Limit | Value | Answer when over |
| --- | --- | --- |
| Body size | 16,384 bytes | `413 request.too-large` |
| Requests per token, before parsing | about 300 a minute (HomePort may tune it; senders stay far below) | `429 rate-limited` |
| Events (not heartbeats) | 60 a minute and 600 an hour | `429 rate-limited` |
| Heartbeats | 2 a minute | `429 rate-limited` |
| Ordinary alert notifications | 10 an hour | not sent; the one that reaches the limit says so, and the next one sent after them counts them |
| Critical alert notifications (`critical`, without `delivered`) | 30 an hour | not sent; the one that reaches the limit says so, and one summary an hour, through every channel, has the count |
| Acceptance records in the 7-day window (not heartbeats) | 100,000 without `critical`, plus a reserve of 1,000 with it | `503 store-full` / `503 critical-store-full` |

Each rate limit is a token bucket that starts full: the per-token bucket holds 300 and refills 5 a second; events take
one from a bucket of 60 that refills 1 a second and one from a bucket of 600 that refills 1 every 6 seconds; heartbeats
from a bucket of 2 that refills 1 every 30 seconds. A request refused by a limit takes nothing from that limit's buckets. A request that passes a bucket takes from it,
even if a later step refuses it. `Retry-After` is the time until
the request would pass, rounded up to whole seconds.

**Nothing in an event triggers an action in HomePort.** No event changes a setting, makes or applies a plan, calls a
URL, or sends anything but the notifications above.

### Who delivers an app's alerts

This is the OwnWaters rule for every sender:

1. **HomePort delivers routine alerts.** Once an app is a paired source (its registration approved), HomePort
   delivers that app's routine admin alerts, and the app stops delivering them itself. The handoff depends on HomePort
   being able to deliver: HomePort lets an Admin approve a source only while at least one of its security alert
   channels (email, webhook or ntfy) is set up and on; otherwise the approval page says why and links to the setup.
   Whenever any source is approved and no security alert channel is set up and on (turned off, removed, or showing
   "Needs setup"), HomePort keeps a warning on its overview and sources page that paired apps' routine alerts reach
   nobody. An Admin who turns off or removes the last such channel is also asked to confirm, and that is audited. A sender can't see HomePort's channels on the wire, so each
   sender has its own setting, off by default, to deliver routine alerts itself as well, and HomePort's warning tells
   the Admin to turn it on in each paired app. With it on, the sender treats routine alerts as it treats A/B ones
   (it delivers them itself, holds them back for up to about a minute, and marks them `delivered` only when its
   delivery counts), so nothing is sent twice. With it on, rule 2 covers only a routine alert whose own delivery
   didn't reach anyone (it failed, or the sender restarted during the hold-back). One the sender did deliver, even in
   a way that doesn't count, isn't delivered again by rule 2; it is still released without `delivered`, so HomePort
   notifies as usual.
2. **Fallback, per event.** If any routine admin alert the app would have delivered itself gets no `202` (`accepted` or `duplicate`) from intake
   within about 10 minutes of being queued, or is lost ([7.5](#75-losses)), the app delivers it itself, labelled
   "Logbook didn't confirm". That label belongs to the one event; it is not the "HomePort unreachable" status of
   [7.7](#77-when-homeport-is-unreachable), which is about no answers at all. If the event is still queued, the app
   adds `"delivered": "source"` to it only when its own delivery counts (below); otherwise the event reaches the
   Logbook without it, and HomePort notifies as usual.
3. **Two exceptions, always delivered by the app as well.** The app delivers these itself, at once, through whatever
   channels it has, and also sends them to the Logbook, because they are exactly the changes that could cut HomePort
   out. They are always sent with `"severity": "alert"` and with `critical` set to `"integration"` (A) or `"tier0"`
   (B); each sender's doc gives its A/B types that severity and value, and no other event carries `critical`. The app
   marks them `"delivered": "source"` **only** when its own delivery counts (below) and has succeeded. A sender whose
   only channel is an in-app banner, or whose own delivery failed or hasn't finished in time, sends them **without**
   `delivered`, so HomePort sends them as critical events (section 9): always, whatever the kind's switch, the
   deduplication or the ordinary hourly limit. The lists are the minimum every sender covers; each sender's own doc
   may add to them:
   - **A. The integration's own trust:** Dock pairing changes, Logbook source pairing or key rotation changes, framing
     or embedding changes, changes to HomePort's own sign-in client at the app, and adding, changing or
     removing any of the app's own delivery channels (below).
   - **B. Tier-0 changes:** protected groups, the app's own admin group, and break-glass or local admin use.

   For example, when someone changes the app's own admin group (B): a sender that emailed its admins sends the alert
   with `"delivered": "source"`, and HomePort records it without emailing again; a sender that only showed a banner
   sends it without `delivered`, and HomePort emails it.

   **Timing.** An A/B event is written to the queue in the same transaction as the change, and admitted and kept as a
   `critical` event under 7.3 from that moment, even when the queue is full. It is held back
   until the app's own delivery has resolved, for at most about 1 minute; the rest of the queue keeps flowing
   meanwhile. Only then does the app fix its body, with `delivered` if that delivery succeeded and counts, or without
   it otherwise, sign it and start sending it. If the app restarts before its own delivery has resolved, it sends the
   event without `delivered`, so HomePort emails it: a second email is better than none. Since the body hasn't been
   sent before, this isn't a change to a queued body in the sense of 7.3.

   **Delivery channel changes.** Adding, changing or removing any of the sender's own delivery channels (its email,
   webhook or push targets) is itself an A event: it is sent with `"critical": "integration"` and `"severity": "alert"`, and
   **always without `delivered`**, so HomePort always emails it. Each sender names it in its own namespace (Rigging's
   is `io.rigging.channel.changed.v1`) and marks it in its catalogue as a channel-change type; this contract sets the
   rule, not the type. For a channel-change type HomePort knows, an event that carries `delivered` is refused with
   `invalid-envelope` ([2.4](#24-strict-parsing)). For one it doesn't know, the rule is the sender's to keep, and its
   own tests show it ([11.3](#113-what-each-sender-tests-itself)).

**The `delivered` attribute.** `"delivered": "source"` says the source has already notified its own people about this
event: one of the exceptions, or a fallback event that reaches the Logbook late. A sender sets it only when it really
delivered a notification itself, by email, webhook or push, and none of its delivery channels has been added,
changed or removed in the last 24 hours (its own delivery **counts**). An in-app banner alone doesn't count, whatever
kind of event it is. For 24 hours after any channel is added, changed or removed, no delivery by the sender counts,
through any channel, old or new: the sender sends A/B events (and fallback copies) without `delivered`, so HomePort
emails them. For such an event
HomePort:

- stores and shows it as usual, in the Logbook and, for an alert, among its security alerts, marked "Also delivered by
  <app>" (the app name of the source's kind);
- doesn't send it through its own email, webhook or ntfy, whatever its severity and whether or not it is `critical`,
  and doesn't count it towards the notification deduplication or limits.

Events without `delivered` follow HomePort's normal severity routing above, email included.

**Adding `delivered` to a queued event.** When the app delivers a still-queued event itself (rule 2) and its delivery
counts, it adds
`"delivered": "source"` to the body, keeping the same `id`, `time` and everything else, signs the new bytes, and
resends those from then on. This is the only time a queued body changes. So that the mark always fits, a sender
keeps any event it might later mark a little under the cap: at most 16,363 bytes, leaving room for the 21 bytes of
`,"delivered":"source"` (Rigging keeps to 16,352).

HomePort deduplicates on `(source, id)` only, never on a hash of the body ([7.2](#72-acceptance-records)). So if
HomePort had in fact already accepted the first body and its answer was lost, the new one comes back `duplicate`,
HomePort keeps the first copy's stored data (body, signature and all), and the event may have been notified once by
each side; that is the accepted cost.

## 10. Threat model

- **A compromised sender** (or its token and current key, stolen together) can make up events, raise false alarms,
  flood the Logbook up to the limits, rotate its key, or go quiet. It can't act on anything through this path: events
  only produce records and notifications. The limits bound the noise, the silence warning catches the quiet, and
  revoking the source cuts it off at once.
- **The token alone, or the key alone**, gives no accepted event and no rotation: both are needed.
- **A stolen token** can revoke itself ([5.8](#58-revoking-its-own-token)), which disconnects the source. HomePort's
  admins hear of it: that alert isn't held back by the kind's alerts switch, the deduplication or the hourly limits, and
  it has places of its own in HomePort's alert queue, so a flood of other events from the source can't hide it. The
  exception is a full queue: when those places and the rest are all taken, it's only counted in the queue's "held back"
  summary. It can't be repeated to flood admins either, since each one takes a source an Admin approved.
- **`delivered`** lets a source stop HomePort's notifications for its own events. A compromised sender gains nothing
  by it that it couldn't get by not sending them at all, and the events still show in HomePort.
- **`critical`** can't be buried: a sender's admin can't raise ordinary alerts until the limit or the deduplication
  holds back the next email, or switch the kind's alerts off, and then make a tier-0 change quietly. A compromised
  sender that marks everything `critical` gets at most 30 emails an hour, plus a summary, per source.
- **A redirected channel:** a sender's admin points the sender's email (or webhook or push) at themselves, then makes a
  tier-0 change, hoping the sender marks it `delivered` so that HomePort only shows it. The change of channel is
  itself an A event that HomePort always emails, and for 24 hours afterwards no delivery by the sender counts, so the
  tier-0 change is emailed by HomePort too. Removing a channel works the same way.
- **Another source's credentials** can't speak for this source: keys are looked up through the token's registration,
  and the body's `source` must match it. **Another kind's token** can't speak for this kind: the kind comes from the
  token's owner, and both `source` and `type` are bound to it.
- **On a private Docker network** intake is plain HTTP, so anything that can watch that network can read events (they
  hold no secrets) and the token, and can drop requests or answer them itself. With a captured token it is then down to
  "the token alone" (no forged events), but fake answers can make a sender drop an event (a fake `202`), stall it (a
  fake `401`) or keep it out of its fallback. Fake rotation or status answers can stall it, but never cost it a key
  ([6.2](#62-the-senders-side-of-a-rotation)). HomePort's silence warning is the backstop. Where the network isn't
  private to the two containers, intake must use TLS. Signed receipts from HomePort are an open question.
- **Replay:** the signature covers the exact bytes, the window bounds their age, acceptance records catch repeats, and
  only a fresh, new heartbeat moves `lastHeard`. A draining key works for 15 minutes, and only for older events.
- **Untrusted content:** HomePort treats all of `data` as untrusted, uses only the parsed object, renders text as text
  in pages and email, and links only by the rule in [2.6](#26-links).
- **Resource use:** the size cap and the per-token limit come before any verifying or parsing; the record cap and its
  separate heartbeat store bound storage without letting a backlog hide a source's liveness.

## 11. Test vectors

HomePort owns the shared vectors: `docs/vectors/events-v1.json` in this repository, added with intake. HomePort makes
them with **throwaway test keys** that are marked as such in the file and used nowhere else. HomePort's tests run every
case through its intake. A sender copies the file unchanged into its own tests, noting the HomePort commit it came
from, and its CI fails if the copy differs from that commit's file.

A sender runs, through its own strict parser, every event request marked `parserCase` whose `schemaNamespace` is
`null`, `logbook` or its own kind. For each one it takes the kind from the owner of the request's `token` (not from
its own kind), and expects `parsed` for an accepted request and `invalid-envelope` for a refused one. It also gives
its signer the `body` bytes of each valid one, with the `pkcs8` key named by `signedWith`. The other cases (tokens,
signatures, state, limits) are HomePort's.

Because ECDSA signatures are randomised, a sender's signer can't reproduce a vector's `sig`. The sender checks
instead that its signer gives the vector's `keyid`, a header of the right form, and a signature that verifies over the
vector's body with the vector's public key. Parsers and HomePort's intake use the vector's own bytes and header.

### 11.1 Shape

All binary values are standard base64 unless a member name says otherwise.

```json
{
  "contract": "logbook-events 1.1",
  "warning": "TEST KEYS ONLY. These private keys are public. Never use them anywhere but tests.",
  "words": { "file": "pairing-words.txt", "sha256": "a14e96de73acba501ad72cc3c125f88a839554827c1c5e5ac3cf68d16ff1e5ac" },
  "homeportId": "<32 lowercase hex>",
  "keys": [
    { "name": "test-key-a", "spki": "<91 DER bytes>", "pkcs8": "<private key>", "keyId": "<22 base64url>" }
  ],
  "tokens": [
    { "name": "rigging-token", "owner": "rigging", "scopes": ["logbook:write"], "valid": true }
  ],
  "registrations": [
    {
      "name": "rigging-a", "token": "rigging-token", "source": "rigging://<32 lowercase hex>",
      "sourceUrl": "https://rigging.example.com", "state": "approved", "currentKey": "test-key-a",
      "drainingKey": null, "drainingCutoff": null, "generation": 0,
      "words": "<six words>"
    }
  ],
  "cases": [
    {
      "name": "valid-unknown-type",
      "description": "An unknown type with a valid envelope is accepted and stored generically.",
      "given": { "registrations": ["rigging-a"], "records": [], "heartbeatIds": [], "recordCap": null, "criticalReserve": null, "alertsOff": [] },
      "requests": [
        {
          "received": "2026-12-22T14:30:10.000Z",
          "restartBefore": false,
          "method": "POST",
          "path": "/api/admin/v1/logbook/events",
          "token": "rigging-token",
          "headers": [ ["Content-Type", "application/cloudevents+json"], ["Logbook-Signature", "keyid=\"...\", sig=\"...\""] ],
          "signedWith": "test-key-a",
          "parserCase": true,
          "schemaNamespace": null,
          "body": "<exact bytes>",
          "bodyText": "<the same bytes as text, left out when they aren't valid UTF-8>",
          "expect": {
            "status": 202,
            "json": { "status": "accepted" },
            "parsed": { "specversion": "1.0", "id": "...", "data": {} },
            "known": false,
            "notified": false,
            "link": null
          }
        }
      ]
    }
  ],
  "links": [ { "link": "/hosts/9a1c3e5f7b2d4a6c8e0f", "sourceUrl": "https://rigging.example.com", "href": "https://rigging.example.com/hosts/9a1c3e5f7b2d4a6c8e0f" } ],
  "untrusted": [ { "text": "postgres", "ok": true } ]
}
```

- A case is a sequence of requests against the state in `given`: the registrations in place, `records` and
  `heartbeatIds` (each `{ "source", "id", "time" }`) already accepted, `recordCap` and `criticalReserve`, smaller caps for the test in
  place of 100,000 and 1,000 (or `null`), and `alertsOff`, the sender kinds whose alerts switch is off (`[]` when none). Each request carries the HomePort clock to use (`received`) and whether HomePort
  restarts just before it (`restartBefore`), and its `expect` gives the `status`, and either `code` (for problem
  answers) or `json` (for other answers). Where a body parses, `parsed` is the object
  HomePort must get; `known` says whether HomePort applies a type schema; `link` is the link HomePort builds, or
  `null`; `notified` is `true` only when HomePort sends a notification for this event: a newly accepted `alert`
  without `delivered` that either has `critical` and is within the critical cap, or has no `critical`, its switch on,
  and isn't held back by the deduplication or the hourly limit of section 9.
- `headers` is an array of `[name, value]` pairs in the order sent, so a case can send a header twice.
- `signedWith` names the key that made the signature, or is `null` when the header is made up. Registration, status
  and rotation requests use the same request shape with their own paths.
- `parserCase` is `true` for an event request whose outcome a strict parser alone decides, given the kind of the
  request's token: a valid event, or one refused with `invalid-envelope`. `schemaNamespace` is the namespace whose type
  schemas that outcome depends on (`logbook` or a kind), or `null` when it depends on none (an unknown type, a
  malformed body, a namespace check). So a sender never runs a case that turns on another sender's schemas.
- `links` and `untrusted` test [2.6](#26-links) and the character rules of [2.5](#25-names-and-untrusted-text) on their own:
  `href` is `null` for a link that fails, and `ok` is `false` for text a sender must leave out (and HomePort shows as
  hidden).
- A request with `repeat` is sent that many times, each expecting the same answer (for the per-token limit).
- The vectors use a second sender kind, `ship`.
- The cases about one sender's own types (a known A/B type without `critical`, a channel-change type sent with
  `delivered`) come when HomePort implements that sender's catalogue.
- HomePort writes the file with `HOMEPORT_WRITE_VECTORS=1 dotnet test ... --filter-class *LogbookVectorWriter`; the keys
  stay, the signatures change.

### 11.2 Cases the file must have

- **Valid:** each shared type; an unknown type; an alert with `"delivered": "source"` (accepted, `notified` false) and
  the same without it (`notified` true); an A/B exception (a change to the app's own admin group, severity `alert`,
  `"critical": "tier0"`) sent with `"delivered": "source"`, as from a sender that emailed it (`notified` false), and
  the same sent without it, as from a banner-only sender (`notified` true, also with the kind's switch off and after 10
  ordinary alerts in the hour); `"critical": "integration"` on an alert; the same `id` first without and then with `delivered` (the second is
  `duplicate`, and the stored copy stays the first); a body with whitespace and members in another order; the most deeply
  nested `data` allowed (8 levels); `charset=utf-8` on the content type; a body of exactly 16,384 bytes; untrusted text
  at 128 code points and with non-ASCII letters, and a name at 64; event `time` at both edges of the window; a heartbeat
  at both edges of its window.
- **`io.logbook.security.weakened.v1`** (1.1, added when HomePort checks the type): with and without `by`; the same word
  before and after; with `"delivered": "source"`; two settings within an hour (both `notified`), then one of them again
  (not); and refused with `400 invalid-envelope` for a `subject` that is missing, names another setting, or has anything
  before or after the name; another severity, a `critical`, a missing or extra member, an empty or 65-character word, a
  word with a digit, a dot, a space, an uppercase letter, or a hyphen first, last or doubled, and a `by` that is empty
  or over 64 code points.
- **Unknown types:** an unknown `io.rigging.*` type, and a newer version of a known one (`io.logbook.events.dropped.v2`),
  each with `data` members no schema lists: accepted, stored and shown generically (`known` is `false`). The same with
  a repeated name, an escaped name, a fraction or a `null` inside `data`, or `data` 9 levels deep:
  `400 invalid-envelope`.
- **Signature:** a tampered byte; another key; a key of another registration; a rotation-tag signature sent as an
  event, and an event-tag signature sent as a rotation; the header missing, sent twice, with a parameter missing, extra
  or reordered, with two spaces after the comma, or with non-canonical base64url; a draining key past its cutoff.
- **Binding the kind and the namespace:**
  - a `rigging`-owned token registering `ship://<install id>`: `400 source-mismatch`;
  - an event with a `rigging`-owned token whose body says `source` is `ship://` with the registration's install id,
    and whose type is `io.rigging.test.unknown.v1`: `400 source-mismatch` (step 8);
  - the same, but with type `io.ship.test.unknown.v1`: `400 invalid-envelope` (the namespace is checked against the
    token's kind at step 7, before step 8);
  - a `rigging://` event of type `io.ship.password.changed.v1`: `400 invalid-envelope`;
  - a `rigging://` event of type `io.logbook.source.heartbeat.v1`: accepted;
  - an `external`-owned token at intake: `403 auth.scope`;
  - a status read by a `rigging`-owned token for the install id of a `ship://` source: `404 not-found`.
- **Strict parsing:** a repeated name at the top level and inside `data`, and one hidden by an escape (`"\u0069d"`); an
  unknown attribute; an extra and a missing `data` member of a known type; a `null`; `data` nested 9 levels; an
  uppercase `id`; a `time` with an offset, without milliseconds, and on February 30; integers written `1.0`, `1e2`,
  `-0`, `01` and `2147483648`; invalid UTF-8; a lone surrogate, written directly and as `\ud800`; a byte order mark; a
  shared type with the wrong severity; `delivered` set to `"homeport"`, to `"Source"`, to `""` and to `true`; `critical` set to `"tier-0"`, to `"Tier0"`, to
  `""` and to `true`, and a valid `critical` on a `warning` and on an `info` of an unknown type (`400 invalid-envelope`); a known A/B type sent without
  `critical`, and a known type that isn't A/B sent as an alert with `critical`; a known channel-change type sent with
  `"delivered": "source"` (`400 invalid-envelope`), and the same without it (accepted, `notified` true).
- **Request:** a body of 16,385 bytes (`413 request.too-large`, before any token check); another content type, another
  parameter, a trailing `;`, and a `Content-Encoding` (`415 request.media-type`); no token, and a refused token (`401`,
  any code); a token with another scope (`403 auth.scope`); a token over the per-token limit (`429`, before the scope
  check).
- **Revoking its own token:** `DELETE /logbook/sources/me` answers `204` and ends the registration; a repeat with the
  same token gets `401`; an event with that token afterwards gets `401`.
- **Registration:** an idempotent repeat; `already-registered`; `key-reused` for a key of another source; `source-taken`;
  a registration after the old one's token ended; each malformed member, including a `sourceUrl` with `:443`, a
  trailing `/`, an uppercase letter, `http://`, or an IPv4 number written `01`; the six words for a sample
  registration.
- **State and time:** `source-unregistered`, `source-pending`, `source-revoked`; `too-old` and `time-ahead`; the same
  `id` twice (`duplicate`); a resend of a recorded event just after `time + 7 days` (`duplicate`, not `too-old`) and a
  new event just after (`too-old`); `store-full`
  for a new event and `duplicate` for a recorded one at the cap; a `critical` event accepted while the ordinary cap is
  full, and `critical-store-full` once its own reserve is full, then accepted once the reserve's oldest record leaves the
  window; a heartbeat accepted while the source is at its cap;
  the same heartbeat twice (`duplicate`, and `lastHeard` moves once), also across a restart and at the very end of its
  window.
- **Rotation:** each step of the table in [6.1](#61-rotating-a-key) in order; a byte-identical retry after `expires`
  and after the drain gets the stored `200`; an event signed by the old key inside its cutoff during the drain.
- **Links:** `/` alone; 256 and 257 characters; `//host`; `/a//b`; `/a\b`; `/a:b`; a space; a control character; a
  non-ASCII character; `javascript:alert(1)`.

### 11.3 What each sender tests itself

Some rules only a sender can keep, because HomePort can't see them on the wire. Each sender's own tests show at least
that:

- adding, changing or removing any of its delivery channels sends its channel-change event as `"critical": "integration"`, severity
  `alert`, and never with `delivered`, whether or not its own delivery of that event succeeded;
- for 24 hours after such a change, A/B events and fallback copies go without `delivered`, even when its own delivery
  succeeded through a channel that didn't change, and after 24 hours they carry it again when it does;
- a banner alone, a failed or late delivery, or a restart during the hold-back never leads to `delivered`;
- with its "deliver routine alerts myself as well" setting on, routine alerts are delivered by the sender too and
  marked `delivered` only when that delivery counts; with it off (the default once paired), they are left to HomePort;
- if it sends `io.logbook.security.weakened.v1`, `by` is there for every change made through its own pages,
  API or command line, and left out only for one it read from its configuration or made automatically.

## 12. Versions

This is contract 1.1. The tags (`logbook/event/v1`, `logbook/key-rotation/v1`, `logbook/pairing/v1`) and the file name
`events-v1.json` carry the wire version, 1. Within 1.x, HomePort may add shared types, codes and limits, and this
page may add advice ("should") and permissions ("may") for senders, but no new "must" for what a sender already does,
except where a security fix needs one.
A sender treats a code it doesn't know as the table of [section 4](#4-answers-and-what-a-sender-does) says ("anything else",
or by its status). A new attribute, or a change to signing or parsing, is a new wire version. An existing type
version never gains a member: a new shape is a new `v<n>` ([2.2](#22-attributes)). A type's `severity`, `subject`,
`critical` and `delivered` rules are part of its version too: changing any of them, including adding an existing type
to a sender's A/B lists or marking or unmarking it as a channel-change type, means a new `v<n>`.

A sender that copies a newer vector file needs that minor's shared types in its parser before it runs the file's cases
for them. The copy it already has stays valid.

### Changes in 1.1

Nothing a 1.0 sender or a 1.0 HomePort does becomes invalid. A HomePort on 1.0 takes the new type as one it doesn't
know: stored, and raised as an alert.

- After HomePort refuses a loss report for good, the sender should wait before the next one: 1 hour, doubling up to 24,
  reset by what the refusal was for ([7.5](#75-losses)).
- On Disconnect, the sender may treat its own final event as lost after about a minute and disconnect anyway
  ([6.3](#63-revocation-and-ending)).
- New shared type `io.logbook.security.weakened.v1` ([8.3](#83-iologbooksecurityweakenedv1)), the first shared type with
  a `subject`: the setting's fixed name.
- HomePort's notification that reaches a source's hourly limit says that further ones are held back
  ([section 9](#9-what-homeport-shows-and-does)). Senders change nothing for it.

## 13. Open questions

1. Signed receipts: should HomePort sign its `202`s (for example with a key set at pairing, over `id`, the status and
   a hash of the body), so a forged answer can't make a sender drop events?
2. Batches (`application/cloudevents-batch+json`), if volume ever needs them.
3. Should a sender's own parts (Rigging's agents, say) sign their events end to end, with the sender forwarding them?
4. Severity overrides per `type` in HomePort; whether exports strip client addresses.

## Appendix: changes from Rigging's draft

This contract started as Rigging's design in [Rigging #39](https://github.com/joshlove007/Rigging/pull/39)
(`docs/design-events.md`). Rigging keeps its own types there and updates them to these names and rules.

**Renames**

| Rigging's draft | This contract |
| --- | --- |
| `Rigging-Signature` header | `Logbook-Signature` |
| `rigging/event/v1\n` | `logbook/event/v1\n` |
| `rigging/event-key-rotation/v1\n` | `logbook/key-rotation/v1\n` |
| `riggingUrl` | `sourceUrl` |
| `data.rigging` | `data.link` |
| `io.rigging.source.heartbeat.v1` | `io.logbook.source.heartbeat.v1` |
| `io.rigging.events.dropped.v1` | `io.logbook.events.dropped.v1` |
| `source` `rigging://<install id>` | `<kind>://<install id>`, the kind being `rigging` for Rigging |
| type grammar `io.rigging.<area>.<what>.v<n>` | `io.<namespace>.<area>.<what>.v<n>`, the namespace being the kind or `logbook` |
| `413 too-large` | `413 request.too-large` (HomePort's usual code) |
| `415 unsupported-media-type` | `415 request.media-type` (HomePort's usual code) |
| vectors in Rigging's repo | HomePort's `docs/vectors/events-v1.json` |

**Changes of substance.** Rigging's later commits on #39 already carry some of these (the kind and namespace
binding, the dedupe key, unknown types, heartbeat ids, token expiry); this list is against its first reviewed draft.

1. The two shared types of 1.0 leave out `subject` (Rigging's draft used `rigging`), have no `link`, and have fixed
   severities.
2. The kind is bound to the token's owner, and `type` to the kind or `logbook` ([2.2](#22-attributes), [5.1](#51-the-token)).
   A token without `logbook:write` gets HomePort's usual `403 auth.scope` rather than a `401`; senders treat it as a
   token problem.
3. New code `403 source-unregistered`, for a valid token with no registration.
4. The pairing words hash starts with the tag `logbook/pairing/v1\n`, and the word list is published as
   [`vectors/pairing-words.txt`](vectors/pairing-words.txt) (the same words, in the same order, as Rigging's agent
   pairing).
5. A registration ends when its token ends, by expiry as well as revocation, and the source can then pair again
   without `source-taken` ([6.3](#63-revocation-and-ending)).
6. After any `401`, a sender reads the status every 15 minutes and resumes if it works again (a locked-out address or a
   briefly disabled Admin, or a forged `401`, no longer stalls it for good).
7. Types HomePort doesn't know are held only to the generic parsing rules, not to a schema ([2.4](#24-strict-parsing)).
   Generic rules added for them: no `null` anywhere, member names of at most 64 characters, `data` at most 8 levels deep.
8. Heartbeats don't use acceptance records or their cap and never get `store-full`; HomePort keeps their ids durably
   for their window instead ([7.2](#72-acceptance-records)).
9. Set-aside `time-ahead` entries share one retry every 5 minutes, earliest `time` first, as a recommendation
   ([7.4](#74-time-ahead-and-clock-limits)).
10. Alert notifications are deduplicated per `(source, type, subject)`, not `(type, subject)`, so one install can't
    silence another's alerts.
11. `charset=utf-8` is allowed on the content type; base64 must be canonical; the link rule spells out its characters
    (printable ASCII, and no `:`); `sourceUrl` has an exact grammar; untrusted text allows a plain space, and HomePort
    hides rather than refuses text whose characters fail on its side; names the source owns are at most 64 code points,
    untrusted text at most 128; `key-reused` covers keys of any source; rotations need an approved registration.
12. The status read adds `lastHeard`, and a status read never moves it.
13. A sender's vector test checks that its signature verifies, not that it equals the vector's (ECDSA is randomised).
14. The per-token limit comes before the scope check and replaces the admin API's general limits on the Logbook routes,
    so the order is: size, media type, token, per-token limit, scope.
15. The OwnWaters rule for who delivers alerts, with the new optional attribute `delivered`
    ([Who delivers an app's alerts](#who-delivers-an-apps-alerts)), takes the place of Rigging's local fallback for
    alerts: the per-event fallback copy is labelled "Logbook didn't confirm", and `delivered` is set only when the
    app's own delivery (email, webhook or push) counts. Adding `delivered` is the one change ever made to a queued
    body.
16. Events carry names and ids only, never secrets; HomePort hides text that looks like a credential rather than
    refusing the event ([2.5](#25-names-and-untrusted-text)).
17. New optional attribute `critical` (`"integration"` or `"tier0"`), which senders must set on their A/B exceptions.
    Without `delivered`, HomePort always sends those, past the alerts switch, the deduplication and the ordinary limit,
    up to 30 an hour per source with an hourly summary beyond. Turning a kind's alerts switch off is a security event.
18. For 24 hours after any delivery channel is added, changed or removed, no delivery by the sender counts towards
    `delivered`, and the change itself is an A event always sent without `delivered` (Rigging's `io.rigging.channel.changed.v1`).
19. The handoff of routine alerts depends on HomePort having a working security alert channel, and each sender has a
    setting to deliver routine alerts itself as well. Events with `critical` have their own reserve of 1,000
    acceptance records. A lost loss report keeps its `since`. A rotation that reaches `expires` without a conclusive
    answer is settled by the status read.
20. New route `DELETE /api/admin/v1/logbook/sources/me`, so a sender can revoke its own token on Disconnect. New code
    `503 critical-store-full` when a source's reserve of 1,000 recent `critical` events is full. The duplicate check
    comes before the time window, and records are kept until `time + 8 days`. A `415` makes the sender retry one request
    (an event, or a heartbeat when nothing is queued) every 15 minutes instead of reading the status, and a
    `critical-store-full` sets the critical events aside while ordinary ones keep flowing.
