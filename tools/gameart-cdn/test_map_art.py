# SPDX-License-Identifier: MIT
"""Tests for gameart_cdn.py's map-art kind: the launcher's map art packed path by path (relief, tiles, marker icons,
markers and their texts), never a font (left out from fonts/, refused under any other name), every rule checked before
the first byte is written (links, sizes, counts, formats by content, a complete relief, the markers' build), the
manifest deterministic, the upload's order, and the rules equal to the Worker's (services/asset-api/src/kinds.ts).

Standard library only (no Pillow): the fixtures are synthetic, made here in a temporary folder (WebP and font headers,
a gzip stream, small JSON); no game data.

    python3 -m unittest discover -s tools/gameart-cdn -p 'test_map_art.py'
"""
from __future__ import annotations

import gzip
import hashlib
import json
import os
import re
import shutil
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import gameart_cdn as g  # noqa: E402
from test_gameart_cdn import FakeR2, run  # noqa: E402

BUILD = "1326332"
OTF = b"OTTO" + bytes(60)  # an OpenType (CFF) header
TTF = b"\x00\x01\x00\x00" + bytes(60)  # a TrueType header
WOFF2 = b"wOF2" + bytes(60)


def webp(w: int, h: int, salt: bytes = b"") -> bytes:
    """A WebP file's header (VP8L, w x h) and some bytes: what the packer reads (it never decodes)."""
    salt = salt.ljust(8, b".")
    body = b"VP8L" + struct.pack("<I", 5 + len(salt)) + b"\x2f" + struct.pack("<I", ((h - 1) << 14) | (w - 1)) + salt
    if len(body) % 2:
        body += b"\x00"
    return b"RIFF" + struct.pack("<I", 4 + len(body)) + b"WEBP" + body


def make_map_art(root: Path, build: str = BUILD) -> Path:
    """A launcher's admin-assets folder as extract_map writes it, synthetic: the relief (base.bin, 10x10 detail and
    Shroud tiles), a few tiles, game icons, markers in English and one more language, the two fonts, plus what a
    $KILN_ADMIN_EXTRAS copy adds (the finder's data and icons)."""
    art = root / "admin-assets"
    m = art / "map"
    for d in ("gpu/d", "gpu/f", "tiles/0", "tiles/1", "i", "game/lang", "fonts", "data"):
        (m / d).mkdir(parents=True, exist_ok=True)
    # 4 KiB that do not compress (a hash chain): the gzip stream is larger than a 1 KiB cap
    noise = b"".join(hashlib.sha256(str(i).encode()).digest() for i in range(128))
    (m / "gpu" / "base.bin").write_bytes(gzip.compress(noise, mtime=0))
    for x in range(10):
        for y in range(10):
            (m / "gpu" / "d" / f"{x}_{y}.webp").write_bytes(webp(1024, 1024, f"d{x}{y}".encode()))
            (m / "gpu" / "f" / f"{x}_{y}.webp").write_bytes(webp(512, 512, f"f{x}{y}".encode()))
    for z, n in ((0, 2), (1, 3)):
        for x in range(n):
            for y in range(n):
                (m / "tiles" / str(z) / f"{x}_{y}.webp").write_bytes(webp(256, 256, f"t{z}{x}{y}".encode()))
    for name in ("g-icon_chest-gold", "g-icon_chest-silver", "g-mapmarker_waypoint", "g-collectionslot_smallFossils"):
        (m / "i" / f"{name}.webp").write_bytes(webp(64, 64, name.encode()))
    # the finder's (a local copy): not this kind's
    (m / "i" / "p-chest-gold.webp").write_bytes(webp(64, 64, b"p"))
    (m / "data" / "find.json").write_text('{"spawns":{}}')
    markers = {"format": 1, "source": "game", "build": build, "lang": "en-US", "langs": [{"code": "en-US"}, {"code": "de-DE"}],
               "cats": [{"id": "chests", "label": "Chests", "icon": "g-icon_chest-gold.webp"}], "points": [[0, 1.5, 2.5, 3.5, "A chest", "", 5, ""]],
               "labels": [["Thornhold", 4592.7, 3153.4, 1]], "world": 10240}
    (m / "game" / "markers.json").write_text(json.dumps(markers), encoding="utf-8")
    (m / "game" / "lang" / "de-DE.json").write_text(json.dumps({"cats": ["Truhen"], "points": ["Eine Truhe"], "labels": ["Dornenfeste"]}), encoding="utf-8")
    (m / "fonts" / "harmonique.otf").write_bytes(OTF)
    (m / "fonts" / "notoserif-game.ttf").write_bytes(TTF)
    (art / ".source.json").write_text(json.dumps({
        "format": 1, "kind": "admin", "source": "game", "recipe": 3, "extracted": "2026-12-18T02:22:01Z",
        "game": {"path": "/games/Enshrouded", "kfcVersion": f"{build}|^/game38/branches/release_1.0|2026-12-15T11:32:45Z", "build": build,
                 "steamBuild": "27410447"},
    }), encoding="utf-8")
    return art


class MapArtTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-mapart-"))
        self.art = make_map_art(self.tmp)
        self.out = self.tmp / "pack"

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def pack(self, *extra: str) -> tuple[int, str, str]:
        return run(["pack", "--kinds", "map-art", "--map-art", str(self.art), "--out", str(self.out), *extra])

    def manifest(self) -> dict:
        return json.loads((self.out / BUILD / "bucket" / "v1" / "map-art" / BUILD / "manifest.json").read_bytes())

    def blobs(self) -> list[Path]:
        d = self.out / BUILD / "bucket" / "blobs"
        return sorted(d.iterdir()) if d.is_dir() else []

    def assertNoPack(self):
        root = self.out / BUILD
        self.assertFalse(root.exists() and any(root.iterdir()), f"{root} was left behind")

    def test_the_art_path_by_path_at_its_build(self):
        code, out, err = self.pack()
        self.assertEqual(code, 0, err)
        m = self.manifest()
        self.assertEqual((m["kind"], m["build"], m["generated"], m["format"]), ("map-art", BUILD, "2026-12-18T02:22:01Z", 1))
        self.assertEqual(m["game"]["kfcVersion"].split("|")[0], BUILD)
        e = m["entries"]
        # 1 base + 100 detail + 100 Shroud + 4 + 9 tiles + 4 icons + markers + 1 language
        self.assertEqual(m["count"], 220)
        self.assertEqual(len(e), 220)
        self.assertEqual(e["gpu/base"]["file"], "gpu/base.bin")
        self.assertEqual(e["gpu/base"]["type"], "application/octet-stream")
        self.assertEqual((e["gpu/d/3_4"]["file"], e["gpu/d/3_4"]["w"], e["gpu/d/3_4"]["h"]), ("gpu/d/3_4.webp", 1024, 1024))
        self.assertEqual((e["gpu/f/9_9"]["w"], e["gpu/f/9_9"]["type"]), (512, "image/webp"))
        self.assertIn("tiles/1/2_2", e)
        self.assertIn("i/g-icon_chest-gold", e)
        self.assertEqual(e["game/markers"]["type"], "application/json; charset=utf-8")
        self.assertEqual(e["game/lang/de-DE"]["file"], "game/lang/de-DE.json")
        # every id is one the Worker serves, and every blob is the file's own bytes under its sha256
        for id_, entry in e.items():
            self.assertRegex(id_, g.MAP_ART_PATH)
            src = self.art / "map" / entry["file"]
            data = src.read_bytes()
            self.assertEqual((entry["sha256"], entry["size"]), (g.sha256_hex(data), len(data)), id_)
            ext = entry["file"].rsplit(".", 1)[1]
            self.assertEqual((self.out / BUILD / "bucket" / "blobs" / f"{entry['sha256']}.{ext}").read_bytes(), data)
        # what was left out, by reason
        report = json.loads((self.out / BUILD / "report.json").read_text())
        left = report["kinds"]["map-art"]["left"]
        self.assertEqual(left["fonts (never hosted: the pages use their own)"]["examples"], ["fonts/harmonique.otf", "fonts/notoserif-game.ttf"])
        self.assertEqual(left["the finder's data and icons (the map-finder kinds)"]["examples"], ["data/find.json", "i/p-chest-gold.webp"])
        groups = report["kinds"]["map-art"]["groups"]
        self.assertEqual({k: v["files"] for k, v in groups.items()},
                         {"detail": 100, "fog": 100, "icons": 4, "languages": 1, "markers": 1, "relief": 1, "tiles z0": 4, "tiles z1": 9})
        self.assertIn("map-art: 220 files", out)
        self.assertIn("left out: 2 fonts", out)
        publish = json.loads((self.out / BUILD / "publish.json").read_bytes())
        self.assertEqual(list(publish["kinds"]), ["map-art"])
        self.assertEqual((publish["build"], publish["kinds"]["map-art"]["count"]), (BUILD, 220))

    def test_fonts_are_never_packed(self):
        (self.art / "map" / "tiles" / "0" / "extra.woff2").write_bytes(WOFF2)
        (self.art / "map" / "i" / "g-font.ttf").write_bytes(TTF)
        code, _, err = self.pack()
        self.assertEqual(code, 0, err)
        names = [e["file"] for e in self.manifest()["entries"].values()]
        self.assertFalse([n for n in names if n.startswith("fonts/") or re.search(r"\.(otf|ttf|woff2?)$", n)])
        for b in self.blobs():
            head = b.read_bytes()[:4]
            self.assertNotIn(head, g.FONT_MAGIC, b.name)
            self.assertFalse(b.name.endswith((".otf", ".ttf", ".woff", ".woff2")), b.name)
        for font in (OTF, TTF, WOFF2):
            self.assertNotIn(g.sha256_hex(font), [b.name.split(".")[0] for b in self.blobs()])
        left = json.loads((self.out / BUILD / "report.json").read_text())["kinds"]["map-art"]["left"]
        self.assertEqual(left["fonts (never hosted: the pages use their own)"]["count"], 4)

    def test_a_font_under_an_art_files_name_stops_the_pack(self):
        for rel, font in (("i/g-icon_loot.webp", OTF), ("gpu/d/0_0.webp", TTF), ("tiles/0/0_0.webp", WOFF2), ("game/lang/fr-FR.json", OTF)):
            with self.subTest(rel=rel):
                p = self.art / "map" / rel
                keep = p.read_bytes() if p.exists() else None
                p.write_bytes(font)
                code, _, err = self.pack()
                self.assertEqual(code, 2)
                self.assertIn(f"{rel}: a font", err)
                self.assertNoPack()
                if keep is None:
                    p.unlink()
                else:
                    p.write_bytes(keep)

    def test_links_are_refused(self):
        outside = self.tmp / "secret.webp"
        outside.write_bytes(webp(8, 8))
        os.symlink(outside, self.art / "map" / "i" / "g-linked.webp")
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("i/g-linked.webp: a link", err)
        self.assertNoPack()
        (self.art / "map" / "i" / "g-linked.webp").unlink()
        os.symlink(self.tmp, self.art / "map" / "tiles" / "2")
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("tiles/2: a link", err)
        self.assertNoPack()
        (self.art / "map" / "tiles" / "2").unlink()
        # the map folder itself a link (to a copy elsewhere): refused too
        real = self.tmp / "elsewhere"
        (self.art / "map").rename(real)
        os.symlink(real, self.art / "map")
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("map: a link", err)
        self.assertNoPack()

    def test_names_outside_the_layout_are_left_out(self):
        for rel in ("tiles/0/evil name.webp", "gpu/d/0_0_0.webp", "game/other.json", "i/g-x.png", "notes.txt", "gpu/base.json"):
            p = self.art / "map" / rel
            p.write_bytes(b"{}" if rel.endswith(".json") else webp(8, 8))
        code, _, err = self.pack()
        self.assertEqual(code, 0, err)
        files = {e["file"] for e in self.manifest()["entries"].values()}
        self.assertFalse(files & {"tiles/0/evil name.webp", "gpu/d/0_0_0.webp", "game/other.json", "i/g-x.png", "notes.txt", "gpu/base.json"})
        left = json.loads((self.out / BUILD / "report.json").read_text())["kinds"]["map-art"]["left"]
        self.assertEqual(left["not a path of the map art"]["count"], 6)

    def test_sizes_and_counts_are_capped_before_anything_is_written(self):
        for name, value, why in (("MAP_ART_MAX_FILE", 1 << 10, "gpu/base.bin: "), ("MAP_ART_MAX_TOTAL", 4096, "of map art: not one build's"),
                                 ("MAP_ART_MAX_FILES", 50, "more than 50 files")):
            with self.subTest(cap=name):
                was = getattr(g, name)
                setattr(g, name, value)
                try:
                    code, _, err = self.pack()
                finally:
                    setattr(g, name, was)
                self.assertEqual(code, 2)
                self.assertIn(why, err)
                self.assertNoPack()

    def test_each_file_must_be_its_format_and_the_relief_complete(self):
        cases = [
            ("gpu/d/0_0.webp", b"\x89PNG\r\n\x1a\n" + bytes(40), "gpu/d/0_0.webp: not a webp file"),
            ("gpu/base.bin", b"\x00" * 64, "gpu/base.bin: not a gzip file"),
            ("game/markers.json", b"<html></html>", "game/markers.json: not a json file"),
            ("game/lang/de-DE.json", b'{"cats": [', "game/lang/de-DE.json is not JSON"),
            ("game/lang/de-DE.json", b'{"cats": []}', "game/lang/de-DE.json is not the map's markers"),
        ]
        for rel, data, why in cases:
            with self.subTest(rel=rel, why=why):
                p = self.art / "map" / rel
                keep = p.read_bytes()
                p.write_bytes(data)
                code, _, err = self.pack()
                p.write_bytes(keep)
                self.assertEqual(code, 2)
                self.assertIn(why, err)
                self.assertNoPack()
        gone = self.art / "map" / "gpu" / "f" / "9_9.webp"
        gone.unlink()
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("the map art is not complete: 1 missing, e.g. gpu/f/9_9", err)
        self.assertNoPack()

    def test_the_markers_must_be_the_arts_build(self):
        p = self.art / "map" / "game" / "markers.json"
        doc = json.loads(p.read_text())
        doc["build"] = "1287369"
        p.write_text(json.dumps(doc))
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("game/markers.json is of build '1287369', the art of 1326332", err)
        self.assertNoPack()

    def test_only_art_extracted_from_the_game_alone(self):
        src = self.art / ".source.json"
        good = src.read_text()
        for change, why in (({"source": "copy"}, "a copy does not say"), ({"kind": "editor"}, "not map art extracted"),
                            ({"game": {"build": "abc"}}, "not map art extracted"), ({"extracted": None}, "no extraction time")):
            with self.subTest(change=change):
                src.write_text(json.dumps({**json.loads(good), **change}))
                code, _, err = self.pack()
                self.assertEqual(code, 2)
                self.assertIn(why, err)
                self.assertNoPack()
        src.write_text(good)
        for argv, why in ((["--build", BUILD], "leave out --build"), (["--map-data", str(self.tmp)], "leave out --map-data"),
                          (["--art", str(self.tmp)], "leave out --art")):
            code, _, err = self.pack(*argv)
            self.assertEqual(code, 2)
            self.assertIn(why, err)
        code, _, err = run(["pack", "--kinds", "map-art,items", "--map-art", str(self.art), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("map-art is packed on its own", err)
        code, _, err = run(["pack", "--kinds", "items", "--map-art", str(self.art), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--map-art is for --kinds map-art only", err)
        code, _, err = run(["pack", "--kinds", "map-art", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("give --map-art", err)
        self.assertNoPack()

    def test_the_same_art_packs_to_the_same_bytes(self):
        self.assertEqual(self.pack()[0], 0)
        first = (self.out / BUILD / "bucket" / "v1" / "map-art" / BUILD / "manifest.json").read_bytes()
        # another copy of the same art, touched later: the same manifest (the time is the extraction's, never the clock's)
        other = self.tmp / "again"
        shutil.copytree(self.art, other / "admin-assets", symlinks=True)
        for f in (other / "admin-assets" / "map").rglob("*"):
            if f.is_file():
                os.utime(f, (1_900_000_000, 1_900_000_000))
        code, _, err = run(["pack", "--kinds", "map-art", "--map-art", str(other / "admin-assets"), "--out", str(other / "pack")])
        self.assertEqual(code, 0, err)
        self.assertEqual((other / "pack" / BUILD / "bucket" / "v1" / "map-art" / BUILD / "manifest.json").read_bytes(), first)
        # and a pack is made in one go: not over an earlier one
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("is not empty", err)

    def test_upload_blobs_then_the_manifest_then_builds_and_a_second_is_a_no_op(self):
        self.assertEqual(self.pack()[0], 0)
        root = self.out / BUILD
        code, out, err = run(["upload", str(root)])
        self.assertEqual(code, 0, err)
        self.assertIn("kinds map-art", out)
        r2 = FakeR2()
        code, out, err = run(["upload", str(root), "--go"], r2)
        self.assertEqual(code, 0, err)
        puts = [k for m, k in r2.calls if m == "PUT"]
        self.assertEqual(puts[-2:], [f"v1/map-art/{BUILD}/manifest.json", "v1/map-art/builds.json"])
        self.assertTrue(all(k.startswith("blobs/") for k in puts[:-2]))
        self.assertEqual(len(puts) - 2, len(self.blobs()))
        self.assertEqual(r2.content_types[next(k for k in puts if k.endswith(".bin"))], "application/octet-stream")
        self.assertEqual(r2.content_types[next(k for k in puts if k.endswith(".webp"))], "image/webp")
        b = json.loads(r2.objects["v1/map-art/builds.json"][0])
        self.assertEqual((b["kind"], b["latest"], [x["build"] for x in b["builds"]]), ("map-art", BUILD, [BUILD]))
        r2.calls.clear()
        self.assertEqual(run(["upload", str(root), "--go"], r2)[0], 0)
        self.assertEqual([k for m, k in r2.calls if m == "PUT"], ["v1/map-art/builds.json"])
        # a different manifest at the same build is never overwritten
        r2.objects[f"v1/map-art/{BUILD}/manifest.json"] = (b"{}", g.sha256_hex(b"{}"))
        r2.calls.clear()
        code, _, err = run(["upload", str(root), "--go"], r2)
        self.assertEqual(code, 3)
        self.assertIn(f"refused: v1/map-art/{BUILD}/manifest.json", err)
        self.assertFalse([c for c in r2.calls if c[0] == "PUT"])

    def test_a_damaged_pack_is_not_uploaded(self):
        self.assertEqual(self.pack()[0], 0)
        blob = self.blobs()[0]
        blob.write_bytes(b"changed")
        r2 = FakeR2()
        code, _, err = run(["upload", str(self.out / BUILD), "--go"], r2)
        self.assertEqual(code, 2)
        self.assertIn("is not its content's sha256", err)
        self.assertEqual(r2.calls, [])

    def test_rules_match_the_worker(self):
        kinds = (HERE.parent.parent / "services/asset-api/src/kinds.ts").read_text()
        self.assertEqual(re.search(r"const MAP_ART_PATH = /(.+)/;", kinds).group(1), g.MAP_ART_PATH.pattern)
        spec = kinds[kinds.index('"map-art": {'):]
        spec = spec[:spec.index("\n  },")]
        self.assertIn("id: MAP_ART_PATH,", spec)
        self.assertIn("paths: true,", spec)
        self.assertIn("build: DATA_BUILD,", spec)
        self.assertIn("sizes: [],", spec)
        self.assertIn('formatOf: (id) => (id === "gpu/base" ? "bin" : id.startswith("game/") ? "json" : "webp"),'.replace("startswith", "startsWith"), spec)
        self.assertEqual([g.map_art_format(i) for i in ("gpu/base", "game/markers", "game/lang/de-DE", "gpu/d/0_0", "tiles/0/0_0", "i/g-x")],
                         ["bin", "json", "json", "webp", "webp", "webp"])
        for ext in sorted(g.MAP_ART_EXT):
            self.assertIn(f'{ext}: "{g.CONTENT_TYPES[ext]}"', spec)
        # no font format, ever
        for ext in g.FONT_EXT:
            self.assertNotIn(f"{ext}:", spec)
        self.assertRegex("gpu/d/9_9", g.MAP_ART_PATH)
        for bad in ("fonts/harmonique", "i/p-chest-gold", "data/find", "gpu/d/../x", "i/g-..x"):
            self.assertIsNone(g.MAP_ART_PATH.match(bad), bad)


if __name__ == "__main__":
    unittest.main()
