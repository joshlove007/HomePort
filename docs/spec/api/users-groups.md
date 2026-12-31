# API contracts: users and groups

Conventions: [index.md](index.md). Tables: [../data-model.md](../data-model.md).

## User row (as returned by Organizr)

| Field | Type | Notes |
|---|---|---|
| `id` | int | |
| `username` | string | Unique (case-insensitive), <= 50, HTML-escaped on write. |
| `password` | string | bcrypt hash (`$2y$...`). **Organizr returns it to admins; HomePort MUST NOT** (omit the field). |
| `email` | string | <= 50; placeholder `<10 random chars>@placeholder.eml` when unknown. |
| `plex_token` | string/null | Plex auth token captured at Plex sign-in. HomePort SHOULD omit it from API output. |
| `group` | string | Group **name** copy (denormalised; may be stale after a group rename). |
| `group_id` | int | Authoritative group. |
| `locked` | int/null | 1 = lock screen engaged. |
| `image` | string | Avatar URL/path. |
| `register_date` | string | `YYYY-MM-DD HH:MM:SS` (UTC) – OIDC-created users get `YYYY-MM-DDTHH:MM:SSZ`. |
| `auth_service` | string | `internal` or `google::<base32 secret>` (TOTP). Never return the secret (HomePort). |

## Group row

| Field | Type | Notes |
|---|---|---|
| `id` | int | Row id (used in group URLs). |
| `group` | string | Name, unique, <= 50. |
| `group_id` | int | Privilege level: 0 Admin, 1 Co-Admin, 2 Super User, 3 Power User, 4 User, custom groups 5.., 999 Guest. Lower = more privileged. |
| `image` | string | Icon reference. |
| `default` | 0/1 | Group given to new users (exactly one; never 0 or 999). |

---

## GET /api/v2/users

* **Auth:** 1. Query flag `includeGroups` (presence) adds groups.
* **200**; `data` = a bare JSON array of user rows (ordered by `id`) without `includeGroups`, or `{"users": [...], "groups": [group rows by group_id]}` with it. Correction 2026-12-18: the bare array was observed by black-box parity testing against the upstream and fork containers (tests/HomePort.Parity); the earlier `{"users": [...]}` wording was wrong.

## GET /api/v2/users/{id}

* **Auth:** 1. **200**; `data` = user row, or `null`/`false` when no such id (unverified which; no 404).

## POST /api/v2/users

* **Auth:** 1 (no FK check on this route). Body: `username`, `password`, `email`.
* Errors (all **409**): `"Username was not supplied"`, `"Password was not supplied"`,
  `"Email was set not supplied"`, `"Email is not a valid email"` (with `data: {"email": "..."}`),
  `"Username: X or Email: Y is already taken"` (case-insensitive match on either column against
  either value), `"String is over limit of: N"` (username 50, email 50, password 200).
* A new `username`, here and in `PUT`, MUST be 2 to 50 letters (a to z), digits, dots, dashes or underscores, starting with
  a letter or digit, and not `guest`; else **422** (deliberate divergence: apps behind the gate reject other names). A name
  an account already has stays valid.
* Effects: new row with default group, bcrypt password, Gravatar URL for the email
  (`https://www.gravatar.com/avatar/<md5(lowercase trimmed email)>?s=100&d=mm`), `register_date` now (UTC).
  While Gravatar is off (*Admin > Profiles*, new installs), the URL is still stored but every answer leaves it out: `image`
  is null, or empty in the signed-in user's object.
* **200** `"User created"`, `data: null`.
* While the default group is Co-Admin, a session MUST confirm it's them (`current_password` or `code`) and a token or API
  key gets **403** (deliberate divergence, security).

## PUT /api/v2/users/{id}

* **Auth:** 998. Editing another user's id additionally requires level 1 (401 `"Not Authorized"`).
* Body (JSON): any user columns; unknown keys dropped.
* Rules, in order:
  1. Unknown id -> **404** `"User was not found"`.
  2. Target is an Admin (group_id 0) and caller is not -> **401** `"Cannot update admin unless you are admin"`.
  3. `username`: empty -> **409**; HTML-escaped; unique against other users' username **and** email ->
     **409** `"Username: X is already taken"`; <= 50.
  4. `email`: empty -> **409**; must be valid -> **409** `"Email is not a valid email"`; unique -> **409**; <= 50.
  5. `group_id`: caller level > 1 -> **401** `"Cannot change your own group_id"`. An Admin editing
     themself is forced to stay 0. A non-admin setting their own group to 0 -> **401**
     `"Only admins can make others admins"`. Unknown group -> **404** `"group_id does not exist"`.
     The `group` name column is set from the group. Organizr turns an **empty string** into 0
     (Admin) and lets a Co-Admin promote *other* users to 0; HomePort MUST reject both
     (deliberate divergence, security).
  6. `password`: empty -> **409** `"Password was set but empty"`; stored as bcrypt.
  7. `register_date` present -> **409** `"Cannot update register date"`.
  8. `locked`, `image`, `plex_token`, `auth_service` accepted as given (image HTML-escaped).
     HomePort SHOULD restrict `auth_service`/`plex_token` to self-service flows.
