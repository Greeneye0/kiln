#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""players.preferred_altar (dev.33 api-movement Q2): the world's preferred spawn altar.

    python3 -I native/services/players/tests/respawn_choice_sigdb_test.py [--server <server.exe> --client <client.exe>]

Offline (always): the committed reflection and program dumps for each pinned build, including Hotfix 9,
agree with the evidence in docs/kiln/services/villager-walk-and-travel.md:
  1. FlameAltarActionType.SetAsPreferredSpawnAltar is 3; BaseIdComponent.baseId is a 16-byte BaseId at offset 0;
     PlayerSpawnPoint.target is one byte of PlayerSpawnType with Base = 2; ClientBaseIdComponent has isPreferredSpawnAltar.
  2. base_player_action writes DynamicServerProgress (other_write_unser) and the ServerProgressSystem; server_progress reads
     DynamicServerProgress; home_base reads the ServerProgressSystem and writes ClientBaseIdComponent.
  3. Both fragments parse, the client one extends the server one, and the feature names the write site.
With static copies of both executables (never launched): @players/PreferredSpawnAltarWrite resolves exactly once on each,
captures size 16 and entity offset 16, and stops resolving when the written size, the zero offset (xor edx,edx) or the
accessor (the second other_write_unser slot, [rbp+0x20]) is changed in memory.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

SITE = "@players/PreferredSpawnAltarWrite"
FEATURE = "players.preferred_altar"
# Steam build and measured write RVA for each executable. The RVA is evidence only.
PINNED = {
    "server": {
        "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (27235125, 0xC2648),
        "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": (27410843, 0xC2698),
    },
    "client": {
        "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (27234833, 0x2D7CF8),
        "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (27410447, 0x2D7CF8),
    },
}
BUILDS = [(side, sha) for side, entries in PINNED.items() for sha in entries]
CONSTANTS = {"players/progress.preferred_base.size": 16, "players/progress.entity": 16}


def field(t, name):
    return next(f for f in t["fields"] if f["name"] == name)


class OfflineRecords(unittest.TestCase):
    def record(self, kind, side, sha):
        data = json.loads((ROOT / "sigdb" / kind / side / (sha + ".json")).read_text())
        self.assertEqual((data["side"], data["exe_sha256"]), (side, sha))
        return data[kind]

    def test_types(self):
        for side, sha in BUILDS:
            with self.subTest(side=side, build=PINNED[side][sha][0]):
                ty = {t["qualifiedName"]: t for t in self.record("types", side, sha)}
                kinds = {v["name"]: v["value"] for v in ty["keen::ecs::FlameAltarActionType"]["values"]}
                self.assertEqual(kinds["SetAsPreferredSpawnAltar"], 3)
                base = ty["keen::ecs::BaseIdComponent"]
                self.assertEqual((field(base, "baseId")["offset"], field(base, "baseId")["type"]), (0, "keen::BaseId"))
                self.assertEqual(ty["keen::BaseId"]["size"], 16)
                spawn = ty["keen::ecs::PlayerSpawnPoint"]
                self.assertEqual(field(spawn, "target"), {"name": "target", "offset": 0, "type": "keen::ecs::PlayerSpawnType"})
                spawn_types = {v["name"]: v["value"] for v in ty["keen::ecs::PlayerSpawnType"]["values"]}
                self.assertEqual(spawn_types["Base"], 2)
                self.assertEqual(ty["keen::ecs::PlayerSpawnType"]["size"], 1)
                self.assertIn("isPreferredSpawnAltar", [f["name"] for f in ty["keen::ecs::ClientBaseIdComponent"]["fields"]])
                self.assertNotIn("keen::ecs::DynamicServerProgress", ty, "a reflected layout would replace the static evidence")

    def test_programs(self):
        for side, sha in BUILDS:
            with self.subTest(side=side, build=PINNED[side][sha][0]):
                pr = {p["name"]: p for p in self.record("programs", side, sha)}
                bpa = pr["base_player_action"]["lists"]
                self.assertEqual(bpa["other_write_unser"], ["BaseIdComponent", "DynamicServerProgress"])
                self.assertIn("ecs::ServerProgressSystem", bpa["sys_write"])
                self.assertIn("PlayerInput", bpa["read"])
                self.assertIn("DynamicServerProgress", pr["server_progress"]["lists"]["read"])
                home = pr["home_base"]["lists"]
                self.assertIn("ClientBaseIdComponent", home["write"])
                self.assertIn("ecs::ServerProgressSystem", home["sys_read"])
                # the per-character record is a different path: proximity, not the altar menu
                self.assertEqual(pr["player_update_important_locations"]["lists"]["events_out"], ["PlayerSpawnInfoChangeEvent"])

    def test_fragments(self):
        server = json.loads((ROOT / "sigdb/symbols/server.d/respawn-choice.json").read_text())
        client = json.loads((ROOT / "sigdb/symbols/client.d/respawn-choice.json").read_text())
        self.assertEqual(client["extends"], "server.d/respawn-choice.json")
        for doc, side in ((server, "server"), (client, "client")):
            feat = doc["features"][FEATURE]
            self.assertEqual(feat["symbols"], [SITE])
            q = feat["qualification"]
            self.assertEqual((q["side"], q["level"]), (side, "static"))
            self.assertCountEqual(feat["constants"], CONSTANTS)
            self.assertEqual(q["builds"], [
                {"exe_sha256": sha, "steam_build": build, "constants": CONSTANTS}
                for sha, (build, _) in PINNED[side].items()
            ])
        self.assertEqual(server["constants"], {"players/progress.preferred_base.size": {"value": 16},
                                               "players/progress.entity": {"value": 16}})
        from sigdb_check import parse  # noqa: E402
        parse(server["symbols"][SITE]["find"][0]["pattern"])


