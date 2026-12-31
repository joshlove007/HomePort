# Shared design tokens

**Version 1.1**, agreed 2026-12-21; 1.1 (2026-12-22) adds the notes from applying it in both apps (end of the file).

HomePort, SHIP and Rigging are separate apps that should look like siblings. This file is the one list of colours,
shapes and type they share:

- **HomePort** owns it, at `docs/branding/tokens.md`.
- **SHIP** keeps an identical copy at the same path.
- **Rigging** has no copy. It links to HomePort's.

No app depends on another's copy at build time.

To change a value: change it in HomePort's file and SHIP's copy in the same week, bump the version above, and say why
in the commit.

How to read the tables:

- **HomePort today** and **SHIP today** are what the code has now. HomePort's values live in
  `src/HomePort.Web/wwwroot/app.css` (the `--hp-*` variables) and `Components/Layout/HomePortTheme.cs` (the MudBlazor
  admin theme). SHIP's live in `src/Ship.Portal/Components/Layout/ShipTheme.cs` and `wwwroot/app.css`.
- **Agreed** is the target for both. Where it differs from today, that repo changes. A "same" means nothing to do.
- The rule for picking: keep HomePort's current look, unless SHIP's value is clearly better for contrast or
  accessibility. The reason is given for every pick.
- Contrast ratios use the WCAG 2.x formula. AA needs **4.5:1** for normal text and **3:1** for large text, focus rings,
  field outlines and other UI parts.

SHIP lets an admin pick an accent colour that replaces its primary colour. That stays. These tokens describe SHIP's
default look, with no accent set.

## Brand

| Token | Used for | HomePort today | SHIP today | Agreed | Why, contrast |
| --- | --- | --- | --- | --- | --- |
| `brand-blue` | The mark, gradient starts, filled main buttons | `#2563eb` | `#2563eb` | `#2563eb` | Same. White on it 5.17:1 |
| `brand-teal` | The mark's gradient end, decoration only | `#0d9488` | `#0d9488` | `#0d9488` | Same. Never for text: 3.74:1 on white |
| `brand-gradient` | The mark and decorative bars | `135deg, #2563eb → #0d9488` | `135deg, #2563eb → #0d9488` | `135deg, #2563eb → #0d9488` | Same |
| `action-gradient` | Filled main buttons (Sign in, Save), white label, light and dark mode | `135deg, #2563eb → #0f766e` | `#1d4ed8 → #0f766e` (light), `#60a5fa → #2dd4bf` with navy label (dark) | `135deg, #2563eb → #0f766e`, white label, both modes | Keep HomePort's. White stays at 5.17:1 or more along the whole gradient. One button look in both modes |

The logo files themselves are described in each repo's `docs/branding/README.md`.

## Light theme

