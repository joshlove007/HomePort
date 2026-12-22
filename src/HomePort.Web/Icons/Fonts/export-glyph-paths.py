"""Writes the outlines of the bundled icon fonts as SVG paths, for the HomePort bar (Gate/Proxy/bar.js).

Run from anywhere after update-icon-fonts.py: python src/HomePort.Web/Icons/Fonts/export-glyph-paths.py (needs fonttools
and brotli). The bar runs on other sites' pages, where HomePort's icon fonts aren't loaded, so a tab with a font icon
gets that icon's outline instead. One gzip file per font in glyphs/ (embedded in HomePort.Web): a line per glyph,
"codepoint path" (hex), the path fitted and centred in a 0 0 48 48 box, y down, relative commands, whole units.
"""

import gzip
from pathlib import Path

from fontTools.pens.basePen import BasePen
from fontTools.pens.boundsPen import BoundsPen
from fontTools.ttLib import TTFont

ROOT = Path(__file__).resolve().parents[4]
FONTS = ROOT / "src/HomePort.Web/wwwroot/fonts/icons"
OUT = Path(__file__).resolve().parent / "glyphs"
BOX = 48

# File name in wwwroot/fonts/icons -> the IconFont name in Icons/IconFonts.cs.
FILES = {
    "fa-solid-900.woff2": "FontAwesomeSolid",
    "fa-regular-400.woff2": "FontAwesomeRegular",
    "fa-brands-400.woff2": "FontAwesomeBrands",
    "materialdesignicons-webfont.woff2": "MaterialDesign",
    "Simple-Line-Icons.woff2": "SimpleLine",
    "themify.woff": "Themify",
    "weathericons-regular-webfont.woff2": "Weather",
}


class RelativePen(BasePen):
    """SVG path data in relative commands, after a transform to the box; BasePen splits quadratic runs for us."""

    def __init__(self, glyph_set, transform):
        super().__init__(glyph_set)
        self.transform = transform
        self.parts = []
        self.x = self.y = 0
        self.start = (0, 0)

    def point(self, pt):
        return self.transform(pt)

    def rel(self, *points):
        out = []
        for px, py in points:
            out.append(f"{px - self.x} {py - self.y}")
        return " ".join(out)

    def _moveTo(self, pt):
        p = self.point(pt)
        self.parts.append(f"m{self.rel(p)}")
        self.x, self.y = p
        self.start = p

    def _lineTo(self, pt):
        p = self.point(pt)
        if p != (self.x, self.y):
            self.parts.append(f"l{self.rel(p)}")
            self.x, self.y = p

    def _curveToOne(self, pt1, pt2, pt3):
        a, b, c = self.point(pt1), self.point(pt2), self.point(pt3)
        self.parts.append(f"c{self.rel(a, b, c)}")
        self.x, self.y = c

    def _qCurveToOne(self, pt1, pt2):
        a, b = self.point(pt1), self.point(pt2)
        self.parts.append(f"q{self.rel(a, b)}")
        self.x, self.y = b

    def _closePath(self):
        self.parts.append("z")
        self.x, self.y = self.start

    def svg(self):
        return "".join(self.parts).replace(" -", "-")


def export(file_name, font_name):
    font = TTFont(FONTS / file_name)
    glyphs = font.getGlyphSet()
    lines = []
    for codepoint, name in sorted(font.getBestCmap().items()):
        bounds = BoundsPen(glyphs)
        glyphs[name].draw(bounds)
        if bounds.bounds is None:
            continue
        x0, y0, x1, y1 = bounds.bounds
        if x1 - x0 <= 0 or y1 - y0 <= 0:
            continue
        scale = BOX / max(x1 - x0, y1 - y0)
        dx = (BOX - (x1 - x0) * scale) / 2
        dy = (BOX - (y1 - y0) * scale) / 2

        def transform(pt, x0=x0, y1=y1, scale=scale, dx=dx, dy=dy):
            return round((pt[0] - x0) * scale + dx), round((y1 - pt[1]) * scale + dy)

        pen = RelativePen(glyphs, transform)
        glyphs[name].draw(pen)
        lines.append(f"{codepoint:x} {pen.svg()}")
    OUT.mkdir(exist_ok=True)
    data = ("\n".join(lines) + "\n").encode()
    (OUT / f"{font_name}.txt.gz").write_bytes(gzip.compress(data, 9, mtime=0))
    print(f"{font_name}: {len(lines)} glyphs, {len(data)} bytes, gzip {(OUT / f'{font_name}.txt.gz').stat().st_size}")


for file_name, font_name in FILES.items():
    export(file_name, font_name)
