# Invites, Chat, Health checks and ShuckStop

Four of Organizr's plugins, rebuilt for HomePort ([spec/plugins.md](spec/plugins.md)). Each is off until an admin turns
it on (the switches on *Admin > Plugins*, `/admin/plugins`, which lists every plugin with its status), has a settings
page under it (Co-Admins and Admins), keeps Organizr's config keys (so the importer and
`/api/v2/config` carry them, see [import.md](import.md#chat)) and answers Organizr's routes under `/api/v2/plugins/...`.
While a plugin is off, its Organizr routes do nothing and answer the default envelope (200, `data` null), as the
Bookmarks routes do. Bookmarks and Speed test are documented with the rest of the portal; PHP Mailer is HomePort's
email settings ([email-and-self-service.md](email-and-self-service.md)).

On those pages Co-Admins change the switches, limits and schedules. Who may use a plugin (INVITES-Auth-include and the
invite limits, CHAT-Auth-include, HEALTHCHECKS-Auth-include) and where it sends requests or email (the ping server and
services, the deal list address, the ShuckStop recipients) are an Admin's, as in /api/v2/config, where these
sections are Admin-only: the fields are read-only for Co-Admins and their saves keep the stored values. A changed
"who may" group, on the pages or through the config API, must be one the plugin accepts (422 otherwise).

## Invites

*Admin > Plugins > Invites* (`/admin/plugins/invites`). An invite is a code that lets someone create their own HomePort
account in a group you pick, without opening self-registration to everyone.

- **Codes** are 12 characters from `A-Z` and `2-9` without the look-alikes `O`, `I`, `0` and `1` (60 random bits),
  shown as `ABCD-EFGH-JKLM`. HomePort shows a code once, when it's made, and stores only its SHA-256; dashes, spaces
  and case don't matter when it's typed. **Copy invite link** gives a link to send, on the public address (the one you
  have open when none is set), or copy the code, or tick *Email the invite* (needs [email](email-and-self-service.md)
  and a link address): the email carries a link to `/signin/invite?code=...` and the code.
- **Each invite** has a group (never Admin, Co-Admin or Guest), a number of uses (1 to 100, default 1) and an
  expiry (1 to 365 days, default from the settings). An address on the invite becomes the new account's address, so an invite with an address works once.
  Without one, the person may give an address of their own or leave it out.
- **Redeeming** (`/signin/invite`, which the sign-in page links to as **Have an invite code?** while invites can be used, or `POST /api/v2/plugins/invites/{code}`) creates a local account under the
  self-registration rules: the user name, email, principal names and directory names must be free, the password
  follows the usual rules, and the account's name and email aren't trusted for single sign-on matching (`AuthSource`
  `register`). It works while the plugin is on, unless sign-in is set to the directory only. Each address may try
  20 codes or redemptions an hour; successes (`invite.redeem`) and unknown, used or expired codes
  (`invite.redeem-rejected`) are audited with the address.
- **Who makes them.** *Who can make invites* is Organizr's `INVITES-Auth-include` (default Co-Admins and above).
  Co-Admins and Admins see and delete every invite. People below Co-Admin (through the API) see only their own,
  can't invite into a group above their own, can have *Unused invites per person* at a time
  (`INVITES-maximum-invites`, 0 is no limit) and delete their own only with `INVITES-allow-delete-include`. Anyone can
  make 30 invites an hour.
- **Not yet (Later):** sharing Plex libraries, creating Emby, Komga or Nextcloud accounts. Their keys stay in the
  unmapped bag (secret ones in the secret store) for when they're built. Imported Organizr invites create HomePort
  accounts in the default group.

Organizr routes: `GET /api/v2/plugins/invites/settings` (Co-Admin), `GET` and `POST /api/v2/plugins/invites` (list and
create, `INVITES-Auth-include`), `GET /api/v2/plugins/invites/{code}` (check a code, anyone), `POST .../{code}`
(redeem: `username`, `password`, optional `email`, optional `passwordConfirm`), `DELETE .../{code}` (by code or by row id).
Rows use Organizr's `invites` columns (`id`, `date`, `email`, `username`, `dateused`, `usedby`, `valid` `Yes`/`No`,
`type`, `invitedby`) plus `group_id`, `uses`, `max_uses` and `expires`; `code` and `ip` are always null (HomePort
keeps neither). Create takes `username` (who it's for), `email`, `group_id`, `days`, `uses` and `sendEmail` (default:
email it when there's an address and email works) and answers the row with its `code`, the only time it's sent.

## Chat

*Admin > Plugins > Chat* (`/admin/plugins/chat`); the room is `/plugins/chat`, also in the account menu of everyone
who may use it.

- **Who:** signed-in people in `CHAT-Auth-include`'s group and above (default Co-Admins). Guests never.
- **Messages** are plain text: at most 1000 characters and 20 lines; control characters and the invisible direction
  overrides are dropped. Nothing in a message is read as markup: the page encodes it and its script only sets text.
  Each person can send 20 a minute. Only the newest `CHAT-messageLoadLimit` (default 200, at most 500) are shown.
- **Live:** the page listens on a server-sent event stream (`/api/plugins/chat/stream`); no outside service (Organizr
  used Pusher, whose keys are kept unused in the unmapped bag and secret store). An open stream checks every 30
  seconds that its session still works and its group may still chat, and ends otherwise. A stream more than 64 events behind ends too, and the page reconnects and reloads the history. At most 200 streams, 5 per
  person. With several HomePort instances, people on another instance see new messages when they reload.
- **Deleting:** Co-Admins and Admins delete single messages on the chat page or the admin page, or all of them
  (audited as `chat.delete` / `chat.clear`, without the text). *Keep messages for* deletes older ones once a day (0,
  the default, keeps them as Organizr does).
- The sender's address is never stored (Organizr's `ip` column).

