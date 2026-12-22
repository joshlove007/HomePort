"""Refreshes the bundled icon fonts and the name lists HomePort reads them with.

Run from anywhere: python src/HomePort.Web/Icons/Fonts/update-icon-fonts.py (needs pyyaml).

Downloads pinned releases (checked against SHA-256), copies the unmodified font files to wwwroot/fonts/icons and
writes one name list per icon set to this folder (<set>.txt, embedded in HomePort.Web). Each list has one icon per
line, "name codepoint" (hex); Font Awesome adds the styles that have it (s solid, r regular, b brands, preferred
first). Lines starting with "@" are other names for an icon (older names, Font Awesome 4 names): they resolve, but
the admin search doesn't list them. Update THIRD-PARTY-NOTICES.md when a version changes.
"""

import hashlib
import io
import json
import re
import tarfile
import urllib.request
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[4]
LISTS = ROOT / "src/HomePort.Web/Icons/Fonts"
FONTS = ROOT / "src/HomePort.Web/wwwroot/fonts/icons"

NPM = {
    "fontawesome": ("https://registry.npmjs.org/@fortawesome/fontawesome-free/-/fontawesome-free-7.3.1.tgz",
                    "ca4e32843bd81711894385c2466fb19c55cfd32ef3c58830b2d1df7bd42e6571"),
    "mdi-font": ("https://registry.npmjs.org/@mdi/font/-/font-7.4.47.tgz",
                 "66131558352dc8df724feac30f3b7bf7ee7311a79e4f8436f3637c0993edb773"),
    "mdi-svg": ("https://registry.npmjs.org/@mdi/svg/-/svg-7.4.47.tgz",
                "de92e5dc9ce46c392ab5c53aa7190b19f82b40cb48872a083f788c7e13e91fef"),
    "simpleline": ("https://registry.npmjs.org/simple-line-icons/-/simple-line-icons-2.5.5.tgz",
                   "10f7e1dc1664ed2b3fda526c3a16b437b5fe9ffae89f3ada40c4d77ea345324a"),
}

THEMIFY = "https://raw.githubusercontent.com/lykmapipo/themify-icons/9600186b24a7242f0e1e0a186983e6253301bb5d/"
WEATHER = "https://raw.githubusercontent.com/erikflowers/weather-icons/bb80982bf1f43f2d57f9dd753e7413bf88beb9ed/"
FILES = {
    "themify.woff": (THEMIFY + "fonts/themify.woff", "0db5c5a1475eb7a3e5028983ea1e642d1b2c00faff6a250a37502b0f3832a4a7"),
    "themify.css": (THEMIFY + "css/themify-icons.css", "ec82a71992aa64b77ec2a84f76fec382a34505cda562bb2497a7dda603d3d024"),
    "weathericons.woff2": (WEATHER + "font/weathericons-regular-webfont.woff2",
                           "9327647771c09df82095dba3591c77cca41a9cedca948ae01e7fb70c690dcbd5"),
    "weathericons.css": (WEATHER + "css/weather-icons.css", "c701c2e292c956680294db0dc15c954ffabb6cd9c7c6fcb0347913b5f31991f6"),
}

STYLE_LETTERS = {"solid": "s", "regular": "r", "brands": "b"}


def download(url, sha256):
    with urllib.request.urlopen(url, timeout=60) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != sha256:
        raise SystemExit(f"SHA-256 mismatch for {url}")
    return data


def package(name):
    archive = tarfile.open(fileobj=io.BytesIO(download(*NPM[name])), mode="r:gz")
    return lambda path: archive.extractfile("package/" + path).read()


def css_glyphs(css, prefix):
    """Name -> codepoint from rules like `.icon-user:before { content: "\\e005"; }` (several selectors allowed)."""
    glyphs = {}
    for selectors, code in re.findall(r"((?:\.[\w-]+:before\s*,?\s*)+)\{\s*content:\s*[\"']\\([0-9a-fA-F]+)[\"']", css):
        for name in re.findall(r"\.([\w-]+):before", selectors):
            if name.startswith(prefix):
                glyphs.setdefault(name[len(prefix):].lower(), code.lower())
    return glyphs


