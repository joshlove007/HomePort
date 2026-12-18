# API contracts: plugin list, Bookmarks plugin, SpeedTest plugin

Conventions: [index.md](index.md). Plugin behaviour: [../plugins.md](../plugins.md).

## Plugin list

### GET /api/v2/plugins, /api/v2/plugins/enabled, /api/v2/plugins/disabled

* **Auth:** none (any caller, including guests).
* **200**; `data` = object keyed by plugin key (`Bookmark`, `Chat`, `HealthChecks`, `Invites`,
  `PHP Mailer`, `ShuckStop`, `SpeedTest`) – filtered to enabled / disabled for the sub-routes. Only
  plugins whose `license` list contains the install's config `license` value are listed. When
  Organizr is not installed `data` is `false`.
* Each value:

| Field | Meaning |
|---|---|
| `name` | Display name. |
| `author`, `category`, `link`, `version` | Informational. |
| `license` | Comma list (`personal`, `business`). |
| `idPrefix`, `configPrefix` | Prefix of the plugin's config keys (`<PREFIX>-...`). |
| `dbPrefix` | Table prefix if the plugin owns tables (Bookmark: `BOOKMARK`). |
| `image` | Plugin logo path (assets not to be reused). |
| `settings`, `bind`, `homepage` | UI flags. |
| `api` | Settings route (e.g. `api/v2/plugins/speedtest/settings`) or false. |
| `enabled` | Value of config `<configPrefix>-enabled`. |

Enabling/disabling a plugin is done with `PUT /api/v2/config` on `<PREFIX>-enabled`.

---

## Bookmarks plugin

Every bookmark route first requires config `BOOKMARK-enabled` = true and an installed DB. If not,
the route does nothing and answers the **default envelope (200, success, data null)** – not an
error. On first use the two tables are created if missing.

### Bookmark object (`BOOKMARK-tabs` row)

| Field | Type | Notes |
|---|---|---|
| `id` | int | |
| `order` | int | Ascending display order within its category. |
| `category_id` | int | Refers to `BOOKMARK-categories.category_id`. |
| `name` | string | Unique (case-insensitive), <= 50, HTML-escaped. |
| `url` | string | Link target (opened in a new browser tab). |
| `enabled` | 0/1 | |
| `group_id` | int | Visible to callers whose group id <= this. |
| `image` | string | Icon reference (see api/tabs.md). |
| `background_color` | string | `#RGB` or `#RRGGBB`. |
| `text_color` | string | `#RGB` or `#RRGGBB`. |

### Bookmark category object (`BOOKMARK-categories` row)

`id`, `order`, `category` (unique, <= 50), `category_id`, `default` (0/1). No image.

### GET /api/v2/plugins/bookmark/page

* **Auth (observed):** Organizr passes the *row* of the Organizr tab whose `url` is
  `api/v2/plugins/bookmark/page` to its level check. In practice: if such a tab exists, **every**
  caller passes (guests included); if it does not, only level-0 callers (Admin / API key) pass,
  others get **401** `"Not Authorized"`. Individual bookmarks are then filtered by the caller's level.
  HomePort SHOULD instead require the caller to see that tab (or pass the Bookmarks homepage item
  gate) and document the difference.
* **200**; `data` = an HTML fragment string listing, for each bookmark category (by `order`) that has
  at least one visible bookmark, the category name and its bookmarks (`enabled` = 1,
  `group_id` >= caller level, by `order`), each as a link with icon, name, text colour and a
  background gradient derived from `background_color` (darker on the left, lighter on the right).
* HomePort may render its own markup; the markup is not a compatibility surface. A structured
  alternative (`categories[] -> bookmarks[]`) is recommended for HomePort's own UI.

### GET /api/v2/plugins/bookmark/setup/tab

* **Auth:** 1. If an Organizr tab with `url` = `api/v2/plugins/bookmark/page` exists -> **200**
  `"Tab already exists"`, `data` = array of those tab rows. Otherwise creates one (`name` "Bookmarks",
  `type` 0, `enabled` 1, `default` 0, `group_id` = default group's id, `category_id` = default
  category, `image` `fontawesome::book`, `order` max + 1) -> **200** `"Tab created"` with the new rows;
  failure **500**.

