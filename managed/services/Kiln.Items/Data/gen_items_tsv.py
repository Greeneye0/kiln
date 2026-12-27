#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Generates items.tsv (the item catalog Kiln.Items embeds: ItemCatalog.ShippedName, ShippedDebugNames) from a game folder.

    python3 managed/services/Kiln.Items/Data/gen_items_tsv.py <client folder> \\
        --base managed/services/Kiln.Items/Data/items.tsv > items.tsv.new && mv items.tsv.new <that items.tsv>

<client folder>: an Enshrouded client's folder, read only (enshrouded.kfc, enshrouded.kfc_resources, its enshrouded_NNN.dat
content files for the English texts, and enshrouded.exe, read as data through tools/kfc). One row per keen::ItemInfo: the
item number, its debug name, its English name (markup removed, spaces collapsed; the debug name when the item has no text)
and its ItemCategory. --base: the rows of an earlier file whose item numbers this build no longer has are kept and marked
with a fifth column "older" (items of older game builds, which servers, clients or saves may still hold; live rows of this
build have four columns). Rows are sorted by item number.

The first catalog (0.2.0-dev.20) came from the Enshrouded Save Editor's data/items.json (MIT, see ITEMS-LICENSE.txt), made
from the same game data; rows of builds before 0.2.0-dev.32.7 that only it had stay through --base.
"""
import argparse
import re
import struct
import sys
from pathlib import Path

HEADER = ("# id\tdebug name\tdisplay name\tcategory\t[older]  (from the game's own item data and English texts, game data {build}; "
          "rows of older builds kept and marked older; first made from the Enshrouded Save Editor's data/items.json, MIT, see ITEMS-LICENSE.txt)")
NULL_GUID = "00000000-0000-0000-0000-000000000000"
TAG_RX = re.compile(r"<[^<>]*>")


def clean(text):
    return " ".join(TAG_RX.sub("", text or "").split())


def scalar(v):
    for _ in range(4):
        if isinstance(v, int) and not isinstance(v, bool):
            return v
        if isinstance(v, dict) and len(v) == 1:
            v = next(iter(v.values()))
            continue
        return None
    return None


def game_rows(game):
    sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "tools" / "kfc"))
    from kfc.archive import ContentHash, Kfc
    from kfc.blob import Decoder
    from kfc.refl import TypeDb
    from kfc.util import fnv1a32, guid_bytes
    game = Path(game)
    exe = game / "enshrouded.exe"
    if not exe.exists():
        raise SystemExit(f"gen_items_tsv: no enshrouded.exe in {game} (a client folder: the English texts are client data)")
    types, kfc = TypeDb.from_exe(exe), Kfc(game)
    dec = Decoder(types, max_array=1 << 24)
    coll_key = kfc.resources_of_type(fnv1a32(b"keen::LocaTagCollectionResource"))[0]
    coll = dec.decode("keen::LocaTagCollectionResource", kfc.read(coll_key))
    english = next((l for l in coll["languages"] if l["language"] == "En_Us"), None)
    if english is None:
        raise SystemExit("gen_items_tsv: the game data has no En_Us texts")
    h = english["data"]["hash"]
    blob = kfc.read_content(ContentHash(h["size"], h["hash0"], h["hash1"], h["hash2"]))
    base, count = struct.unpack_from("<iI", blob, 0)
    texts = {}
    for i in range(count):
        o = base + 24 * i
        rel, n = struct.unpack_from("<iI", blob, o + 4)
        texts[struct.unpack_from("<I", blob, o)[0]] = blob[o + 4 + rel:o + 4 + rel + n].decode("utf-8", "replace") if n else ""
    th = fnv1a32(b"keen::ItemInfo")
    rows = {}
    for key in kfc.resources_of_type(th):
        if key[2] != 0:
            continue
        v = dec.decode(th, kfc.read(key))
        item = scalar(v.get("itemId"))
        debug = v.get("debugName") or ""
        tag = v.get("name")
        name = clean(texts.get(fnv1a32(guid_bytes(tag)), "")) if isinstance(tag, str) and tag != NULL_GUID else ""
        rows[item] = (debug, name or debug, v.get("category") or "")
    build = kfc.summary().get("version", "").split("|")[0]
    return rows, build


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("game")
    ap.add_argument("--base", help="an earlier items.tsv: rows of items this build no longer has are kept")
    a = ap.parse_args()
    rows, build = game_rows(a.game)
    older = set()
    if a.base:
        for line in Path(a.base).read_text(encoding="utf-8").splitlines():
            if not line or line.startswith("#"):
                continue
            f = line.split("\t")
            if len(f) >= 4 and f[0].isdigit() and int(f[0]) not in rows:
                item = int(f[0])
                rows[item] = (f[1], f[2], f[3])
                older.add(item)
    out = sys.stdout
    out.write(HEADER.format(build=build) + "\n")
    for item in sorted(rows):
        debug, name, category = rows[item]
        suffix = "\tolder" if item in older else ""
        out.write(f"{item}\t{debug}\t{name}\t{category}{suffix}\n")
    print(f"gen_items_tsv: {len(rows)} items ({len(older)} kept from --base, marked older), game data {build}", file=sys.stderr)


if __name__ == "__main__":
    main()