* HomePort MUST ask for the caller's current password, sent as `current_password`, when they change their own
  `username`, `password` or `email`; missing or wrong -> **403**, nothing saved (deliberate divergence, security).
* HomePort MUST ask a session to confirm it's them (`current_password` or `code`) when it changes another Admin's or
  Co-Admin's `username`, `password` or `email`, or makes someone one; else **403**, nothing saved. A token or API key
  can't change any of the three, `group_id` or `locked` for an Admin or Co-Admin, or move anyone into those groups ->
  **403** (deliberate divergence, security). Every other user and group works as in Organizr.
* **200** `"User info updated"`.

## DELETE /api/v2/users/{id}

* **Auth:** 1. Own id -> **409** `"Cannot delete your own user"`. Unknown -> **404** `"id not found"`.
* Effects: all of the user's session rows deleted, then the user. **204** `"User deleted"`.
* Organizr lets a Co-Admin delete an Admin; HomePort SHOULD require Admin to delete an Admin.
* A token or API key can't delete an Admin or Co-Admin -> **403** (deliberate divergence, security).

## POST /api/v2/users/register (Later, behaviour for reference)

* **Auth:** none. Body: `email`, `username`, `password`, `registrationPassword` – each missing ->
  **422** `"<Field> was not supplied"`.
* `registrationPassword` must equal the decrypted config `registrationPassword` -> else **401**
  `"Registration Password was incorrect"`. (The wizard stores this value unencrypted; a plain value
  fails to decrypt, so registration only works after the value has been re-saved through settings.
  Unverified – include in parity tests.)
* Creates the user (rules as POST /users), signs them in for `rememberMeDays`. **200**.

## POST /api/v2/users/recover (Later)

* Body `email`. Missing -> **422**. Mailer plugin disabled -> **422** `"Email functionality is not enabled"`.
* If a user has that email: password replaced with a random 10-char `[0-9A-Z]` string which is emailed.
* Always **200** with a non-committal message (no account enumeration).

---

## GET /api/v2/groups

* **Auth:** 1. Query flag `includeUsers` adds users. **200**; `data` = `{"groups": [...]}` (+ `users`).

## GET /api/v2/groups/{id}

* **Auth:** 1. `{id}` is the **row id**. **200**; `data` = group row or null.

## POST /api/v2/groups

* **Auth:** 1 + FK. Body: `group` (required, **422** `"Group name was not supplied"`; unique **409**;
  <= 50), `image` (required, non-empty, **422**), `default` (optional).
* `group_id` is assigned as (highest existing group_id other than 999) + 1; any supplied value is
  overwritten.
* Organizr does **not** clear other groups' `default` here (quirk); HomePort should keep a single
  default.
* **200** `"Group added"`.

## PUT /api/v2/groups/{id}

* **Auth:** 1. Unknown -> **404** (message text says "category", quirk). No body -> **422**.
* `group_id` present -> **409** `"Cannot change group_id"`.
* `group`: non-empty, unique, <= 50. `image`: non-empty.
* `default` on group 0 or 999 -> **409** `"Setting <name> as default group is not allowed"`; truthy ->
  others cleared, stored as 1.
* Renaming does **not** update the `group` name copy in `users` (Organizr quirk; HomePort should
  derive names from `group_id`).
* **200** `"Group info updated"`.

## DELETE /api/v2/groups/{id}

* **Auth:** 1. Group 0 or 999 -> **409** `"Cannot delete group: <name> as it is not allowed"`.
  Users still assigned -> **409** `"Cannot delete group as group still has users assigned to it"`.
  Unknown id -> Organizr also answers the first 409 (its lookup result compares equal to 0); HomePort
  should answer **404** `"id not found"`.
* **204** `"Group deleted"`. Tabs referencing the removed level are not changed.