### GET /api/v2/plugins/bookmark/setup/category

* **Auth:** 1. If any bookmark category exists -> **200** `"Categories already exists"`, `data` = all
  categories. Otherwise creates `Unsorted` with `default` 1 -> **200** `"Category created"`.

### GET /api/v2/plugins/bookmark/tabs  (and GET /api/v2/plugins/bookmark/categories – identical)

* **Auth:** 1. **200**; `data` = `{"tabs": [bookmarks by order], "categories": [bookmark categories by order], "groups": [Organizr groups by group_id]}`.

### GET /api/v2/plugins/bookmark/tabs/{id}

* **Auth:** caller level <= bookmark `group_id` (**401** otherwise). Unknown -> **404** `"id not found"`.
  **200** with the row.

### POST /api/v2/plugins/bookmark/tabs

* **Auth:** 1 + FK. Defaults: `group_id` = default Organizr group's id, `category_id` = the default
  bookmark category, `enabled` 0, `order` max + 1.
* Required: `name` (**422** / **409** taken / **409** length), `url` (**422** `"Tab url was not supplied"`),
  `image` (**422**), `background_color` (**422** missing or `"Tab background color is invalid"`),
  `text_color` (**422** missing or `"Tab text color is invalid"`).
* **200** `"Tab added"`.

### PUT /api/v2/plugins/bookmark/tabs (reorder)

Body: array of `{id, order}`; same contract as tab reorder (message `"Tab Order updated"`).

### PUT /api/v2/plugins/bookmark/tabs/{id}

Partial update; name uniqueness/length; colours validated when present. Unknown -> **404**
`"No tab info found"`. **200** `"Tab info updated"`.

### DELETE /api/v2/plugins/bookmark/tabs/{id}

Unknown -> **404**; **204** `"Tab deleted"`.

### POST /api/v2/plugins/bookmark/categories

* **Auth:** 1 + FK. `category` required/unique/<= 50. Defaults `default` 0, `order` max + 1,
  `category_id` max + 1. **200** `"Category added"`.
* After every category create/update/delete: if no category is marked default, the one with the
  lowest `category_id` becomes default.

### PUT /api/v2/plugins/bookmark/categories (reorder) / PUT .../categories/{id} / DELETE .../categories/{id}

Same contracts as the Organizr category routes (messages `"Category Order updated"`,
`"Category info updated"`, `"Category deleted"` with 204; `default` truthy clears others). Deleting a
category leaves its bookmarks orphaned.

---

## SpeedTest plugin

### GET /api/v2/plugins/speedtest/settings

* **Auth:** 1. **200**; `data` = settings form definition:

```json
{"Options": [{"type": "select", "name": "SPEEDTEST-Auth-include",
              "label": "<label>", "value": "1",
              "options": [{"name": "Admin", "value": 0}, {"name": "Guest", "value": 999}]}]}
```

(`options` lists every group as `{name, value: group_id}`.) Saving is done via `PUT /api/v2/config`.

### Static test endpoints (not under /api/v2)

The in-browser test hits files served from `api/plugins/speedTest/misc/` (no authentication):

| Path | Method | Behaviour |
|---|---|---|
| `garbage.php?ckSize=N` | GET | Streams N (default 4, max 100) chunks of 1 MiB random bytes, `application/octet-stream`, no caching, no compression. |
| `empty.php` | GET/POST | Empty 200 with no-cache headers; used for ping and as upload sink (request body discarded). |
| `getIP.php[?isp&distance=km|mi]` | GET | `text/plain` client IP (`Client-IP`, then `X-Real-IP`, then first `X-Forwarded-For`, then peer). With `isp`, appends ISP/country (and rough distance) looked up from a public IP-info service. |
| `telemetry.php` | POST | Result telemetry; effectively unconfigured in Organizr (Later). |

See [../plugins.md](../plugins.md#speedtest) for the full client-side protocol HomePort must offer.
