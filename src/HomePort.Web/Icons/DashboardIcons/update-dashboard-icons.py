"""Refreshes dashboard-icons.txt: the names of homarr-labs/dashboard-icons logos (Apache-2.0) the admin icon picker searches.

Run from anywhere: python src/HomePort.Web/Icons/DashboardIcons/update-dashboard-icons.py [commit]

Only names are bundled; the portal loads the SVGs themselves from the jsDelivr CDN (Tabs/TabIcons.cs). Names that
exist as SVG are listed, without their -light/-dark variants, one per line, after a header line naming the commit.
"""

import json
import sys
import urllib.request
from pathlib import Path

COMMIT = sys.argv[1] if len(sys.argv) > 1 else "a3b1928ca23eb004d33577c7473474aeb0d58bef"
URL = f"https://raw.githubusercontent.com/homarr-labs/dashboard-icons/{COMMIT}/tree.json"

with urllib.request.urlopen(URL, timeout=60) as response:
    tree = json.load(response)

names = sorted({
    name[:-4] for name in tree["svg"]
    if name.endswith(".svg") and not name[:-4].endswith(("-light", "-dark"))
})
out = Path(__file__).with_name("dashboard-icons.txt")
out.write_text(f"# homarr-labs/dashboard-icons {COMMIT}, svg names (Apache-2.0)\n" + "\n".join(names) + "\n", encoding="utf-8", newline="\n")
print(f"{len(names)} names written to {out}")