Organizr routes: `GET /api/v2/plugins/chat/settings` (Co-Admin), `GET` and `POST /api/v2/plugins/chat/message`
(`CHAT-Auth-include`; post takes `message`). Rows: `id`, `username` (the display name at the time), `gravatar` (the
author's picture; null for a Gravatar one while Gravatar is off on *Admin > Profiles*), `uid` (their user id), `date`, `ip` (null) and `message`.

## Health checks

*Admin > Plugins > Health checks* (`/admin/plugins/healthchecks`). Not the HealthChecks homepage widget, which shows
checks' states: this plugin *feeds* them. For each service, HomePort requests its address (and a second one, when
set; both must answer) and pings its check on [healthchecks.io](https://healthchecks.io/docs/http_api/) or your own
Healthchecks server: `<ping URL>/<check id>` when it answered, `<ping URL>/<check id>/fail` when it didn't.

- **Up** means any answer below 400 (redirects aren't followed and count as up), and 401 or 403 when
  `HEALTHCHECKS-401-enabled` / `HEALTHCHECKS-403-enabled` say so.
- **Outbound rules:** one GET each, headers only, 10 seconds; no cookies, no proxy; certificates checked. The
  connection never goes to loopback, link-local (169.254.169.254 included), multicast or cloud metadata addresses,
  checked on the address actually dialled (private LAN addresses are fine). Addresses with a user name or password
  are refused. A check id is a UUID or a project ping key and slug (`key/slug`). Neither addresses nor errors are logged.
- **When:** *Run now* on the page, `GET /api/v2/plugins/healthchecks/run` (`HEALTHCHECKS-Auth-include`, from HomePort's
  pages or a script; 6 a minute per person; audited as `healthchecks.run`), and the cron schedule
  (`HEALTHCHECKS-cron-run-schedule`, server time zone) while `HEALTHCHECKS-cron-run-enabled` is on. One run at a time.
- **Results** (up or down, what was seen, whether the ping got through) are kept, the newest 100 per check and at
  most about 30 days (longer after HomePort was off). The run route answers each service's `name`, `up`, `detail` and `pinged`; never addresses or ids.
- Services are Organizr's `HEALTHCHECKS-all-items`: a JSON list of `{name, uuid, internalURL, externalURL, enabled}`
  (HomePort also reads `url` and other spellings of those names). Through `PUT /api/v2/config` it may be sent as a JSON
  array or as its JSON text; a changed list must be all services HomePort can run, else 422. A check id lets anyone
  send pings, so below Admin it reads `***Secure***` on the page and in `/api/v2/config`.

## ShuckStop

*Admin > Plugins > ShuckStop* (`/admin/plugins/shuckstop`). Watches deals on WD easystore, My Book and Elements
external drives (8 to 20 TB) and emails new ones on the models and sizes you tick to the addresses in
`SHUCKSTOP-emails`, each deal once.

Organizr compared a deal list it shipped with; HomePort doesn't ship one. Set *Deal list address* to a JSON feed you
trust, read with the health checks' outbound rules (one GET, at most 1 MB):

```json
{"deals": [
  {"id": "shop-2026-12-01-14tb", "title": "WD easystore 14TB", "family": "easystore", "capacityTb": 14,
   "price": 179.99, "currency": "USD", "retailer": "Shop", "url": "https://shop.example/deal"}
]}
```

A bare list works too. `family` is `easystore`, `my-book` or `elements` (spaces and case don't matter; without it the
`model` or `title` is searched), `capacityTb` a number or text like `14TB`. Deals HomePort can't place are skipped;
titles are cleaned and cut, and only http(s) links are kept. Without `id`, the deal's family, size, price and link
identify it. Runs: *Check now*, `GET /api/v2/plugins/shuck-stop/run` (Co-Admin, 4 a minute, audited as
`shuckstop.run`), and the cron schedule. A deal counts as sent to an address only once the mail server took the email, so a failed email is tried again on the next run (`shuckstop.email-error` in the audit log). The `shuckstop.sent` section remembers, per address, every deal still in the feed and the newest 500 that left it.