| Token | Used for | HomePort today | SHIP today | Agreed | Why, contrast |
| --- | --- | --- | --- | --- | --- |
| `primary` | Links, text buttons, selected items, MudBlazor `Primary` | `#2563eb` for sign-in page links and as MudBlazor `Primary`; account and portal links, text buttons and selected text use `--hp-selected-text` `#1d4ed8` | `#1d4ed8` | **`#1d4ed8`** | SHIP's. 6.70:1 on white, 6.30:1 on the page. `#2563eb` passes on the page (4.86:1) but drops to 4.37:1 on a 12% primary tint, and MudBlazor puts primary text on such tints (selected nav items, hovered text buttons). `#2563eb` stays as `brand-blue` |
| `on-primary` | Text on a filled primary | white | white | `#ffffff` | Same. 6.70:1 |
| `secondary` | Teal accents, MudBlazor `Secondary` | `#0f766e` | `#0f766e` | `#0f766e` | Same. 5.14:1 on the page, white on it 5.47:1 |
| `tertiary` | Violet accents | `#7c3aed` | `#7c3aed` | `#7c3aed` | Same. 5.70:1 on white |
| `background` | The page | `#f6f8fb` | `#f6f8fb` | `#f6f8fb` | Same |
| `surface` | Cards, menus, dialogs | `#ffffff` | `#ffffff` | `#ffffff` | Same |
| `drawer` | Side navigation | `#ffffff` | `#ffffff` | `#ffffff` | Same |
| `text` | Body text | `#0f172a` | `#0f172a` | `#0f172a` | Same. 16.78:1 on the page, 17.85:1 on white |
| `text-muted` | Secondary text | `#475569` | `#475569` | `#475569` | Same. 7.12:1 on the page |
| `divider` | Hairlines, card borders | `#e2e8f0` | `#e2e8f0` | `#e2e8f0` | Same. Decorative, so no ratio needed |
| `input-border` | The outline of a text field | `#7b8794` on the sign-in page (`--hp-signin-field-border`); `#e2e8f0` on the account forms; MudBlazor's default in the admin | `#8391a7` | **`#7b8794`** | Keep HomePort's sign-in value. A field's outline needs 3:1 to be seen as a field (WCAG 1.4.11): 3.66:1 on white, 3.44:1 on the page. SHIP's `#8391a7` only just makes it on the page (3.00:1), and `#e2e8f0` is 1.16:1 |
| `focus` | Keyboard focus ring | `#2563eb` | primary (`#1d4ed8`) | **`#1d4ed8`** (= `primary`) | One rule, "the ring is the primary colour", which also works with SHIP's accent. 6.30:1 on the page |
| `selected-bg` | Selected tab or nav item | `rgba(37, 99, 235, .12)` | MudBlazor's default primary tint | `rgba(37, 99, 235, .12)` | Keep HomePort's. `primary` text on it is 5.66:1 |
| `hover` | Hover on menu items and icon buttons | `rgba(15, 23, 42, .06)` | MudBlazor's default | `rgba(15, 23, 42, .06)` | Keep HomePort's |

## Dark theme

| Token | Used for | HomePort today | SHIP today | Agreed | Why, contrast |
| --- | --- | --- | --- | --- | --- |
| `primary` | Links, text buttons, MudBlazor `Primary` | `#60a5fa` for sign-in page links and focus; account and portal links and text buttons use `--hp-selected-text` `#bfdbfe`; MudBlazor `Primary` `#3b82f6` with white text | `#60a5fa` | **`#60a5fa`** | SHIP's. 6.82:1 on the surface, 7.36:1 on the page. White on HomePort's `#3b82f6` is 3.68:1, which fails AA on filled admin buttons |
| `on-primary` | Text on a filled primary | white | `#0f172a` | **`#0f172a`** | SHIP's. 7.02:1 on `#60a5fa` (white would be 2.54:1) |
| `secondary` | Teal accents | `#2dd4bf` | `#2dd4bf` | `#2dd4bf` | Same. 9.32:1 on the surface |
| `tertiary` | Violet accents | `#a78bfa` | `#a78bfa` | `#a78bfa` | Same. 6.37:1 on the surface |
| `background` | The page | `#0b1220` | `#0b1220` | `#0b1220` | Same |
| `surface` | Cards, menus, dialogs | `#111a2e` | `#131d33` | **`#111a2e`** | Keep HomePort's. The two are almost the same. Muted text 6.76:1 (6.55:1 on SHIP's) |
| `drawer` | Side navigation | `#111a2e` | `#0f172a` | **`#111a2e`** | Same as the surface, like the light theme |
| `text` | Body text | `#e2e8f0` | `#e2e8f0` | `#e2e8f0` | Same. 14.07:1 on the surface |
| `text-muted` | Secondary text | `#94a3b8` | `#94a3b8` | `#94a3b8` | Same. 6.76:1 on the surface |
| `divider` | Hairlines, card borders | `#1e293b` | `#263249` | **`#1e293b`** | Keep HomePort's. Decorative, so no ratio needed; fields get `input-border` |
| `input-border` | The outline of a text field | `#64748b` on the sign-in page; `#1e293b` on the account forms; MudBlazor's default in the admin | `#64748b` | **`#64748b`** | HomePort's sign-in page and SHIP already agree. 3.64:1 on the surface, 3.93:1 on the page (WCAG 1.4.11) |
| `focus` | Keyboard focus ring | `#60a5fa` | primary (`#60a5fa`) | `#60a5fa` | Same. 7.36:1 on the page |
| `selected-bg` | Selected tab or nav item | `rgba(96, 165, 250, .18)` | MudBlazor's default primary tint | `rgba(96, 165, 250, .18)` | Keep HomePort's |
| `selected-text` | Text on `selected-bg`; text links and text buttons may use it too | `#bfdbfe` | primary | `#bfdbfe` | Keep HomePort's. 8.92:1 on the tint (`#60a5fa` would be 4.99:1), 12.20:1 on the surface. In light mode `selected-text` is `primary` (`#1d4ed8`) |
| `hover` | Hover on menu items and icon buttons | `rgba(226, 232, 240, .08)` | MudBlazor's default | `rgba(226, 232, 240, .08)` | Keep HomePort's |

