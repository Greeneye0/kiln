#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Packs and uploads the game art of Kiln's public asset API (services/asset-api, https://assets.kiln.nexus).

Dev-only: it is never shipped, and the packs it makes are Keen Games' art and text, so they never go into a repository.
They live in the lane's out/ folder and in the kiln-gameart R2 bucket.

    python3 tools/gameart-cdn/gameart_cdn.py pack --art ~/.local/share/kiln/editor-assets \\
        --catalog ~/.local/share/kiln/catalog/client.json --out <dir> [--server-steam-build 26430253]
    python3 tools/gameart-cdn/gameart_cdn.py pack --kinds creatures --game <client folder> \\
        --portraits <kiln-portraits> --out <dir> [--skip <file>]
    python3 tools/gameart-cdn/gameart_cdn.py pack --kinds map-finder \\
        --map-data <Enshrouded-Interactive-Map/app/public> --build <data-build> --out <dir>
    python3 tools/gameart-cdn/gameart_cdn.py pack --kinds map-finder-icons \\
        --map-data <Enshrouded-Interactive-Map/app/public> --build <data-build> --out <dir> --jobs 2
    python3 tools/gameart-cdn/gameart_cdn.py pack --kinds map-art --map-art ~/.local/share/kiln/admin-assets --out <dir>
    python3 tools/gameart-cdn/gameart_cdn.py sheet <dir>/<build> --out sheet.html
    python3 tools/gameart-cdn/gameart_cdn.py upload <dir>/<build> [--check | --go]

`pack` reads a launcher's game-art folder (icons/<debug>_icon.webp, names/names.json, .source.json; read only) and
Kiln's catalog of the same build (sections.items: every registered item), and writes <out>/<build>/:

    bucket/blobs/<sha256>.<ext>               every file once, by its content
    bucket/v1/<kind>/<build>/manifest.json    ids -> files (deterministic: a second pack of the same art is the same)
    publish.json                              what builds.json gets per kind
    report.json                               counts, missing items, duplicates, sizes

Kinds: items (by the item's debug name, as item_search answers; 96 px and a 48 px variant), names (one JSON per
language: items by item number, knowledge, skills, and creatures by template name where names.json has them),
creatures (portraits by template name, as creature_catalog answers; 256 px and 128 and 64 px variants),
map-finder (admin map "Find & filter" data: find.json, chests.json, ore.json, pts.bin packed from
Enshrouded-Interactive-Map's app/public), map-finder-icons (the WebP icons referenced by find.json plus
engine.ts's chest pins), and map-art (the admin map's own art as the launcher extracts it from the game, path by path
in its map/ layout: gpu/base.bin, gpu/{d,f}/<x>_<y>.webp, tiles/<z>/<x>_<y>.webp, i/g-*.webp, game/markers.json,
game/lang/<code>.json; packed on its own from <data>/admin-assets, at the build its .source.json names).

`--kinds map-art` never packs a font: fonts/ is left out (Keen's licensed fonts; the admin pages use their own), and a
font under any name the kind serves stops the pack. Everything is checked before the first byte is written: no links,
each file its format by content (WebP, gzip, JSON), at most 8 MiB a file, 96 MiB and 4096 files in all, the relief
complete (base.bin and all 100 detail and 100 Shroud tiles), and the markers of the art's own build.

`--kinds creatures` draws every template of Kiln's creature survey (native/services/creatures/catalog_data.inc, the
rows creature_catalog serves) that has a render model, with the offline renderer (gpl/kiln-eml `kiln-portraits`, in
its "pack" style: the creature in the first frame of its idle animation) from the game folder given (read only), 32 at
a time into a scratch cache it removes, then makes lossless WebP at 256, 128 and 64 px. The build is the game's data
build (the first part of its .kfc version); with --art too, the art's build must be the same. Templates without a
model, ones the renderer could not draw and ones on the --skip list (one template name a line, # comments) are the
manifest's `missing`: the admin pages show their type glyph. `sheet` writes a contact sheet (HTML, every portrait with
its name) of a pack's creatures for the owner's look before an upload.