def write(set_name, lines):
    (LISTS / f"{set_name}.txt").write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    others = sum(line.startswith("@") for line in lines)
    print(f"{set_name}: {len(lines) - others} icons, {others} other names")


def font_awesome():
    read = package("fontawesome")
    for file in ("fa-solid-900.woff2", "fa-regular-400.woff2", "fa-brands-400.woff2"):
        (FONTS / file).write_bytes(read("webfonts/" + file))

    icons = yaml.safe_load(read("metadata/icons.yml"))
    known = {}
    for name, icon in icons.items():
        styles = "".join(STYLE_LETTERS[s] for s in ("solid", "regular", "brands") if s in icon["styles"])
        known[str(name)] = (str(icon["unicode"]).lower(), styles)
    by_code = {code: styles for code, styles in known.values()}

    # Font Awesome 4 names (envelope-o, tachometer, ...): the v4 shim stylesheet gives each one's glyph and style.
    # They go in first, so a v4 name keeps its v4 glyph when a newer alias reuses the name for another icon
    # (v4 battery-2 is half full, the metadata alias battery-2 is a quarter).
    others = {}
    shims = {}
    for selectors, body in re.findall(r"([^{}]+)\{([^{}]*)\}", read("css/v4-shims.css").decode()):
        for name in re.findall(r"\.fa\.fa-([\w-]+)", selectors):
            shim = shims.setdefault(name, {})
            if code := re.search(r"--fa:\s*\"\\([0-9a-fA-F]+)\"", body):
                shim["code"] = code.group(1).lower()
            if "Brands" in body:
                shim["style"] = "b"
            elif "font-weight: 400" in body:
                shim["style"] = "r"
    for name, shim in shims.items():
        if name in known or shim.get("code") not in by_code:
            continue
        styles = by_code[shim["code"]]
        wanted = shim.get("style", "s")
        if wanted in styles:
            styles = wanted + styles.replace(wanted, "")
        others.setdefault(name, (shim["code"], styles))

    for name, icon in icons.items():
        for alias in icon.get("aliases", {}).get("names", []):
            others.setdefault(alias, known[str(name)])

    lines = [f"{name} {code} {styles}" for name, (code, styles) in sorted(known.items())]
    lines += [f"@{name} {code} {styles}" for name, (code, styles) in sorted(others.items()) if name not in known]
    write("fontawesome", lines)


def material_design():
    (FONTS / "materialdesignicons-webfont.woff2").write_bytes(package("mdi-font")("fonts/materialdesignicons-webfont.woff2"))
    meta = json.loads(package("mdi-svg")("meta.json"))
    names = {icon["name"] for icon in meta}
    lines = [f"{icon['name']} {icon['codepoint'].lower()}" for icon in sorted(meta, key=lambda i: i["name"])]
    others = {}
    for icon in meta:
        for alias in icon["aliases"]:
            if alias not in names:
                others.setdefault(alias, icon["codepoint"].lower())
    lines += [f"@{name} {code}" for name, code in sorted(others.items())]
    write("materialize", lines)


def css_set(set_name, font_file, font_bytes, css, prefix):
    (FONTS / font_file).write_bytes(font_bytes)
    write(set_name, [f"{name} {code}" for name, code in sorted(css_glyphs(css, prefix).items())])


def main():
    FONTS.mkdir(parents=True, exist_ok=True)
    font_awesome()
    material_design()
    read = package("simpleline")
    css_set("simpleline", "Simple-Line-Icons.woff2", read("fonts/Simple-Line-Icons.woff2"),
            read("css/simple-line-icons.css").decode(), "icon-")
    css_set("themify", "themify.woff", download(*FILES["themify.woff"]),
            download(*FILES["themify.css"]).decode(), "ti-")
    css_set("weathericon", "weathericons-regular-webfont.woff2", download(*FILES["weathericons.woff2"]),
            download(*FILES["weathericons.css"]).decode(), "wi-")


if __name__ == "__main__":
    main()