## Status colours

Four meanings, in both apps: **success** (up, done), **warning** (needs a look, may fix itself), **danger** (failed,
blocking, destructive) and **info** (neutral notes).

Each status has:

- the **colour**, for status text, icons, dots, borders and fills. It reaches 4.5:1 on the page, the surface and its
  own tint;
- a **tint**, the background of panels, chips and banners;
- a **strong** shade, for small text on the tint where you want extra contrast (MudBlazor's `...Darken`);
- **on-fill**, the text colour on a filled status button or snackbar.

HomePort today: the CSS tokens (`--hp-ok`, `--hp-warn`, `--hp-error`, `--hp-info` and their `-bg`) already have the
agreed colours and tints. Its MudBlazor admin theme doesn't set status colours, so admin alerts, chips and snackbars
use MudBlazor's defaults (for example amber `#ff9800`, which is why HomePort sets a navy `WarningContrastText`). SHIP
today: the colours are in `ShipTheme.cs`, and its badges mix 14% of the colour into the background instead of a fixed
tint.

### Light

| Token | HomePort today | SHIP today | Agreed | Contrast |
| --- | --- | --- | --- | --- |
| `success` | `#15803d` | `#15803d` | `#15803d` | 4.71:1 on the page, 5.02:1 on white, 4.79:1 on its tint |
| `success-tint` | `#f0fdf4` | 14% mix | `#f0fdf4` | |
| `success-strong` | none | `#166534` | `#166534` | 6.81:1 on its tint |
| `warning` | `#b45309` | `#b45309` | `#b45309` | 4.72:1 on the page, 4.84:1 on its tint |
| `warning-tint` | `#fffbeb` | 14% mix | `#fffbeb` | |
| `warning-strong` | none | `#92400e` | `#92400e` | 6.84:1 on its tint |
| `danger` | `#b91c1c` | `#b91c1c` | `#b91c1c` | 6.08:1 on the page, 5.91:1 on its tint |
| `danger-tint` | `#fef2f2` | 14% mix | `#fef2f2` | |
| `danger-strong` | none | `#991b1b` | `#991b1b` | 7.60:1 on its tint |
| `info` | `#1d4ed8` | `#0369a1` | **`#1d4ed8`** | Keep HomePort's: both pass (6.70:1 against 5.93:1 on white). 6.16:1 on its tint |
| `info-tint` | `#eff6ff` | 14% mix | `#eff6ff` | |
| `info-strong` | none | `#075985` | **`#1e40af`** | The same hue as `info`. 8.01:1 on its tint |
| `on-fill` (all four) | `--hp-surface` (white) on CSS fills; MudBlazor's defaults in the admin, navy on its amber | white | `#ffffff` | 5.02:1 or more on all four colours |

### Dark

| Token | HomePort today | SHIP today | Agreed | Contrast |
| --- | --- | --- | --- | --- |
| `success` | `#4ade80` | `#4ade80` | `#4ade80` | 9.95:1 on the surface, 8.79:1 on its tint |
| `success-tint` | `#0f2a1f` | 14% mix | `#0f2a1f` | |
| `success-strong` | none | `#86efac` | `#86efac` | 10.91:1 on its tint |
| `warning` | `#fbbf24` | `#fbbf24` | `#fbbf24` | 10.39:1 on the surface, 9.14:1 on its tint |
| `warning-tint` | `#2e2410` | 14% mix | `#2e2410` | |
| `warning-strong` | none | `#fcd34d` | `#fcd34d` | 10.58:1 on its tint |
| `danger` | `#fca5a5` | `#f87171` | **`#fca5a5`** | Keep HomePort's: 9.14:1 on the surface against 6.27:1. 8.17:1 on its tint |
| `danger-tint` | `#3b1a20` | 14% mix | `#3b1a20` | |
| `danger-strong` | none | `#fca5a5` | **`#fecaca`** | One step lighter than `danger`. 10.72:1 on its tint |
| `info` | `#93c5fd` | `#38bdf8` | **`#93c5fd`** | Keep HomePort's: both pass (9.62:1 against 8.09:1 on the surface). 8.37:1 on its tint |
| `info-tint` | `#13254a` | 14% mix | `#13254a` | |
| `info-strong` | none | `#7dd3fc` | **`#bfdbfe`** | The same hue as `info`. 10.62:1 on its tint |
| `on-fill` (all four) | `--hp-surface` (`#111a2e`) on CSS fills; MudBlazor's defaults in the admin | `#0f172a` | `#0f172a` | 9.4:1 or more on all four colours |

A 14% mix of the colour into the surface (SHIP's badges) is fine for small badges: the strong shades stay above 5.8:1
on it in light mode and 9:1 in dark mode. Panels and banners use the fixed tints.

Red is for blocking errors and destructive actions only. Something that will probably fix itself is amber.

## The header bar: an intentional difference

The header is the one place the apps look different on purpose. HomePort is a **portal** you live in all day, so its
header is quiet and follows the page. SHIP is a **console** for your directory, so its header is a solid navy bar in
both modes.

| | HomePort (keeps) | SHIP (keeps) |
| --- | --- | --- |
| Light mode | `#ffffff` background, `#0f172a` text, 1px `#e2e8f0` line below | `#0f172a` background, `#f8fafc` text (17.06:1) |
| Dark mode | `#0b1220` background, `#e2e8f0` text, 1px `#1e293b` line below | `#0f172a` background, `#e2e8f0` text (14.48:1) |
| Focus ring on the header | `focus` (6.70:1 on white, 7.36:1 on `#0b1220`) | The header's text colour: `primary` `#1d4ed8` is only 2.66:1 on navy |
| Height | 64px | 64px |

Shared: the height (64px), the logo at 32px on the left, the account menu on the right.

## Shape

### Corner radius

| Token | Used for | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- | --- |
| `radius-xs` | Tiny badges, keyboard keys | 4px | 4px (and 2 to 3px in places) | 4px |
| `radius-sm` | Small chips and tags | 6px | 6px | 6px |
| `radius-md` | Inputs, buttons, menu items | 8px | 10px on most controls (sign-in fields and buttons, admin nav links, pickers), 8px on some | **8px**. Keep HomePort's |
| `radius-lg` | Cards, menus, popovers, dialogs; MudBlazor `DefaultBorderRadius` | 12px | 12px (14px on a few panels) | 12px |
| `radius-xl` | Large panels, the command palette | 16px (20px on the app launcher) | 16px (18px once) | 16px. The launcher may keep 20px |
| `radius-pill` | Pills, search boxes, status badges | 999px | 999px | 999px |
| `radius-round` | Avatars, round icon buttons | 50% | 50% | 50% |

### Focus ring

| | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- |
| Ring | 2px solid `--hp-focus`, offset 2px (text fields 0, the launcher filter 1px) | 2px solid primary, offset 2px (checkboxes 0, tabs -2px); sign-in fields 1px on `:focus`; a few controls 1px, the avatar button and photo canvas a 3px ring | **2px solid `focus`, offset 2px**. Text fields and checkboxes use 0, and inside something that clips (tabs) use -2px |
| Where | `:focus-visible` only | `:focus-visible`, except the sign-in fields (`:focus`) | `:focus-visible` only, on everything the keyboard reaches |

### Shadow

| Token | Used for | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- | --- |
| `shadow-overlay` (light) | Menus, popovers, the launcher, the command palette | `0 12px 32px rgba(15, 23, 42, .18), 0 2px 6px rgba(15, 23, 42, .08)` | Written per component, for example `0 16px 48px rgba(15, 23, 42, .35)` and `0 10px 30px -8px rgba(15, 23, 42, .45)` | HomePort's |
| `shadow-overlay` (dark) | The same | `0 12px 32px rgba(0, 0, 0, .55), 0 2px 6px rgba(0, 0, 0, .3)` | As above | HomePort's |

Cards keep the MudBlazor elevation each app uses today. That's not part of version 1.

## Type

### Fonts

| Token | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- |
| `font` (body and headings) | **Inter Variable**, self-hosted: one `InterVariable.woff2` for weights 100 to 900, `font-display: swap`, licence in `fonts/LICENSE-Inter.txt` | Segoe UI Variable Text and a system stack, no web font. Headings in Segoe UI Variable Display | **Inter Variable, self-hosted** (SIL Open Font License 1.1, ship the licence next to the file). Never from a CDN: no third-party requests, and the CSP stays `'self'` |
| Fallback stack | `"Inter", "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, Roboto, "Helvetica Neue", Arial, sans-serif` | The same, without Inter | HomePort's |
| `font-mono` | `ui-monospace, SFMono-Regular, Menlo, Consolas, monospace` and `ui-monospace, "Cascadia Mono", Consolas, monospace` | `ui-monospace, "Cascadia Code", Consolas, monospace` and `ui-monospace, SFMono-Regular, Consolas, monospace` | `ui-monospace, "Cascadia Mono", SFMono-Regular, Menlo, Consolas, monospace` (low priority) |
| Wordmark | Sora Bold, in the logo SVGs only, converted to outlines | The same | The same. Sora is never loaded as a font in either app. Subtitles and taglines in the SVGs are Inter Medium, also outlined |

### Sizes

With a 16px root size.

| Token | Used for | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- | --- |
| `text-page-title` | The page's `h1` | 1.5rem everywhere, but three weights: admin 600, -.01em (MudBlazor `h5`); account pages 650, -.01em, line height 1.25; sign-in page the browser's bold, -.02em, line height 1.25 | 1.75rem, 650, -.015em, line height 1.25 (`H4`) | **1.5rem, 650, -.01em, line height 1.25**. HomePort's size and its account pages' style, which matches SHIP's weight and line height |
| `text-section-title` | Section headings | 1.25rem, 600 (MudBlazor `h6` size) | 1.25rem, 600, -.01em (`H5`) | 1.25rem, 600 |
| `text-card-title` | Card headings | 1.125rem, 600 (account cards) | 1.0625rem, 600 (`H6`) | **1.125rem, 600** |
| `text-body` | Body text | 1rem, line height 1.5 | .9375rem, line height 1.55 (`Body1`) | **1rem, 1.5**. Keep HomePort's: the larger size reads better |
| `text-small` | Tables, helper text | .875rem | .875rem, line height 1.5 (`Body2`) | .875rem, 1.5 |
| `text-caption` | Captions, badges | .75rem | .75rem | .75rem |
| `text-button` | Button labels | .875rem, 600, no capitals | .875rem, 600, no capitals | Same |

## Theme modes

| | HomePort today | SHIP today | Agreed |
| --- | --- | --- | --- |
| Choice | **System / Light / Dark** in the account menu. No choice saved means System | A light/dark toggle. It follows the system until you use it, then there's no way back to "follow the system" | System / Light / Dark in both |
| Remembered in | Cookie `homeport_theme` | Cookies `ship-theme` and `ship-theme-system` | Each app keeps its own cookie. Clearing it means System |

## What each repo changes

**HomePort** (`app.css`, `signin.css`, `HomePortTheme.cs`):

1. Light `primary` `#2563eb` → `#1d4ed8`: the sign-in page's link and focus variables, MudBlazor `Primary`, and
   `--hp-focus`. `--hp-blue` stays `#2563eb` for the mark, gradients and filled buttons. The other links already use
   `#1d4ed8`.
2. Dark MudBlazor `Primary` `#3b82f6` → `#60a5fa`, with `PrimaryContrastText` `#0f172a`.
3. Set MudBlazor's status colours (`Success`, `Warning`, `Error`, `Info`, their `...Darken` and `...ContrastText`) to
   the agreed values in both palettes, and drop the light navy `WarningContrastText`.
4. Field outlines: the sign-in page's `#7b8794` light and `#64748b` dark also on the account forms and as MudBlazor
   `LinesInputs`.
5. Page titles: 1.5rem, 650, -.01em everywhere (admin `h5` 600 → 650; sign-in page bold, -.02em → 650, -.01em).
6. The monospace stack (low priority).

**SHIP** (`ShipTheme.cs`, `app.css`, the layout):

1. Self-host Inter Variable (OFL) like HomePort, and use it for body and headings instead of Segoe UI Variable.
2. Filled main buttons: `135deg, #2563eb → #0f766e` with a white label in both modes, when no accent is set.
3. Dark `surface` `#131d33` → `#111a2e`, dark `drawer` `#0f172a` → `#111a2e`, dark `divider` `#263249` → `#1e293b`.
4. `info` `#0369a1` / `#075985` → `#1d4ed8` / `#1e40af` (light) and `#38bdf8` / `#7dd3fc` → `#93c5fd` / `#bfdbfe`
   (dark). Dark `danger` `#f87171` / `#fca5a5` → `#fca5a5` / `#fecaca`. Fixed tints for panels and banners.
5. Corners: 10px → 8px on inputs, buttons and nav links; 14px → 12px; 18px → 16px.
6. Type sizes: page title 1.75rem → 1.5rem (and -.015em → -.01em), card title 1.0625rem → 1.125rem, body .9375rem →
   1rem with line height 1.5.
7. `shadow-overlay` for menus, popovers and the command palette.
8. System / Light / Dark instead of the dark toggle.
9. Light field outlines (`LinesInputs`) `#8391a7` → `#7b8794`.
10. Focus ring: sign-in fields offset 1px → 0 on `:focus-visible`; the other 1px and 3px rings → the agreed ring.

SHIP keeps: the navy header, its admin accent override, `primary` `#1d4ed8` / `#60a5fa`, the header's focus colour and
everything marked "Same".

## Version 1.1 notes

Learned while applying version 1 (SHIP #331, then HomePort). No value above changes.

- **Corners on MudBlazor controls.** MudBlazor gives buttons and outlined fields its `DefaultBorderRadius`, which is
  `radius-lg` (12px) for the cards and dialogs. Set 8px (`radius-md`) on `.mud-button` and the outlined field border
  in CSS, so they match the plain-HTML buttons and fields. HomePort does since 1.1; SHIP to follow.
- **Focus ring exceptions.** A control that is itself filled with the primary colour (a selected cell in SHIP's
  logon-hours grid) can't show a primary ring against it; there the ring may use the text colour instead, still 2px.
- **Font names in MudBlazor.** Write each name plain, without quotes of its own: MudBlazor quotes the names that have
  a space itself, and a name in two sets of quotes never matches a font.
- **Inter offline.** An app with an offline page caches `InterVariable.woff2` with it, so the page keeps the font
  when the network is gone.
- **Status colours in MudBlazor.** Set `Success`, `Warning`, `Error` and `Info` with their `...Darken` (the
  strong shade, used for alert text on a tint) and `...ContrastText` (`on-fill`) in both palettes; a filled
  destructive button is then MudBlazor's own `Color.Error` and always matches the surface it's drawn on.
- **HomePort's status.** HomePort applied its list above in 1.1: items 1 to 6 are done (the monospace stack is
  `--hp-font-mono`, field outlines `--hp-input-border`).