def pattern_offset(pattern, needle):
    """Byte offset of the literal byte run `needle` in a sigdb pattern ({name:d32} holes count 4 bytes, :d8 one)."""
    cells = []
    for token in pattern.split():
        if token.startswith("{"):
            cells.extend([None] * (4 if token.endswith(":d32}") else 1))
        else:
            cells.append(None if token == "??" else int(token, 16))
    want = list(needle)
    hits = [i for i in range(len(cells) - len(want) + 1) if cells[i:i + len(want)] == want]
    assert len(hits) == 1, (needle.hex(), hits)
    return hits[0]


def changed(image, edits):
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def exe_cases(side, path):
    class Exe(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            from defs import Tree  # noqa: E402
            from peimg import Image  # noqa: E402
            from sigdb_check import Resolver  # noqa: E402
            with open(path, "rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            cls.Resolver = Resolver
            cls.image = Image(path)
            tree = Tree(ROOT / "sigdb" / "symbols" / (side + ".json"))
            cls.problems = tree.problems
            cls.doc = {
                "symbols": {n: d for n, d in tree.doc["symbols"].items() if n == SITE},
                "constants": {n: d for n, d in tree.doc.get("constants", {}).items() if n.startswith("players/progress.")},
                "features": {n: d for n, d in tree.doc["features"].items() if n == FEATURE},
            }
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            # a probe symbol ("@") resolves without an address: find the one hit here
            from sigdb_check import parse  # noqa: E402
            lo, hi = cls.image.text_va, cls.image.text_va + len(cls.image.text)
            cls.hits = Resolver(cls.image, {}).scan(parse(cls.doc["symbols"][SITE]["find"][0]["pattern"])[0], lo, hi)

        def test_pinned(self):
            self.assertIn(self.sha, PINNED[side])
            self.assertFalse(self.problems, self.problems)
            build, rva = PINNED[side][self.sha]
            self.assertEqual(self.hits, [rva])
            gate = self.doc["features"][FEATURE]["qualification"]
            self.assertIn({"exe_sha256": self.sha, "steam_build": build, "constants": CONSTANTS}, gate["builds"])
            print(f"PINNED {side} {build} {self.sha}", flush=True)

        def test_resolves_once(self):
            site = self.symbols.get(SITE, {})
            self.assertTrue(site.get("ok"), f"{side}: {site}")
            self.assertTrue(self.features.get(FEATURE), self.features)
            got = {k: (v.get("value") if isinstance(v, dict) else v) for k, v in self.constants.items()}
            self.assertEqual(got.get("players/progress.preferred_base.size"), 16, got)
            self.assertEqual(got.get("players/progress.entity"), 16, got)
            self.assertEqual(len(self.hits), 1, [hex(h) for h in self.hits])
            print(f"RESOLVED {side}: {SITE} at {self.hits[0]:#x}", flush=True)

        def mutated(self, old, new, literal=None, constant=None):
            pattern = self.doc["symbols"][SITE]["find"][0]["pattern"]
            self.assertEqual(len(self.hits), 1)
            at = self.hits[0] + pattern_offset(pattern, old if literal is None else old[:literal])
            self.assertEqual(self.image.img[at:at + len(old)], old)
            symbols, constants, features = self.Resolver(changed(self.image, [(at, new)]), self.doc).run()
            if constant is None:
                self.assertFalse(symbols.get(SITE, {}).get("ok"), symbols.get(SITE))
            else:
                # a fixed constant: the core's matcher rejects the hit (sigdb.cpp), this mirror fails the constant
                self.assertFalse(constants[constant]["ok"], constants[constant])
            self.assertFalse(features.get(FEATURE), features)

        def test_size_changed(self):
            self.mutated(bytes([0x41, 0xB8, 0x10, 0, 0, 0]), bytes([0x41, 0xB8, 0x08, 0, 0, 0]), literal=2,
                         constant="players/progress.preferred_base.size")

        def test_entity_field_changed(self):
            self.mutated(bytes([0x8B, 0x48, 0x10]), bytes([0x8B, 0x48, 0x18]), literal=2, constant="players/progress.entity")

        def test_offset_changed(self):
            self.mutated(bytes([0x33, 0xD2]), bytes([0xB2, 0x10]))  # mov dl,0x10: a nonzero field offset

        def test_accessor_changed(self):
            # [rbp+0x20] is other_write_unser's second slot (DynamicServerProgress); [rbp+0x18] would be BaseIdComponent's
            self.mutated(bytes([0x48, 0x8B, 0x45, 0x20]), bytes([0x48, 0x8B, 0x45, 0x18]))

        def test_offsets(self):
            pattern = self.doc["symbols"][SITE]["find"][0]["pattern"]
            self.assertEqual([pattern_offset(pattern, bytes(b)) for b in ([0x33, 0xD2], [0x41, 0xB8], [0x8B, 0x48], [0x48, 0x8B, 0x45, 0x20])],
                             [0x48, 0x4A, 0x50, 0x53])

    Exe.__name__ = f"Exe_{side}"
    return Exe


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--server")
    ap.add_argument("--client")
    args, rest = ap.parse_known_args()
    suite = unittest.TestSuite()
    loader = unittest.TestLoader()
    suite.addTests(loader.loadTestsFromTestCase(OfflineRecords))
    for side, path in (("server", args.server), ("client", args.client)):
        if path:
            suite.addTests(loader.loadTestsFromTestCase(exe_cases(side, path)))
        else:
            print(f"SKIP {side} executable checks: no static copy given ({path})", flush=True)
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    print(f"respawn_choice_sigdb: {result.testsRun} run, {len(result.failures) + len(result.errors)} failed, "
          f"{len(result.skipped)} skipped", flush=True)
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
