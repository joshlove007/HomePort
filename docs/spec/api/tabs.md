# API contracts: tabs and categories

Conventions: [index.md](index.md). Table definitions: [../data-model.md](../data-model.md).
All routes here require level **1** (Admin/Co-Admin or API key). `POST` routes additionally
need the form key or API key (FK).

## Tab object

| Field | Type | Meaning |
|---|---|---|
| `id` | int | Row id. |
| `order` | int | Sort key (ascending = menu order). |
| `category_id` | int | Refers to `categories.category_id` (**not** `categories.id`). `0` = the built-in "Unsorted" category. |
| `name` | string | Display name, unique (case-insensitive), <= 50 chars, stored HTML-escaped. |
| `url` | string | Main URL. For type 0 this is an internal API path such as `api/v2/page/homepage`. |
| `url_local` | string/null | Alternative URL for clients on a local network. |
| `default` | 0/1 | Tab opened at start-up (only one). |
| `enabled` | 0/1 | Disabled tabs are hidden from everyone. |
| `group_id` | int | **Least privileged** group allowed (users with group id <= this see the tab). |
| `group_id_max` | int | **Most privileged** group allowed (users with group id >= this see the tab). Default 0. |
| `add_to_admin` | 0/1 | Also show to level <= 1 even if outside the group range. |
| `image` | string | Icon reference (see "Icon references"). |
| `type` | int | `0` = internal ("Organizr") page loaded into the portal, `1` = iframe, `2` = open in new window. (UI code also treats `3` like a new-window tab; meaning unverified.) |
| `splash` | 0/1 | Show on the splash/launcher grid. |
| `ping` | 0/1 | Show up/down status using `ping_url`. |
| `ping_url` | string/null | host, host:port or URL to probe. |
| `timeout` | int | `0` none, `1` auto-close the tab after `timeout_ms` of inactivity, `2` auto-reload every `timeout_ms`. |
| `timeout_ms` | int | Milliseconds for `timeout`. |
| `preload` | 0/1 | Load the tab's content at start-up. |

### Visibility rule (used for menus and `/launch`)

Forward auth by tab name does **not** use this rule: it only takes the tab's `group_id` as the
threshold (see api/auth.md).

A tab is visible to a caller with group id *g* when `enabled = 1` and
`group_id_max <= g <= group_id`. If *g* <= 1, every enabled tab with `add_to_admin = 1` is added
(de-duplicated). Guests have *g* = 999.

### URL variables

When tabs are returned for display (`GET /tabs`, `/launch`) these placeholders in `url` and
`url_local` are substituted from the caller: `{domain}` (request Host header), `{username}`,
`{username_lower}` (Organizr substitutes the username **without** lowercasing; HomePort should
lowercase and note the difference), `{email}`, `{group}` (group name), `{group_id}`, `{komga}`
(value of the caller's `komga_token` cookie). `GET /tabs/{id}` returns the raw stored values.

### Icon references

`image` (tabs, categories, groups, bookmarks) is one of:
* a relative path, e.g. `plugins/images/tabs/plex.png` (bundled asset) or `data/userTabs/x.png`
  (admin upload) – both relative to the Organizr web root;
* an absolute URL;
* `<set>::<name>` where set is `fontawesome`, `materialize` (Material Design Icons), `themify`,
  `simpleline`, `weathericon`, `alphanumeric` (literal text) or `url` (name is a URL).

HomePort must ship its **own** icon assets; bundled Organizr images must not be reused (an importer
can map well-known `plugins/images/tabs/<app>.png` names to HomePort's own icons or copy the
user's own uploads from `data/userTabs`).

---

## GET /api/v2/tabs

* **200**; `data`:

| Key | Content |
|---|---|
| `tabs` | All tab rows ordered by `order` ascending, URL variables substituted. |
| `categories` | All category rows ordered by `order` ascending. |
| `groups` | All group rows ordered by `group_id` ascending. |

## GET /api/v2/tabs/{id}

* Not found -> **404** `"id not found"`. Caller level > tab `group_id` -> **401** `"Not Authorized"`.
* **200**, `data` = raw tab row.

## POST /api/v2/tabs

* Body: any tab fields (unknown keys ignored; an explicit `id` is honoured if given).
* Defaults: `group_id` = group id of the default group; `category_id` = `category_id` of the default
  category; `enabled` 0; `default` 0; `type` 1; `order` = current max + 1.
* Validation: `name` required (**422** `"Tab name was not supplied"`), trimmed + HTML-escaped,
  unique (**409** `"Tab name: X is already taken"`), <= 50 chars (**409**); at least one of
  `url`/`url_local` (**422** `"Tab url or url_local was not supplied"`); `image` required (**422**
  `"Tab image was not supplied"`). HomePort also refuses (**422**) an address of a type 1 or 2 tab that is neither a full
  http(s) URL nor a path starting with `/`, also when an update only changes the type;
  Organizr saves it. Empty body -> **422** `"no data was sent"`.
* **200**, `message: "Tab added"`, `data: null` (new id is not returned).

## PUT /api/v2/tabs (reorder)

* Body (JSON): array of objects each with **exactly** two keys `id` and `order` (both non-zero).
* Each element updates that tab's `order`. An element with a different key count stops processing
  (earlier elements stay applied) -> **422** `"data is malformed"`; zero/missing values -> 422 for that
  element; empty array/non-array -> **422** `"data is empty or not in array"`.
* **200** `"Tab Order updated"`.

## PUT /api/v2/tabs/{id}

* Body (JSON): any subset of tab fields; unknown keys ignored. Unknown id -> **404**
  `"No tab info found"`; no body -> **422**.
* `name`: same rules as create (uniqueness excludes this tab). `default` truthy -> every other tab's
  `default` is cleared first. Range check: resulting `group_id` must be >= resulting `group_id_max`,
  else **409**.
* **200** `"Tab info updated"`.

## DELETE /api/v2/tabs/{id}

* Unknown -> **404** `"id not found"`. Success -> **204** `"Tab deleted"`.

---

## Category object

| Field | Type | Meaning |
|---|---|---|
| `id` | int | Row id. |
| `order` | int | Menu order. |
| `category` | string | Name, unique, <= 50, HTML-escaped. |
| `category_id` | int | Key referenced by `tabs.category_id`. `0` = "Unsorted" (created at install). |
| `image` | string | Icon reference. |
| `default` | 0/1 | Category given to new tabs without one. |

## GET /api/v2/categories

Same payload as `GET /api/v2/tabs`.

## POST /api/v2/categories

* Defaults: `default` 0, `order` max + 1, `category_id` max + 1.
* `category` required (**422** `"Category name was not supplied"`), unique (**409**), <= 50;
  `image` required (**422** `"Category image was not supplied"`).
* **200** `"Category added"`.

## PUT /api/v2/categories (reorder)

Same contract as tab reorder; message `"Category Order updated"`.

## PUT /api/v2/categories/{id}

* Unknown -> **404** `"No category info found"`. Name rules as above. `default` truthy clears others.
* **200** `"Category info updated"`.

## DELETE /api/v2/categories/{id}

* Unknown -> **404** `"id not found"`; success **204** `"Category deleted"`. Tabs pointing at the
  deleted `category_id` are **not** changed (they become orphaned; HomePort should show them as
  Unsorted).

---

## Value encoding notes

The Organizr UI sends booleans as JSON `true`/`false` or strings; SQLite stores whatever it gets.
HomePort should accept `true/false`, `1/0`, `"1"/"0"`, `"true"/"false"` for 0/1 columns and always
return integers 0/1 for them (Organizr returns the stored value as-is; parity tests should compare
truthiness, not type).
