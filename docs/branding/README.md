# HomePort branding

The mark is a house with an anchor inside: a home port. It shares SHIP's colors and construction (a filled gradient
shape, a slightly darker right half, a white symbol) so the two projects read as siblings. Every SHIP has a HomePort.

## Files

| File | What it is |
| --- | --- |
| `homeport-mark.svg` | The mark on its own (64x64 viewBox). Same file as `src/HomePort.Web/wwwroot/homeport-logo.svg`, which the app uses for its header and favicon. |
| `homeport-logo-light.svg` | Mark + wordmark + subtitle ("Homepage Portal"), for light backgrounds. |
| `homeport-logo-dark.svg` | Same lockup for dark backgrounds. |
| `homeport-mark-512.png`, `homeport-mark-128.png` | PNG renders of the mark (transparent background). |
| `social-preview.png` | 1280x640 image for GitHub's social preview (Settings > General > Social preview). |
| `social-preview.svg` | Source for the social preview. |

All text in the SVGs is converted to outlines, so they don't depend on installed fonts. The wordmark is set in
[Sora](https://fonts.google.com/specimen/Sora) Bold and the subtitle in [Inter](https://rsms.me/inter/) Medium (both
SIL Open Font License), the same as SHIP.

## Colors

| Use | Hex |
| --- | --- |
| Mark gradient start (top left) | `#2563eb` |
| Mark gradient end (bottom right) | `#0d9488` |
| House shading (right half) | `#0f172a` at 14% |
| Wordmark on light | `#0f172a` |
| Subtitle on light | `#475569` |
| Wordmark on dark | `#f8fafc` |
| Subtitle on dark | `#94a3b8` |
| Accent (social preview subtitle) | `#5eead4` |

## Usage

- Keep some clear space around the mark, roughly the width of the anchor's ring on every side.
- The mark works from 16 px up and on both light and dark backgrounds.
- Don't recolor, stretch or rotate it, and don't put the mark on a busy photo.
- HomePort is compatible with Organizr but isn't affiliated with it. Never use Organizr's logo or artwork alongside
  HomePort's.
- To re-render the PNGs, any SVG renderer works. For example with Docker:

  ```sh
  docker run --rm -v "$PWD:/w" -w /w alpine sh -c "apk add --no-cache rsvg-convert >/dev/null && \
    rsvg-convert -w 512 -h 512 homeport-mark.svg -o homeport-mark-512.png && \
    rsvg-convert -w 128 -h 128 homeport-mark.svg -o homeport-mark-128.png && \
    rsvg-convert -w 1280 -h 640 social-preview.svg -o social-preview.png"
  ```
