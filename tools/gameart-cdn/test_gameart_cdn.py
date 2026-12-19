# SPDX-License-Identifier: MIT
"""Tests for gameart_cdn.py: the pack (ids, dedupe, variants, missing items, names, creature portraits, determinism),
the contact sheet, the uploader (dry run, conflicts refused before any write, blobs before manifests, builds.json merged
last) and SigV4.

    python3 -m unittest discover -s tools/gameart-cdn
"""
from __future__ import annotations

import contextlib
import datetime as dt
import io
import json
import os
import re
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import gameart_cdn as g  # noqa: E402


def webp(color: tuple[int, int, int, int], size=(96, 96)) -> bytes:
    from PIL import Image

    out = io.BytesIO()
    Image.new("RGBA", size, color).save(out, "WEBP", lossless=True)
    return out.getvalue()


def make_art(root: Path, build="1287369") -> Path:
    art = root / "editor-assets"
    (art / "icons").mkdir(parents=True)
    (art / "names").mkdir()
    red = webp((200, 0, 0, 255))
    (art / "icons" / "Weapon_Sword_T1_icon.webp").write_bytes(red)
    (art / "icons" / "Weapon_Sword_T1_Copy_icon.webp").write_bytes(red)  # the same picture under two ids
    (art / "icons" / "Material_T2_Ore_Copper_icon.webp").write_bytes(webp((0, 120, 200, 255)))
    (art / "icons" / "Tiny_icon.webp").write_bytes(webp((0, 200, 0, 255), (35, 40)))
    (art / "icons" / "GlowDirt_01_icon.webp").write_bytes(webp((9, 9, 9, 255)))  # not an item
    (art / "icons" / "bad name_icon.webp").write_bytes(webp((1, 1, 1, 255)))
    (art / ".source.json").write_text(json.dumps({"format": 1, "kind": "editor", "source": "game", "extracted": "2026-11-23T03:20:21Z",
                                                  "game": {"build": build, "steamBuild": "26430625", "kfcVersion": f"{build}|^/game38/branches/release_1.0|x"}}))
    names = {"format": 1, "languages": {
        "en-us": {"items": {"3087876": "Copper Ore"}, "skills": {"1": "Vigor"}, "knowledge": {}, "creatures": {"Enemy_Boss_Test": "Test Boss"}},
        "de-de": {"items": {"3087876": "Kupfererz"}, "skills": {"1": "Kraft"}, "knowledge": {}},
        "bad": {"items": {}},
    }}
    (art / "names" / "names.json").write_text(json.dumps(names), encoding="utf-8")
    return art


def make_catalog(root: Path, build="1287369") -> Path:
    items = [{"name": n} for n in ("Weapon_Sword_T1", "Weapon_Sword_T1_Copy", "Material_T2_Ore_Copper", "Tiny", "Missing_Item")]
    p = root / "client.json"
    p.write_text(json.dumps({"game": {"kfcVersion": f"{build}|^/game38|x"}, "sections": {"items": items}}))
    return p


def run(argv: list[str], r2=None) -> tuple[int, str, str]:
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        try:
            if argv[0] == "upload" and r2 is not None:
                a = g.argparse.Namespace(pack=argv[1], bucket="kiln-gameart", account=None, token_file=None, check="--check" in argv, go="--go" in argv, jobs=4)
                code = g.cmd_upload(a, r2)
            else:
                code = g.main(argv)
        except SystemExit as e:
            code = e.code if isinstance(e.code, int) else 1
            err.write(str(e.code))
    return code, out.getvalue(), err.getvalue()


class FakeR2:
    def __init__(self):
        import threading

        self.objects: dict[str, tuple[bytes, str]] = {}
        self.content_types: dict[str, str] = {}
        self.calls: list[tuple[str, str]] = []
        self.lock = threading.Lock()

    def head(self, key):
        with self.lock:
            self.calls.append(("HEAD", key))
        o = self.objects.get(key)
        return None if o is None else {"x-amz-meta-sha256": o[1]}

    def get(self, key):
        with self.lock:
            self.calls.append(("GET", key))
        o = self.objects.get(key)
        return (None, None) if o is None else (o[0], o[1])

    def put(self, key, data, content_type, *, etag=None):
        with self.lock:
            self.calls.append(("PUT", key))
            stored = self.objects.get(key)
            if etag != (stored[1] if stored else None):
                return False
            self.objects[key] = (data, g.sha256_hex(data))
            self.content_types[key] = content_type
            return True


class PackTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-test-"))
        self.art = make_art(self.tmp)
        self.catalog = make_catalog(self.tmp)
        self.out = self.tmp / "pack"

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def pack(self, out=None):
        return run(["pack", "--art", str(self.art), "--catalog", str(self.catalog), "--out", str(out or self.out), "--server-steam-build", "26430253"])

    def test_items_by_debug_name_with_dedupe_variants_and_missing(self):
        code, out, err = self.pack()
        self.assertEqual(code, 0, err)
        root = self.out / "1287369"
        m = json.loads((root / "bucket/v1/items/1287369/manifest.json").read_text())
        self.assertEqual(m["kind"], "items")
        self.assertEqual(m["build"], "1287369")
        self.assertEqual(m["generated"], "2026-11-23T03:20:21Z")
        self.assertEqual(m["game"]["steamBuilds"], {"client": "26430625", "server": "26430253"})
        self.assertEqual(sorted(m["entries"]), ["GlowDirt_01", "Material_T2_Ore_Copper", "Tiny", "Weapon_Sword_T1", "Weapon_Sword_T1_Copy"])
        self.assertEqual(m["missing"], ["Missing_Item"])
        sword, copy = m["entries"]["Weapon_Sword_T1"], m["entries"]["Weapon_Sword_T1_Copy"]
        self.assertEqual(sword["sha256"], copy["sha256"])
        self.assertEqual((sword["w"], sword["h"]), (96, 96))
        self.assertEqual(sword["variants"]["48"]["w"], 48)
        blob = root / "bucket" / f"blobs/{sword['sha256']}.webp"
        self.assertEqual(g.sha256_hex(blob.read_bytes()), sword["sha256"])
        small = root / "bucket" / f"blobs/{sword['variants']['48']['sha256']}.webp"
        self.assertEqual(g.webp_size(small.read_bytes()), (48, 48))
        # a picture smaller than a variant is its own variant (never made larger)
        tiny = m["entries"]["Tiny"]
        self.assertEqual(tiny["variants"]["48"]["sha256"], tiny["sha256"])
        rep = json.loads((root / "report.json").read_text())["kinds"]["items"]
        self.assertEqual(rep["skippedNames"], ["bad name_icon.webp"])
        self.assertEqual((rep["duplicateGroups"], rep["duplicateIds"], rep["unlistedIcons"]), (1, 2, 1))
        # every blob once: 4 distinct full pictures, 3 made variants (Tiny reuses its own)
        self.assertEqual(len(list((root / "bucket/blobs").glob("*.webp"))), 7)

    def test_names_one_file_per_language(self):
        self.assertEqual(self.pack()[0], 0)
        root = self.out / "1287369"
        m = json.loads((root / "bucket/v1/names/1287369/manifest.json").read_text())
        self.assertEqual(sorted(m["entries"]), ["de-de", "en-us"])
        en = json.loads((root / "bucket" / f"blobs/{m['entries']['en-us']['sha256']}.json").read_text(encoding="utf-8"))
        self.assertEqual(en["language"], "en-us")
        self.assertEqual(en["names"]["items"]["3087876"], "Copper Ore")
        self.assertEqual(en["names"]["creatures"]["Enemy_Boss_Test"], "Test Boss")
        pub = json.loads((root / "publish.json").read_text())
        self.assertEqual(sorted(pub["kinds"]), ["items", "names"])
        self.assertEqual(pub["kinds"]["names"]["count"], 2)

    def test_the_same_art_packs_to_the_same_bytes(self):
        self.assertEqual(self.pack()[0], 0)
        self.assertEqual(self.pack(self.tmp / "again")[0], 0)
        a = {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*") if p.is_file()}
        b = {p.relative_to(self.tmp / "again").as_posix(): p.read_bytes() for p in (self.tmp / "again").rglob("*") if p.is_file()}
        self.assertEqual(a, b)

    def test_refusals(self):
        self.assertEqual(self.pack()[0], 0)
        code, _, err = self.pack()
        self.assertEqual(code, 2)
        self.assertIn("not empty", err)
        (self.tmp / "x").mkdir()
        wrong = make_catalog(self.tmp / "x", build="1285601")
        code, _, err = run(["pack", "--art", str(self.art), "--catalog", str(wrong), "--out", str(self.tmp / "o2")])
        self.assertEqual(code, 2)
        self.assertIn("same game build", err)

    def test_rules_match_the_worker(self):
        kinds = (HERE.parent.parent / "services/asset-api/src/kinds.ts").read_text()
        game_id = re.search(r"const GAME_ID = /(.+)/;", kinds).group(1)
        self.assertEqual(game_id, g.GAME_ID.pattern)
        self.assertIn(f"id: /{g.LANG_ID.pattern}/", kinds)
        self.assertIn(f"id: /{g.MAP_FINDER_ID.pattern}/", kinds)
        self.assertIn(f"const DATA_BUILD = /{g.DATA_BUILD.pattern}/;", kinds)
        self.assertIn(f"sizes: [{', '.join(map(str, g.ITEM_SIZES))}]", kinds)
        self.assertIn(f"sizes: [{', '.join(map(str, g.CREATURE_SIZES))}]", kinds)
        self.assertIn(f'bin: "{g.CONTENT_TYPES["bin"]}"', kinds)
        self.assertIn('"map-finder-icons":', kinds)
        # one URL per icon: no second path (the admin map asks <mapFinderIconsRoot><name>.webp)
        self.assertNotIn(r"/^i\/(.+)\.webp$/", kinds)


Z = "00000000-0000-0000-0000-000000000000"

# A stand-in for kiln-portraits: draws each item a square of its template's colour (grey for a template ending in
# "0grey", nothing for one ending in "0none"), fails templates ending in "dead", and logs each run's item count, styles
# and the folders it found in the cache to $FAKE_PORTRAITS_LOG.
FAKE_RENDERER = r"""
import json, os, sys, zlib
from pathlib import Path
from PIL import Image
req = json.loads(Path(sys.argv[1]).read_text())
cache = Path(req["cache_dir"])
cache.mkdir(parents=True, exist_ok=True)
with open(os.environ["FAKE_PORTRAITS_LOG"], "a") as f:
    f.write(json.dumps({"items": len(req["items"]), "folders": len([p for p in cache.iterdir() if p.is_dir()]),
                        "game": req["game_dir"], "styles": sorted({i.get("style") for i in req["items"]})}) + "\n")
items = []
for it in req["items"]:
    t = it["template"]
    if t.endswith("dead"):
        items.append({"key": it["key"], "status": "failed", "error": "no keen::RenderModel " + t})
        continue
    c = zlib.crc32(t.encode())
    rgba = (128, 128, 128, 255) if t.endswith("0grey") else (0, 0, 0, 0) if t.endswith("0none") else (c & 255, (c >> 8) & 255, (c >> 16) & 255, 255)
    im = Image.new("RGBA", (it["size"], it["size"]), (0, 0, 0, 0))
    im.paste(Image.new("RGBA", (it["size"] // 2, it["size"] // 2), rgba), (it["size"] // 4, it["size"] // 4))
    (cache / it["key"]).mkdir(exist_ok=True)
    im.save(cache / it["key"] / "00.png")
    items.append({"key": it["key"], "status": "drawn", "model": "m", "name": "char_" + t[:8], "frames": 1, "size": it["size"],
                  **({"notes": ["no animation graph: drawn in its bind pose"]} if t.startswith("b") else {"pose": "anim-" + t[:8] + " (Alive/Idle)"})})
failed = sum(i["status"] == "failed" for i in items)
print(json.dumps({"code": 4 if failed else 0, "message": f"{len(items)} portraits", "items": items, "ms": 0}))
"""


def survey_row(guid: str, name: str, kind: int, model: str, display: str = "") -> str:
    return (f'{{"{guid}", "{name}", "{display}", {kind}, 0x04, 5, 1, 105, 255, "{Z}", "{Z}", 0, 0, 0.0f, 1.0f, "{model}", '
            f'"91616780-b52f-48a8-b781-335853676cce"}},')


def make_survey(root: Path, n: int = 40) -> Path:
    rows = ["// Generated by gen_catalog.py ...", "// { guid, template name, ... }"]
    for i in range(n):
        rows.append(survey_row(f"a{i:07d}-0000-4000-8000-{i:012d}", f"Enemy_Test_{i:02d}", 1, "11111111-2222-3333-4444-555555555555",
                               "Test Wolf" if i == 0 else ""))
    rows += [
        survey_row("b0000000-0000-4000-8000-000000000001", "Animal_Bind_Only", 3, "11111111-2222-3333-4444-555555555555"),
        survey_row("c0000000-0000-4000-8000-000000000001", "Townsfolk_Female_villager_01_HannahReed", 4, Z),
        survey_row("c0000000-0000-4000-8000-000000000002", "Base_ProjectileSpawner", 1, Z),
        survey_row("c0000000-0000-4000-8000-0000000dead", "Enemy_Broken", 1, "11111111-2222-3333-4444-555555555555"),
        survey_row("c0000000-0000-4000-8000-00000000grey", "Enemy_Wisp", 1, "11111111-2222-3333-4444-555555555555"),
        survey_row("c0000000-0000-4000-8000-00000000none", "Enemy_Gone", 1, "11111111-2222-3333-4444-555555555555"),
        survey_row("c0000000-0000-4000-8000-000000000003", "Enemy_Skipped", 1, "11111111-2222-3333-4444-555555555555"),
        survey_row("c0000000-0000-4000-8000-000000000004", "Enemy_Test_00", 1, "11111111-2222-3333-4444-555555555555"),  # a name twice
    ]
    p = root / "catalog_data.inc"
    p.write_text("\n".join(rows) + "\n", encoding="utf-8")
    return p


def make_game(root: Path, build="1287369") -> Path:
    import struct

    game = root / "steamapps" / "common" / "Enshrouded"
    game.mkdir(parents=True)
    version = f"{build}|^/game38/branches/release_1.0|2026-11-04T11:17:54.051725Z".encode()
    head = struct.pack("<IIII", 0x3443464B, 0, 12, 0) + struct.pack("<II", 128, len(version))
    (game / "enshrouded.kfc").write_bytes(head + b"\0" * (16 + 128 - len(head)) + version + b"\0" * 32)
    (root / "steamapps" / "appmanifest_1203620.acf").write_text('"AppState"\n{\n\t"appid"\t\t"1203620"\n\t"buildid"\t\t"26430625"\n}\n')
    return game


@unittest.skipUnless(g.os.name == "posix", "the stand-in renderer is a script with a #! line")
class CreatureTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-cr-"))
        self.game = make_game(self.tmp)
        self.survey = make_survey(self.tmp)
        self.renderer = self.tmp / "fake-portraits"
        self.renderer.write_text(f"#!{sys.executable}\n" + FAKE_RENDERER)
        self.renderer.chmod(0o755)
        (self.tmp / "skip.txt").write_text("# the owner's no\nEnemy_Skipped\n\n")
        self.out = self.tmp / "pack"
        self.log = self.tmp / "runs.jsonl"
        g.os.environ["FAKE_PORTRAITS_LOG"] = str(self.log)

    def tearDown(self):
        g.os.environ.pop("FAKE_PORTRAITS_LOG", None)
        shutil.rmtree(self.tmp, ignore_errors=True)

    def pack(self, out=None, *extra):
        return run(["pack", "--kinds", "creatures", "--game", str(self.game), "--portraits", str(self.renderer), "--creatures", str(self.survey),
                    "--skip", str(self.tmp / "skip.txt"), "--out", str(out or self.out), *extra])

    def manifest(self, out=None):
        return json.loads(((out or self.out) / "1287369/bucket/v1/creatures/1287369/manifest.json").read_text())

    def test_creatures_by_template_name_in_three_sizes_and_why_others_are_missing(self):
        code, out, err = self.pack()
        self.assertEqual(code, 0, err)
        m = self.manifest()
        self.assertEqual((m["kind"], m["build"], m["sizes"]), ("creatures", "1287369", [256, 128, 64]))
        self.assertEqual(m["generated"], "2026-11-04T11:17:54Z", "the game data's own time")
        self.assertEqual(m["game"], {"kfcVersion": "1287369|^/game38/branches/release_1.0|2026-11-04T11:17:54.051725Z",
                                     "steamBuilds": {"client": "26430625"}})
        self.assertEqual(sorted(m["entries"]), sorted([f"Enemy_Test_{i:02d}" for i in range(40)] + ["Animal_Bind_Only"]))
        e = m["entries"]["Enemy_Test_00"]
        self.assertEqual((e["file"], e["w"], e["h"], e["type"]), ("Enemy_Test_00.webp", 256, 256, "image/webp"))
        self.assertEqual({k: (v["file"], v["w"]) for k, v in e["variants"].items()},
                         {"128": ("Enemy_Test_00@128.webp", 128), "64": ("Enemy_Test_00@64.webp", 64)})
        root = self.out / "1287369" / "bucket"
        for f in [e, *e["variants"].values()]:
            data = (root / f"blobs/{f['sha256']}.webp").read_bytes()
            self.assertEqual((g.sha256_hex(data), len(data), g.webp_size(data)), (f["sha256"], f["size"], (f["w"], f["h"])))
        self.assertEqual(m["missing"], sorted(["Townsfolk_Female_villager_01_HannahReed", "Base_ProjectileSpawner", "Enemy_Broken",
                                               "Enemy_Wisp", "Enemy_Gone", "Enemy_Skipped"]))
        rep = json.loads((self.out / "1287369/report.json").read_text())["kinds"]["creatures"]
        why = rep["missing"]
        self.assertIn("character presets", why["Townsfolk_Female_villager_01_HannahReed"])
        self.assertEqual(why["Base_ProjectileSpawner"], "no render model")
        self.assertIn("no keen::RenderModel", why["Enemy_Broken"])
        self.assertIn("without a texture", why["Enemy_Wisp"])
        self.assertIn("nothing visible", why["Enemy_Gone"])
        self.assertEqual(why["Enemy_Skipped"], "on the skip list")
        self.assertEqual(rep["unposed"], ["Animal_Bind_Only"])
        self.assertEqual(rep["creatures"]["Enemy_Test_00"]["display"], "Test Wolf")
        self.assertEqual(rep["creatures"]["Enemy_Test_01"]["pose"], "anim-a0000001 (Alive/Idle)")
        self.assertEqual(rep["templates"], 47, "a name the survey lists twice counts once")
        pub = json.loads((self.out / "1287369/publish.json").read_text())
        self.assertEqual((sorted(pub["kinds"]), pub["kinds"]["creatures"]["count"]), (["creatures"], 41))
        self.assertIn("creatures: 41 portraits of 47 templates (6 missing", out)

    def test_batches_of_32_in_the_pack_style_from_the_game_and_the_scratch_cache_emptied_between(self):
        self.assertEqual(self.pack()[0], 0)
        runs = [json.loads(line) for line in self.log.read_text().splitlines()]
        # 44 to draw: 40 + the bind-only animal, the broken, the grey and the empty one
        self.assertEqual([r["items"] for r in runs], [32, 12])
        self.assertEqual([r["folders"] for r in runs], [0, 0], "each batch's folders are removed before the next")
        self.assertEqual({(r["game"], tuple(r["styles"])) for r in runs}, {(str(self.game), ("pack",))})

    def test_the_same_game_packs_to_the_same_bytes(self):
        self.assertEqual(self.pack()[0], 0)
        self.assertEqual(self.pack(self.tmp / "again")[0], 0)
        a = {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*") if p.is_file()}
        b = {p.relative_to(self.tmp / "again").as_posix(): p.read_bytes() for p in (self.tmp / "again").rglob("*") if p.is_file()}
        self.assertEqual(a, b)

    def test_refusals(self):
        code, _, err = run(["pack", "--kinds", "creatures", "--game", str(self.game), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--portraits", err)
        code, _, err = run(["pack", "--kinds", "creatures", "--game", str(self.tmp), "--portraits", str(self.renderer), "--out", str(self.out)])
        self.assertEqual(code, 2, "no enshrouded.kfc there")
        art = make_art(self.tmp / "art", build="1285601")
        code, _, err = run(["pack", "--kinds", "items,creatures", "--art", str(art), "--game", str(self.game), "--portraits", str(self.renderer),
                            "--creatures", str(self.survey), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("data build 1287369, the art 1285601", err)
        code, _, err = run(["pack", "--kinds", "items", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--art", err)
        self.assertEqual(run(["pack", "--kinds", "statues", "--art", str(art), "--out", str(self.out)])[0], 2)

    def test_the_sheet_shows_every_portrait_with_its_name_and_the_missing_with_why(self):
        self.assertEqual(self.pack()[0], 0)
        sheet = self.tmp / "review" / "sheet.html"
        code, out, err = run(["sheet", str(self.out / "1287369"), "--out", str(sheet)])
        self.assertEqual(code, 0, err)
        page = sheet.read_text(encoding="utf-8")
        m = self.manifest()
        for name, e in m["entries"].items():
            self.assertIn(f"<b>{name}</b>", page)
            for size in ("128", "64"):
                rel = re.search(rf'src="([^"]*{e["variants"][size]["sha256"]}\.webp)"', page).group(1)
                self.assertTrue((sheet.parent / rel).is_file(), rel)
        self.assertIn("Test Wolf", page)
        self.assertIn("<b>Enemy_Skipped</b> enemy: on the skip list", page)
        self.assertIn('class="c bind"', page, "the bind-pose portrait is marked")
        self.assertIn("41 portraits of 47 templates; 6 without one", page)

    def test_a_creatures_pack_uploads_like_the_others(self):
        self.assertEqual(self.pack()[0], 0)
        r2 = FakeR2()
        code, _, err = run(["upload", str(self.out / "1287369"), "--go"], r2)
        self.assertEqual(code, 0, err)
        puts = [k for m, k in r2.calls if m == "PUT"]
        self.assertEqual(puts[-2:], ["v1/creatures/1287369/manifest.json", "v1/creatures/builds.json"])
        self.assertTrue(all(k.startswith("blobs/") for k in puts[:-2]))
        b = json.loads(r2.objects["v1/creatures/builds.json"][0])
        self.assertEqual((b["kind"], b["latest"]), ("creatures", "1287369"))

    def test_the_real_survey_reads(self):
        rows = g.read_creature_catalog(HERE.parent.parent / "native/services/creatures/catalog_data.inc")
        self.assertEqual(len(rows), 705)
        modelled = [r for r in rows if r["model"] != g.ZERO_GUID]
        self.assertEqual(len(modelled), 659)
        kinds = {k: sum(r["kind"] == k for r in modelled) for k in ("enemy", "wildlife", "animal", "villager")}
        self.assertEqual(kinds, {"enemy": 540, "wildlife": 84, "animal": 9, "villager": 26})
        self.assertTrue(all(g.GAME_ID.match(r["name"]) for r in rows))
        with self.assertRaises(ValueError):
            (self.tmp / "bad.inc").write_text('{"a", "b"},\n')
            g.read_creature_catalog(self.tmp / "bad.inc")


def png_bytes(color: tuple[int, int, int, int], size=(96, 96)) -> bytes:
    from PIL import Image

    out = io.BytesIO()
    Image.new("RGBA", size, color).save(out, "PNG")
    return out.getvalue()


def make_map_data(root: Path) -> Path:
    pub = root / "map-public"
    for sub in ("lang", "find/spawns", "find/gather", "find/ore", "find/chests", "et/pins", "et/items", "items", "creatures"):
        (pub / sub).mkdir(parents=True)
    (pub / "lang/en.json").write_text(json.dumps({
        "Lobo": "Wolf",
        "Materiais e plantas": "Materials & Plants",
        "Armas": "Weapons",
        "Osso": "Bone",
        "Pele de Lobo": "Wolf Fur",
    }), encoding="utf-8")
    (pub / "find/index.json").write_text(json.dumps({
        "spawns": {
            "wolf": {"n": "Lobo", "c": 2, "boss": False, "img": "et/pins/creature-wolf.png"},
            "boss-wyvern": {"n": "Serpe", "en": "Fell Wispwyvern", "c": 1, "boss": True, "img": "creatures/fog.webp"},
        },
        "gather": {
            "flax": {"n": "Linho", "en": "Flax", "c": 2, "img": "et/pins/item-flax.png", "g": "Materiais e plantas"},
            "berries": {"n": "Berries", "c": 1, "img": "items/berries.png"},
        },
        "ore": {
            "copper-ore": {"n": "Minério de Cobre", "en": "Copper Ore", "c": 2, "img": "et/items/copper-ore.webp", "color": "#f39237", "order": 0, "more": False},
        },
        "chests": {
            "sword-a": {"n": "Espada A", "en": "Sword A", "c": 2, "img": "et/items/sword-a.webp", "g": "Armas"},
            "sword-b": {"n": "Espada B", "en": "Sword B", "c": 2, "img": "et/items/sword-b.webp", "g": "Armas"},
        },
    }), encoding="utf-8")
    # spawns + gather points (include edge coordinate clamping check)
    (pub / "find/spawns/wolf.json").write_text(json.dumps([[100.5, 200.25, 50.0], [1000.0, 2000.0, 75.0]]), encoding="utf-8")
    (pub / "find/spawns/boss-wyvern.json").write_text(json.dumps([[500.0, 600.0, 120.0]]), encoding="utf-8")
    (pub / "find/gather/flax.json").write_text(json.dumps([[10.0, 20.0], [-5.0, 20000.0]]), encoding="utf-8")
    (pub / "find/gather/berries.json").write_text(json.dumps([[300.0, 400.0]]), encoding="utf-8")
    # ore: [x, z, vol, surf_count, depth, y]
    (pub / "find/ore/copper-ore.json").write_text(json.dumps([[123.44, 456.78, 5000, 12, 0, 80.0], [200.0, 300.0, 900, 0, 18, 40.0]]), encoding="utf-8")
    # chests: [x, z, type, y, raw_x, raw_z, lv] — chest (10.0, 20.0) shared between sword-a and sword-b
    (pub / "find/chests/sword-a.json").write_text(json.dumps([
        [10.04, 20.04, "gold", 100.24, 10.04, 20.04, 25],
        [30.0, 40.0, "silver", None, 30.0, 40.0, 0],
        [10.01, 20.02, "gold", 100.24, 10.01, 20.02, 25],  # duplicate coord in same item
    ]), encoding="utf-8")
    (pub / "find/chests/sword-b.json").write_text(json.dumps([
        [50.0, 60.0, "wood", 55.5, 50.0, 60.0, 10],
        [10.02, 20.01, "gold", 100.24, 10.02, 20.01, 25],
    ]), encoding="utf-8")
    (pub / "drops.json").write_text(json.dumps({
        "items": {
            "Osso ": {"by": ["wolf"], "img": "et/items/bone.webp"},
            "Pele de Lobo": {"by": ["wolf", "boss-wyvern"], "img": None},
        }
    }), encoding="utf-8")
    # icon sources matching every img referenced above plus engine.ts's 3 chest pins
    (pub / "et/pins/chest-gold.png").write_bytes(png_bytes((230, 190, 40, 255), (96, 96)))
    (pub / "et/pins/chest-silver.png").write_bytes(png_bytes((190, 200, 210, 255), (96, 96)))
    (pub / "et/pins/chest-wood.png").write_bytes(png_bytes((140, 90, 40, 255), (96, 96)))
    (pub / "et/pins/creature-wolf.png").write_bytes(png_bytes((100, 100, 110, 255), (80, 60)))
    (pub / "et/pins/item-flax.png").write_bytes(png_bytes((70, 130, 220, 255), (32, 32)))  # smaller than 64: never upscaled
    (pub / "creatures/fog.webp").write_bytes(webp((60, 80, 140, 255), (64, 64)))
    (pub / "items/berries.png").write_bytes(png_bytes((180, 40, 80, 255), (72, 72)))
    (pub / "et/items/copper-ore.webp").write_bytes(webp((240, 140, 50, 255), (96, 96)))
    same_sword = webp((200, 200, 220, 255), (96, 96))
    (pub / "et/items/sword-a.webp").write_bytes(same_sword)
    (pub / "et/items/sword-b.webp").write_bytes(same_sword)  # duplicate pixels -> deduplicated blob
    (pub / "et/items/bone.webp").write_bytes(webp((240, 235, 220, 255), (48, 48)))
    return pub


class MapFinderTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-mf-"))
        self.map_data = make_map_data(self.tmp)
        self.out = self.tmp / "pack"

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def pack(self, out=None, *extra):
        return run(["pack", "--kinds", "map-finder", "--map-data", str(self.map_data), "--build", "1287369", "--out", str(out or self.out), *extra])

    def test_map_finder_packs_all_four_files_matching_engine_expectations(self):
        code, out, err = self.pack()
        self.assertEqual(code, 0, err)
        root = self.out / "1287369"
        m = json.loads((root / "bucket/v1/map-finder/1287369/manifest.json").read_text(encoding="utf-8"))
        self.assertEqual((m["kind"], m["build"], m["count"]), ("map-finder", "1287369", 4))
        self.assertEqual(sorted(m["entries"]), ["chests", "find", "ore", "pts"])
        self.assertEqual(m["entries"]["find"]["type"], "application/json; charset=utf-8")
        self.assertEqual(m["entries"]["chests"]["type"], "application/json; charset=utf-8")
        self.assertEqual(m["entries"]["ore"]["type"], "application/json; charset=utf-8")
        self.assertEqual(m["entries"]["pts"]["type"], "application/octet-stream")

        def blob_bytes(id_: str) -> bytes:
            e = m["entries"][id_]
            ext = e["file"].rsplit(".", 1)[1]
            data = (root / "bucket/blobs" / f"{e['sha256']}.{ext}").read_bytes()
            self.assertEqual((g.sha256_hex(data), len(data)), (e["sha256"], e["size"]))
            return data

        find = json.loads(blob_bytes("find"))
        chests = json.loads(blob_bytes("chests"))
        ore = json.loads(blob_bytes("ore"))
        pts_raw = blob_bytes("pts")

        # find.json schema & translations & icon name mapping
        self.assertEqual(find["spawns"]["wolf"]["n"], "Wolf")
        self.assertEqual((find["spawns"]["wolf"]["boss"], find["spawns"]["wolf"]["img"]), (False, "p-creature-wolf.webp"))
        self.assertEqual((find["spawns"]["boss-wyvern"]["boss"], find["spawns"]["boss-wyvern"]["img"]), (True, "x-fog.webp"))
        self.assertEqual((find["gather"]["flax"]["g"], find["gather"]["flax"]["img"]), ("Materials & Plants", "p-item-flax.webp"))
        self.assertEqual((find["gather"]["berries"]["g"], find["gather"]["berries"]["img"]), ("Other", "j-berries.webp"))
        self.assertEqual(find["ore"]["copper-ore"], {
            "n": "Copper Ore", "c": 2, "img": "i-copper-ore.webp", "color": "#f39237", "order": 0, "more": False,
        })
        self.assertEqual(find["drops"]["Bone"], {"by": ["wolf"], "img": "i-bone.webp"})
        self.assertEqual(find["drops"]["Wolf Fur"], {"by": ["wolf", "boss-wyvern"], "img": None})

        # pts.bin: exact Uint16 LE pairs matching every o:[offset, count] slice in find.json
        total_pairs = sum(e["o"][1] for sec in ("spawns", "gather") for e in find[sec].values())
        self.assertEqual(total_pairs, 6)
        self.assertEqual(len(pts_raw), total_pairs * 4)
        vals = g.struct.unpack(f"<{total_pairs * 2}H", pts_raw)
        o_w, n_w = find["spawns"]["wolf"]["o"]
        self.assertEqual((n_w, vals[2 * o_w : 2 * (o_w + n_w)]), (2, (round(100.5 * 6), round(200.25 * 6), 6000, 12000)))
        o_f, n_f = find["gather"]["flax"]["o"]
        self.assertEqual((n_f, vals[2 * o_f : 2 * (o_f + n_f)]), (2, (60, 120, 0, 65535)))

        # ore.json: [x, z, vol, surface_bool_int, depth]
        self.assertEqual(ore["copper-ore"], [[123.4, 456.8, 5000, 1, 0], [200.0, 300.0, 900, 0, 18]])

        # chests.json: deduplicated table + delta-coded indices matching engine.ts decode
        self.assertEqual(len(chests["chests"]), 3)
        self.assertEqual(chests["chests"][0], [10.0, 20.0, 100.2, 1, 25])
        self.assertEqual(chests["chests"][1], [30.0, 40.0, None, 2, 0])
        self.assertEqual(chests["chests"][2], [50.0, 60.0, 55.5, 3, 10])
        for slug, expected in (("sword-a", [0, 1]), ("sword-b", [0, 2])):
            dec = list(chests["items"][slug])
            for i in range(1, len(dec)):
                dec[i] += dec[i - 1]
            self.assertEqual(dec, expected)
            self.assertEqual(find["chests"][slug]["c"], len(expected))
            self.assertEqual(find["chests"][slug]["g"], "Weapons")

        pub = json.loads((root / "publish.json").read_text())
        self.assertEqual((sorted(pub["kinds"]), pub["kinds"]["map-finder"]["count"]), (["map-finder"], 4))
        self.assertIn("map-finder: 4 files", out)

    def test_the_same_map_data_packs_to_the_same_bytes(self):
        self.assertEqual(self.pack()[0], 0)
        self.assertEqual(self.pack(self.tmp / "again")[0], 0)
        a = {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*") if p.is_file()}
        b = {p.relative_to(self.tmp / "again").as_posix(): p.read_bytes() for p in (self.tmp / "again").rglob("*") if p.is_file()}
        self.assertEqual(a, b)

    def test_map_finder_refusals(self):
        code, _, err = run(["pack", "--kinds", "map-finder", "--build", "1287369", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--map-data", err)
        code, _, err = run(["pack", "--kinds", "map-finder", "--map-data", str(self.tmp), "--build", "1287369", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--map-data", err)
        code, _, err = run(["pack", "--kinds", "map-finder", "--map-data", str(self.map_data), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--build", err)
        code, _, err = run(["pack", "--kinds", "map-finder", "--map-data", str(self.map_data), "--build", "abc", "--out", str(self.out)])
        self.assertEqual(code, 2)
        art = make_art(self.tmp, build="1285601")
        # the finder's kinds never ride along with the game's (their build, source and time are their own)
        code, _, err = run(["pack", "--kinds", "items,map-finder", "--art", str(art), "--map-data", str(self.map_data), "--build", "1285601", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("packed on their own", err)
        # --build never names the build of the game's own art
        code, _, err = run(["pack", "--kinds", "items", "--art", str(art), "--build", "1287369", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("--build is for the map-finder kinds only", err)
        # nor does the game's art or folder give the finder its build, time or game info
        code, _, err = run(["pack", "--kinds", "map-finder", "--art", str(art), "--map-data", str(self.map_data), "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("leave out --art", err)
        code, _, err = run(["pack", "--kinds", "map-finder-icons", "--game", str(self.tmp), "--map-data", str(self.map_data), "--build", "1287369", "--out", str(self.out)])
        self.assertEqual(code, 2)
        self.assertIn("leave out --game", err)
        self.assertFalse(self.out.exists() and any(self.out.iterdir()))

    def test_map_finder_time_from_source_date_epoch(self):
        # the same data in two checkouts (different mtimes) packs to the same manifest with SOURCE_DATE_EPOCH
        old = os.environ.get("SOURCE_DATE_EPOCH")
        os.environ["SOURCE_DATE_EPOCH"] = "1792955918"
        try:
            self.assertEqual(self.pack()[0], 0)
            os.utime(self.map_data / "find" / "index.json", (0, 0))
            self.assertEqual(self.pack(self.tmp / "again")[0], 0)
            os.environ["SOURCE_DATE_EPOCH"] = "soon"
            code, _, err = self.pack(self.tmp / "bad")
            self.assertEqual(code, 2)
            self.assertIn("SOURCE_DATE_EPOCH", err)
        finally:
            if old is None:
                os.environ.pop("SOURCE_DATE_EPOCH", None)
            else:
                os.environ["SOURCE_DATE_EPOCH"] = old
        man = lambda root: (root / "1287369/bucket/v1/map-finder/1287369/manifest.json").read_bytes()
        self.assertEqual(man(self.out), man(self.tmp / "again"))
        self.assertEqual(json.loads(man(self.out))["generated"], "2026-10-25T19:18:38Z")

    def test_two_drops_with_one_english_name_are_refused(self):
        drops = json.loads((self.map_data / "drops.json").read_text(encoding="utf-8"))
        first = next(iter(drops["items"]))
        drops["items"][first + " "] = drops["items"][first]
        (self.map_data / "drops.json").write_text(json.dumps(drops), encoding="utf-8")
        with self.assertRaises(ValueError):
            g.pack_map_finder(g.Pack(self.tmp / "p" / "1287369", "1287369"), self.map_data, "2026-01-01T00:00:00Z", {})

    def test_map_finder_pack_uploads_both_json_and_bin_and_verifies(self):
        self.assertEqual(self.pack()[0], 0)
        root = self.out / "1287369"
        r2 = FakeR2()
        self.assertEqual(run(["upload", str(root), "--check"], r2)[0], 0)
        self.assertFalse([c for c in r2.calls if c[0] == "PUT"])
        code, _, err = run(["upload", str(root), "--go"], r2)
        self.assertEqual(code, 0, err)
        puts = [k for m, k in r2.calls if m == "PUT"]
        self.assertEqual(puts[-2:], ["v1/map-finder/1287369/manifest.json", "v1/map-finder/builds.json"])
        self.assertTrue(all(k.startswith("blobs/") for k in puts[:-2]))
        bin_keys = [k for k in puts[:-2] if k.endswith(".bin")]
        json_keys = [k for k in puts[:-2] if k.endswith(".json")]
        self.assertEqual((len(bin_keys), len(json_keys)), (1, 3))
        self.assertEqual(r2.content_types[bin_keys[0]], "application/octet-stream")
        for jk in json_keys:
            self.assertEqual(r2.content_types[jk], "application/json; charset=utf-8")
        b = json.loads(r2.objects["v1/map-finder/builds.json"][0])
        self.assertEqual((b["kind"], b["latest"]), ("map-finder", "1287369"))

        # corrupt .bin blob must be refused before any R2 call
        bad_bin = next((root / "bucket/blobs").glob("*.bin"))
        bad_bin.write_bytes(bad_bin.read_bytes() + b"\x00")
        r2_bad = FakeR2()
        code, _, err = run(["upload", str(root), "--go"], r2_bad)
        self.assertEqual(code, 2)
        self.assertIn("not its content's sha256", err)
        self.assertEqual(r2_bad.calls, [])

    def test_map_finder_icons_packs_every_finder_and_chest_icon_at_expected_sizes(self):
        code, out, err = run([
            "pack", "--kinds", "map-finder,map-finder-icons",
            "--map-data", str(self.map_data), "--build", "1287369",
            "--out", str(self.out), "--jobs", "2",
        ])
        self.assertEqual(code, 0, err)
        root = self.out / "1287369"
        mf_man = json.loads((root / "bucket/v1/map-finder/1287369/manifest.json").read_text(encoding="utf-8"))
        find = json.loads((root / "bucket/blobs" / f"{mf_man['entries']['find']['sha256']}.json").read_text(encoding="utf-8"))
        m = json.loads((root / "bucket/v1/map-finder-icons/1287369/manifest.json").read_text(encoding="utf-8"))
        self.assertEqual((m["kind"], m["build"], m["missing"]), ("map-finder-icons", "1287369", []))

        # 100% coverage of every img in find.json + engine.ts chest pins
        wanted = {"p-chest-gold.webp", "p-chest-silver.webp", "p-chest-wood.webp"}
        for sec in ("spawns", "gather", "ore", "chests", "drops"):
            for e in find[sec].values():
                if e.get("img"):
                    wanted.add(e["img"])
        got = {e["file"] for e in m["entries"].values()}
        self.assertEqual(wanted - got, set())
        self.assertEqual(len(m["entries"]), 11)

        # Verify downscaling rules: 64 px for et/pins (no upscale), 48 px for et/items, items, creatures
        self.assertEqual((m["entries"]["p-chest-gold"]["w"], m["entries"]["p-chest-gold"]["h"]), (64, 64))
        self.assertEqual((m["entries"]["p-creature-wolf"]["w"], m["entries"]["p-creature-wolf"]["h"]), (64, 48))
        self.assertEqual((m["entries"]["p-item-flax"]["w"], m["entries"]["p-item-flax"]["h"]), (32, 32))
        self.assertEqual((m["entries"]["i-copper-ore"]["w"], m["entries"]["i-copper-ore"]["h"]), (48, 48))
        self.assertEqual((m["entries"]["j-berries"]["w"], m["entries"]["j-berries"]["h"]), (48, 48))
        self.assertEqual((m["entries"]["x-fog"]["w"], m["entries"]["x-fog"]["h"]), (48, 48))
        # Deduplication: sword-a and sword-b share one blob
        self.assertEqual(m["entries"]["i-sword-a"]["sha256"], m["entries"]["i-sword-b"]["sha256"])

        for stem, e in m["entries"].items():
            blob = (root / "bucket/blobs" / f"{e['sha256']}.webp").read_bytes()
            self.assertEqual((g.sha256_hex(blob), len(blob), g.webp_size(blob)), (e["sha256"], e["size"], (e["w"], e["h"])))
            self.assertEqual(e["type"], "image/webp")
        self.assertIn("map-finder-icons: 11 icons", out)

    def test_the_same_map_finder_icons_packs_to_the_same_bytes(self):
        args = ["pack", "--kinds", "map-finder-icons", "--map-data", str(self.map_data), "--build", "1287369", "--jobs", "2"]
        self.assertEqual(run([*args, "--out", str(self.out)])[0], 0)
        self.assertEqual(run([*args, "--out", str(self.tmp / "again")])[0], 0)
        a = {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*") if p.is_file()}
        b = {p.relative_to(self.tmp / "again").as_posix(): p.read_bytes() for p in (self.tmp / "again").rglob("*") if p.is_file()}
        self.assertEqual(a, b)

    def test_map_finder_icons_upload_and_missing_source_refusal(self):
        code, _, err = run([
            "pack", "--kinds", "map-finder-icons", "--map-data", str(self.map_data),
            "--build", "1287369", "--out", str(self.out), "--jobs", "1",
        ])
        self.assertEqual(code, 0, err)
        root = self.out / "1287369"
        r2 = FakeR2()
        self.assertEqual(run(["upload", str(root), "--check"], r2)[0], 0)
        self.assertFalse([c for c in r2.calls if c[0] == "PUT"])
        self.assertEqual(run(["upload", str(root), "--go"], r2)[0], 0)
        puts = [k for m, k in r2.calls if m == "PUT"]
        self.assertEqual(puts[-2:], ["v1/map-finder-icons/1287369/manifest.json", "v1/map-finder-icons/builds.json"])
        self.assertTrue(all(k.startswith("blobs/") and k.endswith(".webp") for k in puts[:-2]))
        for k in puts[:-2]:
            self.assertEqual(r2.content_types[k], "image/webp")
        b = json.loads(r2.objects["v1/map-finder-icons/builds.json"][0])
        self.assertEqual((b["kind"], b["latest"]), ("map-finder-icons", "1287369"))

        # missing source icon on disk must fail cleanly with code 2
        (self.map_data / "et/pins/chest-gold.png").unlink()
        code, _, err = run([
            "pack", "--kinds", "map-finder-icons", "--map-data", str(self.map_data),
            "--build", "1287369", "--out", str(self.tmp / "missing-out"), "--jobs", "1",
        ])
        self.assertEqual(code, 2)
        self.assertIn("missing", err)


class UploadTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-up-"))
        art, cat = make_art(self.tmp), make_catalog(self.tmp)
        self.assertEqual(run(["pack", "--art", str(art), "--catalog", str(cat), "--out", str(self.tmp / "pack")])[0], 0)
        self.root = self.tmp / "pack" / "1287369"

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_dry_run_asks_nothing(self):
        r2 = FakeR2()
        code, out, _ = run(["upload", str(self.root)], r2)
        self.assertEqual(code, 0)
        self.assertEqual(r2.calls, [])
        self.assertIn("dry run", out)

    def test_upload_blobs_then_manifests_then_builds_and_again_is_a_no_op(self):
        r2 = FakeR2()
        self.assertEqual(run(["upload", str(self.root), "--check"], r2)[0], 0)
        self.assertFalse([c for c in r2.calls if c[0] == "PUT"])
        code, out, err = run(["upload", str(self.root), "--go"], r2)
        self.assertEqual(code, 0, err)
        puts = [k for m, k in r2.calls if m == "PUT"]
        first_manifest = next(i for i, k in enumerate(puts) if k.endswith("manifest.json"))
        self.assertTrue(all(k.startswith("blobs/") for k in puts[:first_manifest]))
        self.assertEqual(puts[-2:], ["v1/items/builds.json", "v1/names/builds.json"])
        b = json.loads(r2.objects["v1/items/builds.json"][0])
        self.assertEqual((b["latest"], [x["build"] for x in b["builds"]]), ("1287369", ["1287369"]))
        r2.calls.clear()
        self.assertEqual(run(["upload", str(self.root), "--go"], r2)[0], 0)
        self.assertEqual([k for m, k in r2.calls if m == "PUT"], ["v1/items/builds.json", "v1/names/builds.json"])

    def test_an_immutable_path_with_other_content_stops_everything(self):
        r2 = FakeR2()
        r2.objects["v1/items/1287369/manifest.json"] = (b"{}", g.sha256_hex(b"{}"))
        code, _, err = run(["upload", str(self.root), "--go"], r2)
        self.assertEqual(code, 3)
        self.assertIn("refused: v1/items/1287369/manifest.json", err)
        self.assertFalse([c for c in r2.calls if c[0] == "PUT"])

    def test_concurrent_manifest_creation_preserves_the_first_writer(self):
        key = "v1/items/1287369/manifest.json"
        class RacingR2(FakeR2):
            def put(self, path, data, content_type, **conditions):
                if path == key:
                    self.objects[path] = (b"other", g.sha256_hex(b"other"))
                return super().put(path, data, content_type, **conditions)
        r2 = RacingR2()
        code, _, _ = run(["upload", str(self.root), "--go"], r2)
        self.assertEqual(code, 3)
        self.assertEqual(r2.objects[key][0], b"other")
        self.assertNotIn("v1/items/builds.json", r2.objects)

    def test_concurrent_index_update_preserves_both_builds(self):
        key = "v1/items/builds.json"
        class RacingR2(FakeR2):
            def put(self, path, data, content_type, **conditions):
                if path == key and key not in self.objects:
                    other = g.canon_json(g.merge_builds(None, "items", {"build": "123"}))
                    self.objects[path] = (other, g.sha256_hex(other))
                return super().put(path, data, content_type, **conditions)
        r2 = RacingR2()
        self.assertEqual(run(["upload", str(self.root), "--go"], r2)[0], 0)
        self.assertEqual([b["build"] for b in json.loads(r2.objects[key][0])["builds"]], ["123", "1287369"])

    def test_publish_record_matches_the_manifest_build(self):
        p = self.root / "publish.json"
        doc = json.loads(p.read_bytes())
        doc["kinds"]["items"]["build"] = "123"
        p.write_bytes(g.canon_json(doc))
        self.refused_before_any_call("publish.json")

    def refused_before_any_call(self, why: str):
        r2 = FakeR2()
        code, _, err = run(["upload", str(self.root), "--go"], r2)
        self.assertEqual(code, 2, err)
        self.assertIn(why, err)
        self.assertEqual(r2.calls, [])
        # the dry run checks the pack too
        self.assertEqual(run(["upload", str(self.root)], FakeR2())[0], 2)

    def test_a_blob_whose_content_is_not_its_name_is_refused(self):
        blob = next((self.root / "bucket/blobs").glob("*.webp"))
        blob.write_bytes(blob.read_bytes() + b"x")
        self.refused_before_any_call(f"blobs/{blob.name} is not its content's sha256")

    def test_a_manifest_naming_a_blob_the_pack_lacks_is_refused(self):
        m = json.loads((self.root / "bucket/v1/items/1287369/manifest.json").read_text())
        sha = m["entries"]["Material_T2_Ore_Copper"]["sha256"]
        (self.root / "bucket" / f"blobs/{sha}.webp").unlink()
        self.refused_before_any_call(f"v1/items/1287369/manifest.json: Material_T2_Ore_Copper names blobs/{sha}.webp")

    def test_a_manifest_of_another_build_is_refused(self):
        p = self.root / "bucket/v1/items/1287369/manifest.json"
        p.write_text(p.read_text().replace('"build":"1287369"', '"build":"1"', 1))
        self.refused_before_any_call("v1/items/1287369/manifest.json is not items build 1287369")

    def test_only_keys_this_tool_writes(self):
        (self.root / "bucket/blobs/not-a-hash.webp").write_bytes(b"x")
        self.refused_before_any_call("blobs/not-a-hash.webp: not a key this tool writes")

    def test_builds_merge_keeps_older_builds_and_latest_is_the_highest(self):
        cur = json.dumps({"format": 1, "kind": "items", "latest": "1290000", "builds": [{"build": "1290000"}, {"build": "1285601"}]}).encode()
        doc = g.merge_builds(cur, "items", {"build": "1287369", "count": 3})
        self.assertEqual([b["build"] for b in doc["builds"]], ["1285601", "1287369", "1290000"])
        self.assertEqual(doc["latest"], "1290000")
        with self.assertRaises(SystemExit):
            g.merge_builds(b'{"format": 2}', "items", {"build": "1"})


class CredentialTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="gameart-cdn-cred-"))
        self.file = self.tmp / "kiln-gameart-r2.env"
        self.file.write_text("CF_R2_TOKEN_ID=abc123\nCF_R2_TOKEN=the-token-value\nR2_ACCOUNT_ID=" + "0" * 32 + "\n")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def args(self):
        return g.argparse.Namespace(token_file=str(self.file), account=None)

    @unittest.skipUnless(g.os.name == "posix", "file modes")
    def test_a_token_file_others_can_read_is_refused_without_showing_it(self):
        self.file.chmod(0o644)
        with self.assertRaises(SystemExit) as e:
            g.credentials(self.args())
        self.assertIn("chmod 600", str(e.exception.code))
        self.assertNotIn("the-token-value", str(e.exception.code))

    def test_the_token_files_id_and_the_sha256_of_its_value(self):
        self.file.chmod(0o600)
        account, access, secret = g.credentials(self.args())
        self.assertEqual((account, access, secret), ("0" * 32, "abc123", g.sha256_hex(b"the-token-value")))


class SigV4Tests(unittest.TestCase):
    def test_aws_documentation_example_iam(self):
        # docs.aws.amazon.com, "Examples of the complete Signature Version 4 signing process" (IAM ListUsers)
        h = g.sigv4_headers("GET", "https://iam.amazonaws.com/?Action=ListUsers&Version=2010-05-08",
                            {"Content-Type": "application/x-www-form-urlencoded; charset=utf-8"}, g.sha256_hex(b""),
                            "AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", "us-east-1", "iam",
                            dt.datetime(2015, 8, 30, 12, 36, 0, tzinfo=dt.timezone.utc), content_sha_header=False)
        self.assertEqual(h["Authorization"], "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/iam/aws4_request, "
                         "SignedHeaders=content-type;host;x-amz-date, Signature=5d672d79c15b13162d9279b0855cfba6789a8edb4c82c400e06b5924a6f2b5d7")

    def test_aws_documentation_example_s3_get_object(self):
        # the S3 API reference, "Signature Calculations for the Authorization Header", Example: GET Object.
        # AWS's published example access key id, split so release.py's secret scan does not take it for a real key.
        h = g.sigv4_headers("GET", "https://examplebucket.s3.amazonaws.com/test.txt", {"Range": "bytes=0-9"}, g.sha256_hex(b""),
                            "AKIA" + "IOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1", "s3",
                            dt.datetime(2013, 5, 24, 0, 0, 0, tzinfo=dt.timezone.utc))
        self.assertTrue(h["Authorization"].endswith("SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, "
                                                    "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41"), h["Authorization"])

    def test_keys_are_encoded_and_the_secret_is_never_shown(self):
        seen = {}

        def opener(req, timeout):
            seen["url"], seen["auth"] = req.full_url, req.headers.get("Authorization")
            raise g.urllib.error.HTTPError(req.full_url, 404, "nf", {}, None)

        r2 = g.R2("https://acc.r2.cloudflarestorage.com", "kiln-gameart", "AKID", "SECRET-VALUE", opener)
        self.assertIsNone(r2.head("v1/items/1/Item@48.webp"))
        self.assertEqual(seen["url"], "https://acc.r2.cloudflarestorage.com/kiln-gameart/v1/items/1/Item%4048.webp")
        self.assertIn("Credential=AKID/", seen["auth"])
        self.assertNotIn("SECRET", repr(r2) + seen["auth"])


if __name__ == "__main__":
    unittest.main()