`upload` is a dry run unless --go: it lists what would be written. --check also asks the bucket (HEAD) what is there.
First, even in a dry run, it checks the pack itself: every blob is the sha256 its name says, every manifest is its
kind's and the pack's build and names only blobs the pack has (a damaged pack never reaches an immutable path). It
never overwrites a different file at an immutable path (blobs, manifests): a conflict stops it before it writes
anything. builds.json (the published builds, per kind) is merged and written last, which is what publishes a build.
Credentials (never printed): R2_ACCOUNT_ID plus R2_ACCESS_KEY_ID and R2_SECRET_ACCESS_KEY, or --token-file with
CF_R2_TOKEN_ID and CF_R2_TOKEN (an API token for the bucket: the access key is its id, the secret its value's SHA-256);
a token file other users can read is refused.

Tests: python3 -m unittest discover -s tools/gameart-cdn
"""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import hmac
import io
import json
import os
import re
import shutil
import struct
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path, PurePosixPath

TOOL = "tools/gameart-cdn 1"
HERE = Path(__file__).resolve().parent
# the Worker's rules (services/asset-api/src/kinds.ts): kept equal by test_rules_match_the_worker
GAME_ID = re.compile(r"^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,159}$")
LANG_ID = re.compile(r"^[a-z]{2}-[a-z]{2}$")
MAP_FINDER_ID = re.compile(r"^[a-z][a-z0-9-]{0,31}$")
DATA_BUILD = re.compile(r"^[0-9]{1,12}$")
# map-art: the launcher's map/ folder, path by path (services/asset-api/src/kinds.ts MAP_ART_PATH; test_map_art.py keeps
# them equal). Never fonts/ (Keen's licensed fonts), never the finder's data/ or i/{i,j,p,x}-* icons.
MAP_ART_PATH = re.compile(r"^(?:gpu\/base|gpu\/[df]\/[0-9]{1,2}_[0-9]{1,2}|tiles\/[0-9]\/[0-9]{1,3}_[0-9]{1,3}|i\/g-(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9_.-]{0,159}|game\/markers|game\/lang\/[a-z]{2,3}-[A-Za-z0-9]{2,4})$")
ITEM_SIZES = [96, 48]
CREATURE_SIZES = [256, 128, 64]
# the renderer's limit per run (gpl/kiln-eml portrait_export MAX_ITEMS); its cache holds 128 folders, so each batch's are
# removed once copied out
PORTRAIT_BATCH = 32
ZERO_GUID = "00000000-0000-0000-0000-000000000000"
CREATURE_KINDS = {1: "enemy", 2: "wildlife", 3: "animal", 4: "villager"}
CONTENT_TYPES = {"webp": "image/webp", "json": "application/json; charset=utf-8", "bin": "application/octet-stream"}
IMMUTABLE = re.compile(r"^(blobs/[0-9a-f]{64}\.[a-z]+|v1/[a-z][a-z0-9-]*/[0-9]{1,12}/manifest\.json)$")


def sha256_hex(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def canon_json(o) -> bytes:
    return (json.dumps(o, ensure_ascii=False, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")


# ------------------------------------------------------------------------------------------------------------ pack


class Pack:
    """A staging folder being filled: blobs by content, a manifest per kind."""

    def __init__(self, root: Path, build: str):
        self.root, self.build = root, build
        self.bucket = root / "bucket"
        self.blob_bytes: dict[str, int] = {}

    def blob(self, data: bytes, ext: str) -> str:
        h = sha256_hex(data)
        key = f"blobs/{h}.{ext}"
        if key not in self.blob_bytes:
            p = self.bucket / key
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
            self.blob_bytes[key] = len(data)
        return h

    def manifest(self, kind: str, doc: dict) -> bytes:
        data = canon_json(doc)
        p = self.bucket / "v1" / kind / self.build / "manifest.json"
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
        return data


def webp_variant(data: bytes, size: int) -> tuple[bytes, int, int]:
    """A smaller copy of a WebP picture (lossless, deterministic for one Pillow and libwebp)."""
    from PIL import Image

    im = Image.open(io.BytesIO(data))
    im.load()
    w, h = im.size
    scale = size / max(w, h)
    nw, nh = max(1, round(w * scale)), max(1, round(h * scale))
    small = im.convert("RGBA").resize((nw, nh), Image.Resampling.LANCZOS)
    out = io.BytesIO()
    small.save(out, "WEBP", lossless=True, quality=100, method=6, exact=False)
    return out.getvalue(), nw, nh


def webp_size(data: bytes) -> tuple[int, int] | None:
    """A WebP's width and height from its header (VP8, VP8L or VP8X), without decoding it."""
    if len(data) < 30 or data[:4] != b"RIFF" or data[8:12] != b"WEBP":
        return None
    c = data[12:16]
    if c == b"VP8X":
        return 1 + int.from_bytes(data[24:27], "little"), 1 + int.from_bytes(data[27:30], "little")
    if c == b"VP8L":
        b = int.from_bytes(data[21:25], "little")
        return (b & 0x3FFF) + 1, ((b >> 14) & 0x3FFF) + 1
    if c == b"VP8 ":
        return int.from_bytes(data[26:28], "little") & 0x3FFF, int.from_bytes(data[28:30], "little") & 0x3FFF
    return None


def read_json(p: Path):
    with open(p, encoding="utf-8") as f:
        return json.load(f)


def game_of(source: dict, server_steam: str | None) -> dict:
    g = source.get("game") or {}
    steam = {k: v for k, v in (("client", g.get("steamBuild")), ("server", server_steam)) if v}
    return {"kfcVersion": g.get("kfcVersion"), "steamBuilds": steam}


def pack_items(pack: Pack, art: Path, catalog: dict | None, generated: str, game: dict, variants: bool) -> dict:
    icons_dir = art / "icons"
    files = sorted(p for p in icons_dir.iterdir() if p.is_file() and p.name.endswith("_icon.webp"))
    by_id: dict[str, Path] = {}
    skipped = []
    for p in files:
        debug = p.name[: -len("_icon.webp")]
        (by_id.__setitem__(debug, p) if GAME_ID.match(debug) else skipped.append(p.name))
    listed = [i["name"] for i in (catalog or {}).get("sections", {}).get("items", []) if isinstance(i, dict) and i.get("name")]
    listed_set = set(listed)
    missing = sorted(n for n in listed_set if n not in by_id)
    unlisted = sorted(n for n in by_id if catalog is not None and n not in listed_set)
    entries, shared, sizes = {}, {}, {}
    full_bytes = small_bytes = 0
    for debug, p in sorted(by_id.items()):
        data = p.read_bytes()
        h = pack.blob(data, "webp")
        shared.setdefault(h, []).append(debug)
        w, hh = webp_size(data) or (None, None)
        sizes[(w, hh)] = sizes.get((w, hh), 0) + 1
        e = {"file": f"{debug}.webp", "sha256": h, "size": len(data), "type": "image/webp"}
        if w:
            e["w"], e["h"] = w, hh
        full_bytes += len(data)
        if variants:
            vs = {}
            for s in ITEM_SIZES[1:]:
                if w and max(w, hh) <= s:
                    # never made larger: a small icon is its own variant (the same file)
                    vs[str(s)] = {"file": f"{debug}@{s}.webp", "sha256": h, "size": len(data), "type": "image/webp", "w": w, "h": hh}
                    continue
                small, sw, sh = webp_variant(data, s)
                vh = pack.blob(small, "webp")
                vs[str(s)] = {"file": f"{debug}@{s}.webp", "sha256": vh, "size": len(small), "type": "image/webp", "w": sw, "h": sh}
                small_bytes += len(small)
            if vs:
                e["variants"] = vs
        entries[debug] = e
    pack.manifest("items", {
        "format": 1, "kind": "items", "build": pack.build, "generated": generated, "tool": TOOL, "game": game,
        "sizes": ITEM_SIZES if variants else ITEM_SIZES[:1], "count": len(entries), "entries": entries, "missing": missing,
    })
    dupes = {h: ids for h, ids in shared.items() if len(ids) > 1}
    return {
        "icons": len(entries), "catalogItems": len(listed_set), "missing": missing, "unlistedIcons": len(unlisted),
        "unlistedExamples": unlisted[:12], "skippedNames": skipped, "uniqueFull": len(shared),
        "duplicateGroups": len(dupes), "duplicateIds": sum(len(v) for v in dupes.values()),
        "duplicateExamples": sorted(dupes.values(), key=lambda v: -len(v))[:5],
        "bytesFull": full_bytes, "bytesVariants": small_bytes,
        "dimensions": {f"{w}x{h}": n for (w, h), n in sorted(sizes.items(), key=lambda x: -x[1])},
    }


def pack_names(pack: Pack, names: dict, generated: str, game: dict) -> dict:
    langs = names.get("languages") or {}
    entries, counts = {}, {}
    for lang in sorted(langs):
        if not LANG_ID.match(lang):
            continue
        sections = {k: {str(i): str(t) for i, t in v.items()} for k, v in sorted(langs[lang].items()) if isinstance(v, dict)}
        data = canon_json({"format": 1, "kind": "names", "build": pack.build, "language": lang, "names": sections})
        h = pack.blob(data, "json")
        entries[lang] = {"file": f"{lang}.json", "sha256": h, "size": len(data), "type": CONTENT_TYPES["json"]}
        counts[lang] = {k: len(v) for k, v in sections.items()}
    pack.manifest("names", {
        "format": 1, "kind": "names", "build": pack.build, "generated": generated, "tool": TOOL, "game": game,
        "count": len(entries), "entries": entries, "missing": [],
    })
    return {"languages": len(entries), "sections": counts.get("en-us") or next(iter(counts.values()), {}),
            "bytes": sum(e["size"] for e in entries.values())}


# ---------------------------------------------------------------------------------------------------------- map-finder


# The chests' pins the admin map asks for where the game art has no g-icon_chest-* (launcher/src/admin/map/finder.ts
# chestIconUrls).
MAP_FINDER_EXTRA_ICONS = ("et/pins/chest-gold.png", "et/pins/chest-silver.png", "et/pins/chest-wood.png")


def map_finder_icon(src: str | None) -> str | None:
    """An Interactive Map icon path ('et/pins/foo.png') -> the admin map's served name ('p-foo.webp')."""
    if not src:
        return None
    p = PurePosixPath(src)
    prefix = {"et/pins": "p", "et/items": "i", "items": "j", "icons": "g"}.get(str(p.parent), "x")
    return f"{prefix}-{p.stem}.webp"


def map_finder_icon_max_size(src_rel: str) -> int:
    """Max dimension in px matching emberwatch/extensions/_map_build.py (64 px for pins/icons, 48 px for items/other)."""
    return 64 if src_rel.startswith("et/pins/") or src_rel.startswith("icons/") else 48


def collect_map_finder_icons(src: Path) -> dict[str, str]:
    """Every icon stem referenced by find.json (spawns, gather, ore, chests, drops) plus engine.ts's chest pins,
    mapped to its relative source path under Enshrouded-Interactive-Map's app/public."""
    idx = read_json(src / "find" / "index.json")
    drops = read_json(src / "drops.json")
    raw_paths: list[str] = list(MAP_FINDER_EXTRA_ICONS)
    for section in ("spawns", "gather", "ore", "chests"):
        for _, e in sorted((idx.get(section) or {}).items()):
            if e.get("img"):
                raw_paths.append(str(e["img"]))
    for _, dd in sorted((drops.get("items") or {}).items()):
        if dd.get("img"):
            raw_paths.append(str(dd["img"]))
    by_stem: dict[str, str] = {}
    for rel in raw_paths:
        p = PurePosixPath(rel)
        if p.is_absolute() or "\\" in rel or ".." in p.parts:
            raise ValueError(f"unsafe icon path: {rel}")
        served = map_finder_icon(rel)
        assert served and served.endswith(".webp"), rel
        stem = served[: -len(".webp")]
        if not GAME_ID.match(stem):
            raise ValueError(f"icon stem {stem!r} (from {rel}) is not a valid API id")
        if stem in by_stem and by_stem[stem] != rel:
            raise ValueError(f"icon stem collision for {stem!r}: {by_stem[stem]} vs {rel}")
        by_stem[stem] = rel
    return dict(sorted(by_stem.items()))


def convert_map_finder_icon(path: Path, max_size: int) -> tuple[bytes, int, int]:
    """Converts one map-finder icon to RGBA WebP (quality 88, method 6, downscaled only when larger than max_size)."""
    from PIL import Image

    with Image.open(path) as raw:
        im = raw.convert("RGBA")
    if max(im.size) > max_size:
        im.thumbnail((max_size, max_size), Image.Resampling.LANCZOS)
    buf = io.BytesIO()
    im.save(buf, "WEBP", quality=88, method=6)
    return buf.getvalue(), im.size[0], im.size[1]


def pack_map_finder_icons(pack: Pack, src: Path, generated: str, game: dict, jobs: int = 2) -> dict:
    """Packs the WebP icons referenced by map-finder's find.json and engine.ts's chest pins."""
    from concurrent.futures import ThreadPoolExecutor

    by_stem = collect_map_finder_icons(src)
    missing_files = [rel for rel in by_stem.values() if not (src / rel).is_file()]
    if missing_files:
        raise FileNotFoundError(f"missing {len(missing_files)} map-finder icon source file(s), e.g. {missing_files[0]}")
    items = list(by_stem.items())
    workers = max(1, min(jobs, 2))
    encode = lambda pair: convert_map_finder_icon(src / pair[1], map_finder_icon_max_size(pair[1]))
    if workers == 1:
        encoded = [encode(pair) for pair in items]
    else:
        with ThreadPoolExecutor(max_workers=workers) as pool:
            encoded = list(pool.map(encode, items))
    entries, shared, dims, prefixes = {}, {}, {}, {}
    total_bytes = 0
    for (stem, _), (data, w, hh) in zip(items, encoded):
        h = pack.blob(data, "webp")
        shared.setdefault(h, []).append(stem)
        dims[(w, hh)] = dims.get((w, hh), 0) + 1
        pref = stem.split("-", 1)[0]
        prefixes[pref] = prefixes.get(pref, 0) + 1
        entries[stem] = {"file": f"{stem}.webp", "sha256": h, "size": len(data), "type": CONTENT_TYPES["webp"], "w": w, "h": hh}
        total_bytes += len(data)
    pack.manifest("map-finder-icons", {
        "format": 1, "kind": "map-finder-icons", "build": pack.build, "generated": generated, "tool": TOOL, "game": game,
        "count": len(entries), "entries": entries, "missing": [],
    })
    dupes = {h: ids for h, ids in shared.items() if len(ids) > 1}
    return {
        "icons": len(entries), "unique": len(shared),
        "duplicateGroups": len(dupes), "duplicateIds": sum(len(v) for v in dupes.values()),
        "bytes": total_bytes, "byPrefix": dict(sorted(prefixes.items())),
        "dimensions": {f"{w}x{h}": n for (w, h), n in sorted(dims.items(), key=lambda x: -x[1])},
    }


def pack_map_finder(pack: Pack, src: Path, generated: str, game: dict) -> dict:
    """Packs Enshrouded-Interactive-Map's app/public finder files into the four admin-map files
    (find.json, chests.json, ore.json, pts.bin) expected by launcher/src/admin/map/engine.ts."""
    en_map = read_json(src / "lang" / "en.json")
    idx = read_json(src / "find" / "index.json")
    drops = read_json(src / "drops.json")

    def en(s):
        if not s:
            return s
        return en_map.get(s) or en_map.get(s.strip()) or s

    def read_section_pts(section: str, slug: str):
        if "/" in slug or "\\" in slug or slug in ("", ".", ".."):
            raise ValueError(f"unsafe finder slug: {section}/{slug}")
        return read_json(src / "find" / section / f"{slug}.json")

    out: dict[str, dict] = {"spawns": {}, "gather": {}, "ore": {}, "chests": {}, "drops": {}}
    q: list[int] = []  # little-endian Uint16 pairs (x*6, z*6) for spawns + gather
    for section in ("spawns", "gather"):
        for slug, e in sorted((idx.get(section) or {}).items()):
            pts = read_section_pts(section, slug)
            o = len(q) // 2
            for p in pts:
                q.append(min(65535, max(0, round(p[0] * 6))))
                q.append(min(65535, max(0, round(p[1] * 6))))
            ent: dict = {"n": e.get("en") or en(e["n"]), "c": len(pts), "img": map_finder_icon(e.get("img")), "o": [o, len(pts)]}
            if section == "spawns":
                ent["boss"] = bool(e.get("boss"))
            else:
                ent["g"] = en(e.get("g") or "Other")
            out[section][slug] = ent
    pts_bytes = struct.pack(f"<{len(q)}H", *q)

    ore: dict[str, list] = {}
    for slug, e in sorted((idx.get("ore") or {}).items()):
        pts = read_section_pts("ore", slug)
        ore[slug] = [[round(p[0], 1), round(p[1], 1), p[2], 1 if p[3] > 0 else 0, p[4]] for p in pts]
        out["ore"][slug] = {
            "n": e.get("en") or en(e["n"]), "c": len(pts), "img": map_finder_icon(e.get("img")),
            "color": e.get("color"), "order": e.get("order", 99), "more": bool(e.get("more")),
        }

    # chests: one deduplicated table of chests; each item stores delta-coded indices into that table
    table: list = []
    key: dict[tuple[float, float], int] = {}
    chest_items: dict[str, list[int]] = {}
    chest_types = {"gold": 1, "silver": 2, "wood": 3}
    for slug, e in sorted((idx.get("chests") or {}).items()):
        ids: set[int] = set()
        for p in read_section_pts("chests", slug):
            k = (round(p[0], 1), round(p[1], 1))
            if k not in key:
                key[k] = len(table)
                table.append([k[0], k[1], round(p[3], 1) if p[3] is not None else None, chest_types.get(p[2], 0), p[6] or 0])
            ids.add(key[k])
        s = sorted(ids)
        chest_items[slug] = [s[0]] + [b - a for a, b in zip(s, s[1:])] if s else []
        out["chests"][slug] = {
            "n": e.get("en") or en(e["n"]), "c": len(s), "img": map_finder_icon(e.get("img")),
            "g": en(e.get("g") or "Other"),
        }

    for name, dd in sorted((drops.get("items") or {}).items()):
        name_en = en(name.strip())
        if name_en in out["drops"]:
            raise ValueError(f"two dropped items are both named {name_en!r} in English")
        out["drops"][name_en] = {"by": dd["by"], "img": map_finder_icon(dd.get("img"))}

    packed = [
        ("chests", "json", canon_json({"chests": table, "items": chest_items})),
        ("find", "json", canon_json(out)),
        ("ore", "json", canon_json(ore)),
        ("pts", "bin", pts_bytes),
    ]
    entries = {}
    for id_, ext, data in packed:
        assert MAP_FINDER_ID.match(id_), id_
        h = pack.blob(data, ext)
        entries[id_] = {"file": f"{id_}.{ext}", "sha256": h, "size": len(data), "type": CONTENT_TYPES[ext]}
    pack.manifest("map-finder", {
        "format": 1, "kind": "map-finder", "build": pack.build, "generated": generated, "tool": TOOL, "game": game,
        "count": len(entries), "entries": entries, "missing": [],
    })
    return {
        "files": {e["file"]: {"sha256": e["sha256"], "size": e["size"]} for e in entries.values()},
        "counts": {
            "spawns": len(out["spawns"]), "gather": len(out["gather"]), "ore": len(out["ore"]),
            "chests": len(out["chests"]), "chestLocations": len(table), "drops": len(out["drops"]),
            "points": len(q) // 2,
        },
        "bytes": sum(e["size"] for e in entries.values()),
    }


# ------------------------------------------------------------------------------------------------------------- map-art

# What a map-art pack may hold, read before anything is written (a bucket mistake must not reach an immutable path, and
# the packer's own memory stays small: one file is read at a time).
MAP_ART_MAX_FILE = 8 << 20  # gpu/base.bin is 2 MB, the largest
MAP_ART_MAX_TOTAL = 96 << 20  # a whole build is 33 MB
MAP_ART_MAX_FILES = 4096  # a whole build is 423 files
MAP_ART_EXT = {"webp", "bin", "json"}
# Keen's licensed fonts are never hosted, by name or by content (a font under another name is refused outright)
FONT_EXT = {"otf", "ttf", "ttc", "otc", "woff", "woff2", "eot", "fon", "fnt", "pfb", "pfm", "afm", "dfont"}
FONT_MAGIC = (b"OTTO", b"\x00\x01\x00\x00", b"true", b"typ1", b"ttcf", b"wOFF", b"wOF2")
# the relief needs every one of these (gamemap.ts loads them all; one missing and the page has no relief)
MAP_ART_GRID = 10


def map_art_format(id_: str) -> str:
    """The one format of a map-art id: gpu/base is the gzip of the base heights, game/ is JSON, every other path a WebP."""
    return "bin" if id_ == "gpu/base" else "json" if id_.startswith("game/") else "webp"


def is_font(rel: str, head: bytes) -> bool:
    """A font file: by its extension or its first bytes (an OpenType/TrueType/WOFF/collection/Type 1 header)."""
    ext = rel.rsplit(".", 1)[-1].lower() if "." in rel.rsplit("/", 1)[-1] else ""
    return ext in FONT_EXT or head[:4] in FONT_MAGIC or head.startswith(b"%!PS-AdobeFont") or head.startswith(b"%!FontType1")


class MapArtRefused(ValueError):
    """The map art is not one to pack (a font where art should be, a link, a file too large...): nothing was written."""


def map_art_files(src: Path) -> tuple[dict[str, tuple[Path, str, int]], dict[str, list[str]]]:
    """The files of a launcher's map art folder (`<admin-assets>/map`) that the map-art kind serves, as
    {id: (file, ext, size)}, and what was left out by reason. Raises MapArtRefused for what must never be packed:
    a symbolic link, a font under a name the kind serves, a file over MAP_ART_MAX_FILE, too many files or bytes, a
    file whose content is not its format, or a relief that is not complete."""
    if src.is_symlink():
        raise MapArtRefused(f"{src.name}: a link (the packer reads only the art's own files)")
    if not src.is_dir():
        raise MapArtRefused(f"{src} is not a folder")
    picked: dict[str, tuple[Path, str, int]] = {}
    left: dict[str, list[str]] = {}
    total = 0
    seen = 0
    for dirpath, dirnames, filenames in os.walk(src, followlinks=False):
        here = Path(dirpath)
        for d in list(dirnames):
            if (here / d).is_symlink():
                raise MapArtRefused(f"{(here / d).relative_to(src).as_posix()}: a link (the packer reads only the art's own files)")
        dirnames.sort()
        for name in sorted(filenames):
            f = here / name
            rel = f.relative_to(src).as_posix()
            seen += 1
            if seen > MAP_ART_MAX_FILES:
                raise MapArtRefused(f"more than {MAP_ART_MAX_FILES} files under {src}: not a map art folder")
            if f.is_symlink() or not f.is_file():
                raise MapArtRefused(f"{rel}: a link or not a plain file (the packer reads only the art's own files)")
            with open(f, "rb") as fh:
                head = fh.read(16)
            size = f.stat().st_size
            stem, _, ext = rel.rpartition(".")
            if is_font(rel, head):
                if rel.startswith("fonts/") or rel.rsplit(".", 1)[-1].lower() in FONT_EXT:
                    left.setdefault("fonts (never hosted: the pages use their own)", []).append(rel)
                    continue
                raise MapArtRefused(f"{rel}: a font under an art file's name (fonts are never hosted)")
            if rel.startswith("fonts/"):
                left.setdefault("fonts (never hosted: the pages use their own)", []).append(rel)
                continue
            if not stem or ext not in MAP_ART_EXT or not MAP_ART_PATH.match(stem) or map_art_format(stem) != ext:
                why = ("the finder's data and icons (the map-finder kinds)" if rel.startswith("data/") or re.match(r"^i/[ijpx]-", rel)
                       else "not a path of the map art")
                left.setdefault(why, []).append(rel)
                continue
            if size > MAP_ART_MAX_FILE:
                raise MapArtRefused(f"{rel}: {size} bytes, over the {MAP_ART_MAX_FILE} a map art file may be")
            want = {"webp": "webp", "bin": "gzip", "json": "json"}[ext]
            if (want == "webp" and not (head[:4] == b"RIFF" and head[8:12] == b"WEBP")) or (want == "gzip" and head[:2] != b"\x1f\x8b") \
                    or (want == "json" and head.lstrip()[:1] not in (b"{", b"[")):
                raise MapArtRefused(f"{rel}: not a {want} file")
            total += size
            if total > MAP_ART_MAX_TOTAL:
                raise MapArtRefused(f"over {MAP_ART_MAX_TOTAL} bytes of map art: not one build's")
            picked[stem] = (f, ext, size)
    need = ["gpu/base", "game/markers"] + [f"gpu/{k}/{x}_{y}" for k in "df" for x in range(MAP_ART_GRID) for y in range(MAP_ART_GRID)]
    lacking = [n for n in need if n not in picked]
    if lacking:
        raise MapArtRefused(f"the map art is not complete: {len(lacking)} missing, e.g. {', '.join(lacking[:4])} (extract it again)")
    return dict(sorted(picked.items())), {k: sorted(v) for k, v in sorted(left.items())}


def pack_map_art(pack: Pack, src: Path, generated: str, game: dict) -> dict:
    """The launcher's map art (`<admin-assets>/map`, read only) as the map-art kind: every path the kind serves, by
    content, one file read at a time. The markers must be this build's (game/markers.json `build`)."""
    files, left = map_art_files(src)
    entries: dict[str, dict] = {}
    groups: dict[str, dict[str, int]] = {}
    for id_, (f, ext, size) in files.items():
        # never more than the size checked (a file that grew since is refused, not read whole)
        with open(f, "rb") as fh:
            data = fh.read(size + 1)
        if len(data) != size:
            raise MapArtRefused(f"{id_}.{ext} changed while it was packed")
        if ext == "json":
            try:
                doc = json.loads(data.decode("utf-8"))
            except (UnicodeDecodeError, ValueError) as e:
                raise MapArtRefused(f"{id_}.json is not JSON: {e}") from None
            if not isinstance(doc, dict) or not isinstance(doc.get("points"), list):
                raise MapArtRefused(f"{id_}.json is not the map's markers or their texts")
            if id_ == "game/markers" and str(doc.get("build") or "") != pack.build:
                raise MapArtRefused(f"game/markers.json is of build {doc.get('build')!r}, the art of {pack.build}: extract it again")
        dims = webp_size(data) if ext == "webp" else None
        if ext == "webp" and dims is None:
            raise MapArtRefused(f"{id_}.webp is not a WebP picture")
        e = {"file": f"{id_}.{ext}", "sha256": pack.blob(data, ext), "size": size, "type": CONTENT_TYPES[ext]}
        if dims:
            e["w"], e["h"] = dims
        entries[id_] = e
        g = ("relief" if id_ == "gpu/base" else "detail" if id_.startswith("gpu/d/") else "fog" if id_.startswith("gpu/f/")
             else f"tiles z{id_.split('/')[1]}" if id_.startswith("tiles/") else "icons" if id_.startswith("i/")
             else "markers" if id_ == "game/markers" else "languages")
        n = groups.setdefault(g, {"files": 0, "bytes": 0})
        n["files"] += 1
        n["bytes"] += size
    pack.manifest("map-art", {
        "format": 1, "kind": "map-art", "build": pack.build, "generated": generated, "tool": TOOL, "game": game,
        "count": len(entries), "entries": entries, "missing": [],
    })
    return {"files": len(entries), "bytes": sum(e["size"] for e in entries.values()), "groups": dict(sorted(groups.items())),
            "left": {k: {"count": len(v), "examples": v[:6]} for k, v in left.items()}}


# ------------------------------------------------------------------------------------------------------------ creatures


def read_creature_catalog(path: Path) -> list[dict]:
    """The rows of Kiln's creature survey (catalog_data.inc): { guid, template name, display name, kind, flags, faction,
    level, level max, enemy class, arsenal, loot labels, loot min, loot max, xp mod, scale, model, animation graph }."""
    token = re.compile(r'"((?:[^"\\]|\\.)*)"|([-+0-9.a-fA-Fx]+)f?')
    rows = []
    for n, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        line = line.strip()
        if not line.startswith("{"):
            continue
        fields = [q if q or not b else b for q, b in token.findall(line.strip("{},"))]
        if len(fields) != 17:
            raise ValueError(f"{path}:{n}: {len(fields)} fields, not 17")
        rows.append({"guid": fields[0], "name": fields[1], "display": fields[2], "kind": CREATURE_KINDS.get(int(fields[3], 0), fields[3]),
                     "model": fields[15], "graph": fields[16]})
    return rows


def kfc_version(game: Path, name: str = "enshrouded") -> str:
    """The version string in a .kfc's header ('1287369|^/game38/branches/release_1.0|2026-11-04T11:17:54.051725Z')."""
    import struct

    with open(game / f"{name}.kfc", "rb") as f:
        head = f.read(24)
        if len(head) < 24 or struct.unpack_from("<I", head)[0] != 0x3443464B:  # KFC4
            raise ValueError(f"{game / name}.kfc is not a KFC4 archive")
        offset, count = struct.unpack_from("<II", head, 16)  # the version's location, relative to itself
        if count > 256:
            raise ValueError(f"{game / name}.kfc: a version of {count} bytes")
        f.seek(16 + offset)
        return f.read(count).decode("utf-8")


def steam_build(game: Path) -> str | None:
    """The installed Steam build of the game folder (steamapps/appmanifest_1203620.acf's buildid), if it says."""
    acf = game.parent.parent / "appmanifest_1203620.acf"
    m = re.search(r'"buildid"\s+"(\d+)"', acf.read_text(encoding="utf-8", errors="replace")) if acf.is_file() else None
    return m.group(1) if m else None


def portrait_webps(png: bytes) -> list[tuple[bytes, int, int]]:
    """A portrait PNG as lossless WebP at CREATURE_SIZES (scaled in premultiplied alpha: no dark fringes)."""
    from PIL import Image

    im = Image.open(io.BytesIO(png))
    im.load()
    rgba = im.convert("RGBA")
    out = []
    for size in CREATURE_SIZES:
        pic = rgba if rgba.size == (size, size) else rgba.convert("RGBa").resize((size, size), Image.Resampling.LANCZOS).convert("RGBA")
        buf = io.BytesIO()
        pic.save(buf, "WEBP", lossless=True, quality=100, method=6, exact=False)
        out.append((buf.getvalue(), size, size))
    return out


def portrait_flaw(png: bytes) -> str | None:
    """Why a drawn portrait is not one to publish: nothing visible (posed edge-on or scaled away), or no colour at all
    (an effect creature's untextured stand-in, drawn in the renderer's plain grey)."""
    from PIL import Image

    im = Image.open(io.BytesIO(png)).convert("RGBA")
    seen = [(r, g, b) for r, g, b, a in im.getdata() if a >= 128]
    if len(seen) < 16:
        return "nothing visible in its idle pose"
    if all(max(c) - min(c) < 3 for c in seen):
        return "drawn without a texture (an effect's stand-in model)"
    return None


def render_portraits(renderer: list[str], game: Path, cache: Path, items: list[dict]) -> dict:
    """One run of the renderer: its reply (code, message, items)."""
    import subprocess

    req = cache.parent / "request.json"
    req.write_text(json.dumps({"game_dir": str(game), "file_name": "enshrouded", "cache_dir": str(cache), "items": items}), encoding="utf-8")
    r = subprocess.run([*renderer, str(req)], capture_output=True, text=True, timeout=900)
    try:
        reply = json.loads(r.stdout)
    except ValueError:
        raise RuntimeError(f"the renderer answered no JSON (exit {r.returncode}): {(r.stderr or r.stdout)[-400:]}") from None
    if reply.get("code") not in (0, 4):  # 4: some items failed (each says why)
        raise RuntimeError(f"the renderer refused the run (code {reply.get('code')}): {reply.get('message')}")
    return reply


def pack_creatures(pack: Pack, renderer: list[str], game: Path, rows: list[dict], skip: set[str], generated: str, game_info: dict,
                   jobs: int = 4, log=print) -> dict:
    import tempfile
    from concurrent.futures import ThreadPoolExecutor

    missing: dict[str, str] = {}
    todo: list[dict] = []
    seen: set[str] = set()
    for row in rows:
        name = row["name"]
        if name in seen:
            continue
        seen.add(name)
        if not GAME_ID.match(name):
            missing[name] = "a name the API does not serve"
        elif name in skip:
            missing[name] = "on the skip list"
        elif row["model"] in ("", ZERO_GUID):
            missing[name] = "no render model (built from character presets at run time)" if row["kind"] == "villager" else "no render model"
        else:
            todo.append(row)
    entries, info = {}, {}
    full_bytes = small_bytes = 0
    scratch = Path(tempfile.mkdtemp(prefix="kiln-portraits-"))
    try:
        cache = scratch / "cache"
        cache.mkdir()
        for start in range(0, len(todo), PORTRAIT_BATCH):
            batch = todo[start:start + PORTRAIT_BATCH]
            keys = {f"c{start + i:04d}": row for i, row in enumerate(batch)}
            items = [{"key": k, "template": row["guid"], "frames": 1, "size": CREATURE_SIZES[0], "style": "pack"} for k, row in keys.items()]
            reply = render_portraits(renderer, game, cache, items)
            drawn = []
            for it in reply.get("items", []):
                row = keys.get(it.get("key") or "")
                if row is None:
                    continue
                if it.get("status") in ("drawn", "current") and (cache / it["key"] / "00.png").is_file():
                    png = (cache / it["key"] / "00.png").read_bytes()
                    flaw = portrait_flaw(png)
                    if flaw:
                        missing[row["name"]] = flaw
                    else:
                        drawn.append((row, png, it))
                else:
                    missing[row["name"]] = f"not drawn: {it.get('error') or it.get('status')}"
            for row in keys.values():
                if row["name"] not in missing and not any(d[0] is row for d in drawn):  # an item the reply left out
                    missing[row["name"]] = "not drawn: the renderer did not answer for it"
            with ThreadPoolExecutor(max_workers=max(1, jobs)) as pool:
                webps = list(pool.map(lambda d: portrait_webps(d[1]), drawn))
            for (row, _, it), sizes in zip(drawn, webps):
                name = row["name"]
                (full, w, h), *variants = sizes
                e = {"file": f"{name}.webp", "sha256": pack.blob(full, "webp"), "size": len(full), "type": "image/webp", "w": w, "h": h}
                vs = {}
                for (data, vw, vh), size in zip(variants, CREATURE_SIZES[1:]):
                    vs[str(size)] = {"file": f"{name}@{size}.webp", "sha256": pack.blob(data, "webp"), "size": len(data), "type": "image/webp", "w": vw, "h": vh}
                    small_bytes += len(data)
                e["variants"] = vs
                full_bytes += len(full)
                entries[name] = e
                info[name] = {"display": row["display"], "kind": row["kind"], "template": row["guid"], "model": it.get("name"),
                              "pose": it.get("pose"), "notes": it.get("notes") or []}
            for k in keys:
                shutil.rmtree(cache / k, ignore_errors=True)
            log(f"  creatures: {min(start + PORTRAIT_BATCH, len(todo))}/{len(todo)} rendered")
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
    for row in rows:
        if row["name"] in missing:
            info.setdefault(row["name"], {"display": row["display"], "kind": row["kind"], "template": row["guid"], "missing": missing[row["name"]]})
    pack.manifest("creatures", {
        "format": 1, "kind": "creatures", "build": pack.build, "generated": generated, "tool": TOOL, "game": game_info,
        "sizes": CREATURE_SIZES, "count": len(entries), "entries": dict(sorted(entries.items())), "missing": sorted(missing),
    })
    reasons: dict[str, int] = {}
    for why in missing.values():
        reasons[why.split(":")[0]] = reasons.get(why.split(":")[0], 0) + 1
    return {
        "templates": len(seen), "portraits": len(entries), "missing": dict(sorted(missing.items())), "missingReasons": reasons,
        # drawn as stored: no idle animation read (a static model, no graph, an animation for another skeleton)
        "unposed": sorted(n for n in entries if not info[n].get("pose")),
        "bytesFull": full_bytes, "bytesVariants": small_bytes, "creatures": dict(sorted(info.items())),
    }


def read_skip(path: str | None) -> set[str]:
    if not path:
        return set()
    lines = Path(path).expanduser().read_text(encoding="utf-8").splitlines()
    return {ln.split("#", 1)[0].strip() for ln in lines} - {""}


MAP_KINDS = {"map-finder", "map-finder-icons"}


def cmd_pack_map_art(a) -> int:
    """`pack --kinds map-art --map-art <admin-assets>`: the launcher's map art of one game build (its .source.json says
    which), on its own: no other kind and nothing of the game's folder."""
    others = [n for n, v in (("--art", a.art), ("--game", a.game), ("--catalog", a.catalog), ("--portraits", a.portraits),
                             ("--map-data", a.map_data), ("--build", a.build), ("--names", a.names)) if v]
    if others:
        print(f"map-art is packed from the launcher's map art alone (its build is the art's own): leave out {', '.join(others)}", file=sys.stderr)
        return 2
    if not a.map_art:
        print("map-art is packed from the launcher's map art: give --map-art <data>/admin-assets", file=sys.stderr)
        return 2
    art = Path(a.map_art).expanduser()
    try:
        source = read_json(art / ".source.json")
    except (OSError, ValueError):
        print(f"{art}/.source.json is missing or not JSON: give the launcher's admin-assets folder (it says which game build the art is)", file=sys.stderr)
        return 2
    g = source.get("game") or {}
    build = str(g.get("build") or "")
    if source.get("kind") != "admin" or source.get("source") != "game" or not DATA_BUILD.match(build):
        print(f"{art} is not map art extracted from the game (kind admin, source game, a data build): a copy does not say "
              "which game build it is of", file=sys.stderr)
        return 2
    root = Path(a.out).expanduser() / build
    if root.exists() and any(root.iterdir()):
        print(f"{root} is not empty: remove it first (a pack is made in one go)", file=sys.stderr)
        return 2
    generated = source.get("extracted") or ""
    if not re.match(r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", generated):
        print(f"{art}/.source.json has no extraction time (extracted): extract the art again", file=sys.stderr)
        return 2
    game_info = game_of(source, a.server_steam_build)
    # everything is read and checked before the first byte is written: a refused folder leaves no pack behind
    try:
        map_art_files(art / "map")
    except MapArtRefused as e:
        print(f"map-art: refused: {e}", file=sys.stderr)
        return 2
    pack = Pack(root, build)
    try:
        r = pack_map_art(pack, art / "map", generated, game_info)
    except MapArtRefused as e:
        shutil.rmtree(root, ignore_errors=True)
        print(f"map-art: refused: {e}", file=sys.stderr)
        return 2
    report = {"format": 1, "build": build, "generated": generated, "game": game_info, "kinds": {"map-art": r},
              "blobs": len(pack.blob_bytes)}
    report["bytes"] = sum(pack.blob_bytes.values()) + (pack.bucket / "v1" / "map-art" / build / "manifest.json").stat().st_size
    doc = read_json(pack.bucket / "v1" / "map-art" / build / "manifest.json")
    publish = {"format": 1, "build": build, "kinds": {"map-art": {"build": build, "generated": generated, "count": doc["count"],
                                                                  "game": game_info, "bytes": r["bytes"]}}}
    (root / "publish.json").write_bytes(canon_json(publish))
    (root / "report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    parts = ", ".join(f"{k} {v['files']} ({v['bytes'] / 1048576:.2f} MiB)" for k, v in r["groups"].items())
    print(f"map-art: {r['files']} files, {r['bytes'] / 1048576:.1f} MiB: {parts}")
    for why, v in r["left"].items():
        print(f"  left out: {v['count']} {why}, e.g. {', '.join(v['examples'][:3])}")
    print(f"pack {root}: {report['blobs']} blobs, {report['bytes'] / 1048576:.1f} MiB")
    return 0


def cmd_pack(a) -> int:
    kinds = set(a.kinds.split(","))
    unknown = kinds - {"items", "names", "creatures", "map-finder", "map-finder-icons", "map-art"}
    if unknown:
        print(f"unknown kinds: {', '.join(sorted(unknown))}", file=sys.stderr)
        return 2
    if "map-art" in kinds:
        if kinds != {"map-art"}:
            print("map-art is packed on its own: pack the other kinds apart", file=sys.stderr)
            return 2
        return cmd_pack_map_art(a)
    if a.map_art:
        print("--map-art is for --kinds map-art only", file=sys.stderr)
        return 2
    art = Path(a.art).expanduser() if a.art else None
    if art is None and kinds & {"items", "names"}:
        print("items and names are packed from a game-art folder: give --art", file=sys.stderr)
        return 2
    map_data = Path(a.map_data).expanduser() if a.map_data else None
    # the finder's kinds are the Interactive Map's data, not this game's: packed on their own, under the build --build
    # names, with their own source and time (never the art's or the game's)
    if kinds & MAP_KINDS and kinds - MAP_KINDS:
        print("map-finder kinds are packed on their own: pack the game's kinds apart", file=sys.stderr)
        return 2
    if a.build and not kinds <= MAP_KINDS:
        print("--build is for the map-finder kinds only: the game's kinds take the data build from the art or the game", file=sys.stderr)
        return 2
    if kinds & MAP_KINDS:
        # nothing of the game's: its art or folder would give the pack the game's build, time and game info
        game_args = [n for n, v in (("--art", a.art), ("--game", a.game), ("--catalog", a.catalog), ("--portraits", a.portraits)) if v]
        if game_args:
            print(f"map-finder kinds are the Interactive Map's data, not the game's: leave out {', '.join(game_args)}", file=sys.stderr)
            return 2
        if not a.build:
            print("map-finder kinds need --build: the Interactive Map data's build (e.g. --build 1287369)", file=sys.stderr)
            return 2
    if kinds & MAP_KINDS:
        req = ("find/index.json", "drops.json", "lang/en.json") if "map-finder" in kinds else ("find/index.json", "drops.json")
        if map_data is None or not all((map_data / r).is_file() for r in req):
            print(f"map-finder kinds are packed from Enshrouded-Interactive-Map's app/public: give --map-data with {', '.join(req)}", file=sys.stderr)
            return 2
    source = read_json(art / ".source.json") if art else {}
    game_path = a.game or (source.get("game") or {}).get("path")
    game_dir = Path(game_path).expanduser() if game_path else None
    kfc = None
    if "creatures" in kinds:
        if not a.portraits or game_dir is None or not (game_dir / "enshrouded.kfc").is_file():
            print("creatures are drawn from the game: give --portraits <kiln-portraits> and --game <client folder> (or --art from it)", file=sys.stderr)
            return 2
        kfc = kfc_version(game_dir)
    art_build = str((source.get("game") or {}).get("build") or "") if art else None
    kfc_build = (kfc or "").split("|")[0] if kfc is not None else None
    explicit_build = str(a.build) if a.build else None
    if art is not None and kfc is not None and kfc_build != art_build:
        print(f"the game is data build {kfc_build}, the art {art_build}: extract the art again or pack the kinds apart", file=sys.stderr)
        return 2
    build = art_build or kfc_build or explicit_build or ""
    if explicit_build is not None and (art_build or kfc_build) and explicit_build != (art_build or kfc_build):
        print(f"--build {explicit_build} does not match data build {art_build or kfc_build}", file=sys.stderr)
        return 2
    if not DATA_BUILD.match(build):
        if art is not None:
            where = f"{art}/.source.json names"
        elif kfc is not None:
            where = f"{game_dir}/enshrouded.kfc's version names"
        else:
            where = "--build names"
        print(f"{where} no data build: give a numeric data build (e.g. --build 1287369) or pack from extracted art/game", file=sys.stderr)
        return 2
    catalog = read_json(Path(a.catalog).expanduser()) if a.catalog else None
    if catalog is not None:
        cb = str(((catalog.get("game") or {}).get("kfcVersion") or "").split("|")[0])
        if cb != build:
            print(f"the catalog is of build {cb or '?'}, the art of {build}: use the catalog of the same game build", file=sys.stderr)
            return 2
    root = Path(a.out).expanduser() / build
    if root.exists() and any(root.iterdir()):
        print(f"{root} is not empty: remove it first (a pack is made in one go)", file=sys.stderr)
        return 2
    pack = Pack(root, build)
    if source:
        generated = source.get("extracted") or dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        game_info = game_of(source, a.server_steam_build)
    elif kfc is not None:
        # a re-pack of the same game is the same bytes: the data's own time, not the clock's
        stamp = kfc.split("|")[-1]
        m = re.match(r"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)", stamp)
        generated = f"{m.group(1)}Z" if m else dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        game_info = game_of({"game": {"kfcVersion": kfc, "steamBuild": steam_build(game_dir)}}, a.server_steam_build)
    else:
        # a re-pack of the same map-data is the same bytes: SOURCE_DATE_EPOCH where it is set (the data's commit time:
        # the same in every checkout), else index.json's own mtime, never the clock's
        epoch = os.environ.get("SOURCE_DATE_EPOCH", "").strip()
        if epoch and not epoch.isdigit():
            print(f"SOURCE_DATE_EPOCH is not a whole number of seconds: {epoch!r}", file=sys.stderr)
            return 2
        stamp = int(epoch) if epoch else (map_data / "find" / "index.json").stat().st_mtime
        generated = dt.datetime.fromtimestamp(stamp, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        game_info = {"source": "Enshrouded-Interactive-Map"}
    report = {"format": 1, "build": build, "generated": generated, "game": game_info, "kinds": {}}
    if "items" in kinds:
        report["kinds"]["items"] = pack_items(pack, art, catalog, generated, game_info, variants=not a.no_variants)
    names_file = art / "names" / "names.json" if art else None
    if "names" in kinds and (a.names or names_file.is_file()):
        report["kinds"]["names"] = pack_names(pack, read_json(Path(a.names).expanduser() if a.names else names_file), generated, game_info)
    if "creatures" in kinds:
        rows = read_creature_catalog(Path(a.creatures).expanduser())
        renderer = a.portraits if isinstance(a.portraits, list) else [str(Path(a.portraits).expanduser())]
        report["kinds"]["creatures"] = pack_creatures(pack, renderer, game_dir, rows, read_skip(a.skip), generated, game_info, jobs=a.jobs,
                                                      log=lambda m: print(m, file=sys.stderr))
    if "map-finder" in kinds:
        report["kinds"]["map-finder"] = pack_map_finder(pack, map_data, generated, game_info)
    if "map-finder-icons" in kinds:
        try:
            report["kinds"]["map-finder-icons"] = pack_map_finder_icons(pack, map_data, generated, game_info, jobs=min(a.jobs, 2))
        except (FileNotFoundError, ValueError) as e:
            print(f"map-finder-icons: {e}", file=sys.stderr)
            return 2
    report["blobs"] = len(pack.blob_bytes)
    report["bytes"] = sum(pack.blob_bytes.values()) + sum(p.stat().st_size for p in (pack.bucket / "v1").rglob("manifest.json"))
    publish = {"format": 1, "build": build, "kinds": {}}
    for kind, r in report["kinds"].items():
        m = pack.bucket / "v1" / kind / build / "manifest.json"
        doc = read_json(m)
        publish["kinds"][kind] = {"build": build, "generated": generated, "count": doc["count"], "game": game_info,
                                  "bytes": sum(e["size"] + sum(v["size"] for v in e.get("variants", {}).values()) for e in doc["entries"].values())}
    (root / "publish.json").write_bytes(canon_json(publish))
    (root / "report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    it = report["kinds"].get("items")
    if it:
        print(f"items: {it['icons']} icons ({it['catalogItems']} catalog items, {len(it['missing'])} missing, "
              f"{it['unlistedIcons']} icons without a catalog item), {it['uniqueFull']} unique, {it['duplicateIds']} ids share "
              f"{it['duplicateGroups']} pictures; {it['bytesFull'] / 1048576:.1f} MiB + {it['bytesVariants'] / 1048576:.1f} MiB variants")
    nm = report["kinds"].get("names")
    if nm:
        print(f"names: {nm['languages']} languages, {nm['sections']}, {nm['bytes'] / 1048576:.1f} MiB")
    cr = report["kinds"].get("creatures")
    if cr:
        why = ", ".join(f"{n} {k}" for k, n in sorted(cr["missingReasons"].items()))
        print(f"creatures: {cr['portraits']} portraits of {cr['templates']} templates ({len(cr['missing'])} missing: {why or 'none'}), "
              f"{len(cr['unposed'])} not posed; {cr['bytesFull'] / 1048576:.1f} MiB + {cr['bytesVariants'] / 1048576:.1f} MiB variants")
    mf = report["kinds"].get("map-finder")
    if mf:
        c = mf["counts"]
        print(f"map-finder: {len(mf['files'])} files ({c['spawns']} spawns, {c['gather']} gather, {c['ore']} ore, "
              f"{c['chests']} chest items across {c['chestLocations']} chests, {c['drops']} drops, {c['points']} pts), "
              f"{mf['bytes'] / 1048576:.2f} MiB")
    mfi = report["kinds"].get("map-finder-icons")
    if mfi:
        print(f"map-finder-icons: {mfi['icons']} icons ({mfi['unique']} unique, {mfi['duplicateIds']} ids share "
              f"{mfi['duplicateGroups']} pictures, prefixes {mfi['byPrefix']}), {mfi['bytes'] / 1048576:.2f} MiB")
    print(f"pack {root}: {report['blobs']} blobs, {report['bytes'] / 1048576:.1f} MiB")
    return 0


def cmd_sheet(a) -> int:
    """A contact sheet of a pack's creatures: every portrait at 128 px with the picker's 64 px beside it, its template name,
    game name, kind and pose; then the templates without one and why. Pictures are linked from the pack, not copied."""
    import html
    import os

    root = Path(a.pack).expanduser()
    report = read_json(root / "report.json")
    build = report["build"]
    m = root / "bucket" / "v1" / "creatures" / build / "manifest.json"
    if not m.is_file():
        print(f"{root} has no creatures manifest", file=sys.stderr)
        return 2
    doc = read_json(m)
    info = report["kinds"]["creatures"]["creatures"]
    missing = report["kinds"]["creatures"]["missing"]
    out = Path(a.out).expanduser()
    out.parent.mkdir(parents=True, exist_ok=True)

    def src(f: dict) -> str:
        blob = root / "bucket" / "blobs" / f"{f['sha256']}.webp"
        return html.escape(Path(os.path.relpath(blob, out.parent)).as_posix(), quote=True)

    order = {"enemy": 0, "wildlife": 1, "animal": 2, "villager": 3}
    names = sorted(doc["entries"], key=lambda n: (order.get(info.get(n, {}).get("kind"), 9), n.lower()))
    cards = []
    for n in names:
        e, i = doc["entries"][n], info.get(n, {})
        notes = "; ".join(i.get("notes") or [])
        pose = (i.get("pose") or "").split(" ", 1)[-1].strip("()") or "not posed"
        flag = "" if i.get("pose") else " bind"
        cards.append(
            f'<figure class="c{flag}" data-k="{html.escape((n + " " + (i.get("display") or "") + " " + (i.get("kind") or "")).lower(), quote=True)}">'
            f'<div class="p"><img src="{src(e["variants"]["128"])}" width="128" height="128" loading="lazy" alt="">'
            f'<img class="s" src="{src(e["variants"]["64"])}" width="64" height="64" loading="lazy" alt=""></div>'
            f'<figcaption><b>{html.escape(n)}</b><span>{html.escape(i.get("display") or "")}</span>'
            f'<i>{html.escape(i.get("kind") or "")} · {html.escape(pose)}</i>'
            + (f'<small>{html.escape(notes)}</small>' if notes else "") + "</figcaption></figure>")
    gone = "".join(f"<li><b>{html.escape(n)}</b> {html.escape((info.get(n) or {}).get('kind') or '')}: {html.escape(why)}</li>"
                   for n, why in sorted(missing.items(), key=lambda x: (x[1], x[0].lower())))
    page = f"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>Creature portraits, data build {build}</title>
<meta name="viewport" content="width=device-width, initial-scale=1">
<style>
body {{ background: #15171c; color: #d8dbe2; font: 13px/1.35 system-ui, sans-serif; margin: 24px; }}
h1 {{ font-size: 20px; margin: 0 0 4px; }} p {{ margin: 4px 0 12px; color: #9aa0ab; }}
input {{ background: #22252d; color: #eee; border: 1px solid #3a3f4a; border-radius: 6px; padding: 6px 10px; width: 320px; }}
label {{ margin-left: 16px; color: #9aa0ab; }}
.g {{ display: grid; grid-template-columns: repeat(auto-fill, minmax(212px, 1fr)); gap: 10px; margin-top: 14px; }}
.c {{ margin: 0; background: #1d2027; border: 1px solid #2a2e37; border-radius: 8px; padding: 8px; }}
.c.bind {{ border-color: #8a5a2a; }}
.p {{ display: flex; align-items: flex-end; gap: 6px; background: repeating-conic-gradient(#262a33 0 25%, #20232b 0 50%) 0 0 / 16px 16px; border-radius: 6px; padding: 4px; }}
.s {{ border: 1px solid #3a3f4a; border-radius: 4px; background: #2c3039; }}
figcaption {{ display: flex; flex-direction: column; margin-top: 6px; word-break: break-all; }}
figcaption span {{ color: #c9b98a; }} figcaption i {{ color: #8a909b; font-style: normal; }} small {{ color: #b9895a; }}
ul {{ columns: 2; color: #9aa0ab; }} .hide {{ display: none; }}
</style></head><body>
<h1>Creature portraits, data build {build}</h1>
<p>{doc['count']} portraits of {report['kinds']['creatures']['templates']} templates; {len(missing)} without one (they keep the type glyph).
Each shows the 128 px picture and the 64 px the creature pickers use. An orange frame: not posed, drawn as stored (no idle animation read).
Made by tools/gameart-cdn {html.escape(doc.get('tool') or '')} from the game's files; nothing is uploaded until the owner OKs it.</p>
<input id="q" placeholder="filter: name, game name or kind" autofocus><label><input type="checkbox" id="b"> not posed only</label>
<div class="g" id="g">{''.join(cards)}</div>
<h2>Without a portrait ({len(missing)})</h2><ul>{gone}</ul>
<script>
const q = document.getElementById('q'), b = document.getElementById('b');
function f() {{ const t = q.value.toLowerCase().trim();
  for (const c of document.querySelectorAll('.c')) c.classList.toggle('hide', !!(t && !c.dataset.k.includes(t)) || (b.checked && !c.classList.contains('bind'))); }}
q.addEventListener('input', f); b.addEventListener('change', f);
</script></body></html>
"""
    out.write_text(page, encoding="utf-8")
    print(f"sheet {out}: {doc['count']} portraits, {len(missing)} without one")
    return 0


# ------------------------------------------------------------------------------------------------------------ R2 (S3)


def _q(s: str, safe: str = "-_.~") -> str:
    return urllib.parse.quote(s, safe=safe)


def sigv4_headers(method: str, url: str, headers: dict[str, str], payload_sha: str, access: str, secret: str,
                  region: str, service: str, now: dt.datetime, content_sha_header: bool = True) -> dict[str, str]:
    """AWS Signature Version 4 (header form): the request's headers plus x-amz-date, x-amz-content-sha256 (S3 wants
    it; content_sha_header=False for other services) and Authorization."""
    u = urllib.parse.urlsplit(url)
    amz = now.strftime("%Y%m%dT%H%M%SZ")
    day = amz[:8]
    h = {k.lower(): " ".join(str(v).strip().split()) for k, v in headers.items()}
    h["host"] = u.netloc
    h["x-amz-date"] = amz
    if content_sha_header:
        h.setdefault("x-amz-content-sha256", payload_sha)
    path = "/".join(_q(urllib.parse.unquote(seg)) for seg in (u.path or "/").split("/"))
    pairs = sorted(urllib.parse.parse_qsl(u.query, keep_blank_values=True))
    query = "&".join(f"{_q(k)}={_q(v)}" for k, v in pairs)
    names = sorted(h)
    canonical = "\n".join([method, path, query, "".join(f"{n}:{h[n]}\n" for n in names), ";".join(names), payload_sha])
    scope = f"{day}/{region}/{service}/aws4_request"
    to_sign = "\n".join(["AWS4-HMAC-SHA256", amz, scope, sha256_hex(canonical.encode())])
    k = hmac.new(("AWS4" + secret).encode(), day.encode(), hashlib.sha256).digest()
    for part in (region, service, "aws4_request"):
        k = hmac.new(k, part.encode(), hashlib.sha256).digest()
    sig = hmac.new(k, to_sign.encode(), hashlib.sha256).hexdigest()
    out = {**headers, "x-amz-date": amz}
    if content_sha_header:
        out["x-amz-content-sha256"] = h["x-amz-content-sha256"]
    out["Authorization"] = f"AWS4-HMAC-SHA256 Credential={access}/{scope}, SignedHeaders={';'.join(names)}, Signature={sig}"
    return out


class R2:
    """The few S3 calls the uploader needs, against an R2 bucket (path style, region auto)."""

    def __init__(self, endpoint: str, bucket: str, access: str, secret: str, opener=None):
        self.endpoint, self.bucket, self._access, self._secret = endpoint.rstrip("/"), bucket, access, secret
        self.open = opener or urllib.request.urlopen

    def __repr__(self) -> str:  # never the secret
        return f"R2({self.endpoint}, {self.bucket})"

    def _req(self, method: str, key: str, body: bytes = b"", headers: dict[str, str] | None = None):
        url = f"{self.endpoint}/{self.bucket}/{_q(key, safe='-_.~/')}"
        signed = sigv4_headers(method, url, headers or {}, sha256_hex(body), self._access, self._secret, "auto", "s3",
                               dt.datetime.now(dt.timezone.utc))
        req = urllib.request.Request(url, data=body if method == "PUT" else None, method=method, headers=signed)
        try:
            with self.open(req, timeout=60) as r:
                return r.status, {k.lower(): v for k, v in r.headers.items()}, r.read()
        except urllib.error.HTTPError as e:
            return e.code, {k.lower(): v for k, v in (e.headers or {}).items()}, e.read() if e.fp else b""

    def head(self, key: str) -> dict[str, str] | None:
        st, h, _ = self._req("HEAD", key)
        if st == 404:
            return None
        if st != 200:
            raise RuntimeError(f"HEAD {key}: HTTP {st}")
        return h

    def get(self, key: str) -> tuple[bytes | None, str | None]:
        st, h, b = self._req("GET", key)
        if st == 404:
            return None, None
        if st != 200 or not h.get("etag"):
            raise RuntimeError(f"GET {key}: HTTP {st}")
        return b, h["etag"]

    def put(self, key: str, data: bytes, content_type: str, *, etag: str | None = None) -> bool:
        condition = {"If-Match": etag} if etag is not None else {"If-None-Match": "*"}
        st, _, b = self._req("PUT", key, data, {"Content-Type": content_type, "x-amz-meta-sha256": sha256_hex(data), **condition})
        if st in (409, 412):
            return False
        if st != 200:
            raise RuntimeError(f"PUT {key}: HTTP {st} {b[:200]!r}")
        return True


def credentials(a) -> tuple[str, str, str]:
    """(account id, access key id, secret access key) from the environment or a token file; never printed."""
    env = dict(os.environ)
    if a.token_file:
        tf = Path(a.token_file).expanduser()
        if os.name == "posix" and tf.stat().st_mode & 0o077:
            raise SystemExit(f"{tf} can be read by other users (mode {tf.stat().st_mode & 0o777:o}): chmod 600 it first")
        for line in tf.read_text(encoding="utf-8").splitlines():
            if "=" in line and not line.lstrip().startswith("#"):
                k, v = line.split("=", 1)
                env.setdefault(k.strip(), v.strip().strip('"'))
    account = a.account or env.get("R2_ACCOUNT_ID") or env.get("CF_ACCOUNT_ID") or ""
    if env.get("R2_ACCESS_KEY_ID") and env.get("R2_SECRET_ACCESS_KEY"):
        access, secret = env["R2_ACCESS_KEY_ID"], env["R2_SECRET_ACCESS_KEY"]
    elif env.get("CF_R2_TOKEN_ID") and env.get("CF_R2_TOKEN"):
        access, secret = env["CF_R2_TOKEN_ID"], sha256_hex(env["CF_R2_TOKEN"].encode())
    else:
        raise SystemExit("no R2 credentials: R2_ACCESS_KEY_ID + R2_SECRET_ACCESS_KEY, or --token-file with CF_R2_TOKEN_ID + CF_R2_TOKEN")
    if not re.fullmatch(r"[0-9a-f]{32}", account):
        raise SystemExit("no account id: --account, R2_ACCOUNT_ID or CF_ACCOUNT_ID")
    return account, access, secret


def plan_upload(root: Path) -> list[tuple[str, Path]]:
    """The pack's files as bucket keys: blobs first, then manifests (a manifest never names a blob not yet there)."""
    bucket = root / "bucket"
    keys = [(p.relative_to(bucket).as_posix(), p) for p in sorted(bucket.rglob("*")) if p.is_file()]
    return sorted(keys, key=lambda kp: (not kp[0].startswith("blobs/"), kp[0]))


SHA256 = re.compile(r"^[0-9a-f]{64}$")


def verify_pack(build: str, files: list[tuple[str, Path]], publish: dict) -> list[str]:
    """What is wrong with a pack before anything of it goes up (empty: nothing). Every key is one this tool writes,
    every blob is the sha256 its name says (an immutable path holds its content forever), every manifest is its kind's
    and this build's and names only blobs the pack has, and every kind publish.json publishes has its manifest."""
    problems: list[str] = []
    keys = {k for k, _ in files}
    manifests: dict[str, Path] = {}
    for k, p in files:
        if not IMMUTABLE.match(k):
            problems.append(f"{k}: not a key this tool writes")
        elif k.startswith("blobs/"):
            if sha256_hex(p.read_bytes()) != k[len("blobs/"):].split(".", 1)[0]:
                problems.append(f"{k} is not its content's sha256 (a damaged or edited pack: make it again)")
        else:
            manifests[k] = p
    for k, p in sorted(manifests.items()):
        _, kind, mbuild, _ = k.split("/")
        try:
            doc = json.loads(p.read_bytes())
        except ValueError:
            problems.append(f"{k} is not JSON")
            continue
        if mbuild != build or doc.get("kind") != kind or doc.get("build") != build or not isinstance(doc.get("entries"), dict):
            problems.append(f"{k} is not {kind} build {build}")
            continue
        for id_, e in sorted(doc["entries"].items()):
            for f in [e, *(e.get("variants") or {}).values()] if isinstance(e, dict) else [{}]:
                ext = str(f.get("file", "")).rsplit(".", 1)[-1]
                blob = f"blobs/{f.get('sha256')}.{ext}"
                if not SHA256.match(str(f.get("sha256", ""))) or ext not in CONTENT_TYPES or blob not in keys:
                    problems.append(f"{k}: {id_} names {blob}, which this pack does not have")
    for kind, info in publish.get("kinds", {}).items():
        if not isinstance(info, dict) or info.get("build") != build:
            problems.append(f"publish.json: {kind} must name build {build}")
        if f"v1/{kind}/{build}/manifest.json" not in manifests:
            problems.append(f"publish.json publishes {kind}, but the pack has no v1/{kind}/{build}/manifest.json")
    return problems


def merge_builds(current: bytes | None, kind: str, info: dict) -> dict:
    """builds.json with this build added (or its entry refreshed); latest is the highest build number published."""
    doc = json.loads(current) if current else {"format": 1, "kind": kind, "latest": None, "builds": []}
    if doc.get("format") != 1 or doc.get("kind") != kind or not isinstance(doc.get("builds"), list):
        raise SystemExit(f"v1/{kind}/builds.json in the bucket is not one this tool wrote: fix it by hand first")
    builds = [b for b in doc["builds"] if b.get("build") != info["build"]] + [info]
    builds.sort(key=lambda b: int(b["build"]))
    return {"format": 1, "kind": kind, "latest": builds[-1]["build"], "builds": builds}


def cmd_upload(a, r2: R2 | None = None) -> int:
    root = Path(a.pack).expanduser()
    publish = read_json(root / "publish.json")
    files = plan_upload(root)
    total = sum(p.stat().st_size for _, p in files)
    print(f"pack {root.name}: {len(files)} files, {total / 1048576:.1f} MiB; kinds {', '.join(publish['kinds'])}")
    problems = verify_pack(str(publish.get("build", "")), files, publish)
    if problems:
        for p in problems[:20]:
            print(f"  refused: {p}", file=sys.stderr)
        print(f"the pack is not one to upload ({len(problems)} problems): nothing was asked of the bucket", file=sys.stderr)
        return 2
    if not (a.check or a.go):
        print("dry run: nothing was asked of the bucket. --check compares with the bucket, --go uploads.")
        return 0
    if r2 is None:
        account, access, secret = credentials(a)
        r2 = R2(f"https://{account}.r2.cloudflarestorage.com", a.bucket, access, secret)
    from concurrent.futures import ThreadPoolExecutor

    def state(kp):
        key, p = kp
        h = r2.head(key)
        return "new" if h is None else "same" if h.get("x-amz-meta-sha256") == sha256_hex(p.read_bytes()) else "conflict"

    with ThreadPoolExecutor(max_workers=a.jobs) as pool:
        states = list(pool.map(state, files))
    new = [kp for kp, st in zip(files, states) if st == "new"]
    same = states.count("same")
    conflicts = [kp[0] for kp, st in zip(files, states) if st == "conflict"]
    print(f"bucket {a.bucket}: {len(new)} new, {same} already there, {len(conflicts)} different")
    if conflicts:
        for k in conflicts[:20]:
            print(f"  refused: {k} is already in the bucket with other content (an immutable path)", file=sys.stderr)
        return 3
    if not a.go:
        print("check only: nothing was written. --go uploads.")
        return 0
    def put(kp):
        key, p = kp
        data = p.read_bytes()
        if r2.put(key, data, CONTENT_TYPES.get(key.rsplit(".", 1)[-1], "application/octet-stream")):
            return None
        h = r2.head(key)
        return None if h and h.get("x-amz-meta-sha256") == sha256_hex(data) else key

    # every blob is in before the first manifest that names it, every manifest before builds.json publishes it
    for phase in ([kp for kp in new if kp[0].startswith("blobs/")], [kp for kp in new if not kp[0].startswith("blobs/")]):
        with ThreadPoolExecutor(max_workers=a.jobs) as pool:
            for i, conflict in enumerate(pool.map(put, phase), 1):
                if conflict:
                    print(f"  refused: {conflict} changed during upload", file=sys.stderr)
                    return 3
                if i % 1000 == 0:
                    print(f"  {i}/{len(phase)}")
    for kind, info in sorted(publish["kinds"].items()):
        key = f"v1/{kind}/builds.json"
        for _ in range(5):
            current, etag = r2.get(key)
            doc = merge_builds(current, kind, info)
            if r2.put(key, canon_json(doc), CONTENT_TYPES["json"], etag=etag):
                break
        else:
            print(f"  refused: {key} kept changing during upload", file=sys.stderr)
            return 3
        print(f"published {kind} build {info['build']} (latest {doc['latest']})")
    return 0


# ------------------------------------------------------------------------------------------------------------ main


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(prog="gameart_cdn.py", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("pack", help="make a pack from a game-art folder")
    p.add_argument("--art", help="the launcher's editor-assets folder (read only): items and names")
    p.add_argument("--catalog", help="Kiln's catalog of the same build (client.json or server.json): which items exist")
    p.add_argument("--names", help="a names.json other than <art>/names/names.json (one with creatures, say)")
    p.add_argument("--out", required=True, help="the packs' folder: the pack goes into <out>/<build>/")
    p.add_argument("--kinds", default="items,names")
    p.add_argument("--server-steam-build", help="the dedicated server's Steam build of the same data build (recorded only)")
    p.add_argument("--no-variants", action="store_true", help="no 48 px item icons")
    p.add_argument("--game", help="creatures: the client's game folder (read only; else the art's game path)")
    p.add_argument("--portraits", help="creatures: the offline renderer (gpl/kiln-eml: cargo build --release -p kiln-eml --bin kiln-portraits)")
    p.add_argument("--creatures", default=str(HERE.parent.parent / "native/services/creatures/catalog_data.inc"),
                   help="creatures: Kiln's creature survey (default: this checkout's native/services/creatures/catalog_data.inc)")
    p.add_argument("--skip", help="creatures: a file of template names (one a line, # comments) to leave out; they keep their glyph")
    p.add_argument("--jobs", type=int, default=4, help="WebP encodes at a time (creatures default 4; map-finder-icons capped at 2)")
    p.add_argument("--map-data", help="map-finder / map-finder-icons: Enshrouded-Interactive-Map app/public folder (read only)")
    p.add_argument("--build", help="map-finder kinds (required there, and only there): the Interactive Map data's build (e.g. 1287369); "
                   "the manifest's time is $SOURCE_DATE_EPOCH where set, else find/index.json's mtime")
    p.add_argument("--map-art", help="map-art (alone): the launcher's admin-assets folder (read only; its .source.json gives the game "
                   "build). Its map/ is packed path by path; fonts/ and the finder's data/ and i/{i,j,p,x}-* icons never are")
    sh = sub.add_parser("sheet", help="a contact sheet (HTML) of a pack's creature portraits, for the owner's look")
    sh.add_argument("pack", help="<out>/<build>")
    sh.add_argument("--out", required=True, help="the HTML file to write (its pictures are the pack's blobs, linked relatively)")
    u = sub.add_parser("upload", help="upload a pack to R2 (a dry run unless --go)")
    u.add_argument("pack", help="<out>/<build>")
    u.add_argument("--bucket", default="kiln-gameart")
    u.add_argument("--account", help="the Cloudflare account id (else R2_ACCOUNT_ID or CF_ACCOUNT_ID)")
    u.add_argument("--token-file", help="an env file with CF_R2_TOKEN_ID and CF_R2_TOKEN (or R2_ACCESS_KEY_ID/R2_SECRET_ACCESS_KEY)")
    u.add_argument("--check", action="store_true", help="ask the bucket what is there (HEAD), write nothing")
    u.add_argument("--go", action="store_true", help="upload")
    u.add_argument("--jobs", type=int, default=16, help="requests at a time (default 16)")
    a = ap.parse_args(argv)
    return {"pack": cmd_pack, "sheet": cmd_sheet, "upload": cmd_upload}[a.cmd](a)


if __name__ == "__main__":
    sys.exit(main())
