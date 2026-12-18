#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static anchors of the game's character creator, barber and barber change (sigdb character-editor.json, both sides).

    python3 -I native/services/characters/tests/character_editor_sigdb_test.py [--client <exe> ...] [--server <exe> ...]

docs/re/character-editor-creator.md holds the evidence. Offline (always): the committed reflection and program records of
every measured build agree with the layouts the anchors rely on (CharacterSetup, ChangeCustomizationAction, its place in
ClientPlayerInputData and ServerConsumedPlayerInput, ChangeCustomizationEvent) and with inventory_actions' lists; both
fragments parse, the client one extends the server one, and each feature's qualification names exactly the builds where
all its names resolve.
With static copies of the executables (default: every build under /mnt/Dongus/kiln-wave/sfi/out/binaries; never
launched, nothing written): every name resolves once at the pinned RVA on the builds that list it and not on the others
(26430625 and 26430253 lack most of them: the anchors are off there), the fixed constants hold, the features come out as
qualified, and a changed byte in the command tag, the preset stride, the consumed-version offset, the barber state size or
the shown draft's offset turns its feature off. Requires Capstone only through tools/sigport.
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

FRAGMENT = "character-editor.json"
BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
SHA = {
    ("client", 26430625): "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77",
    ("client", 27054636): "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c",
    ("client", 27063612): "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
    ("client", 27093864): "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33",
    ("client", 27234833): "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6",
    ("client", 27410447): "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",
    ("server", 26430253): "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
    ("server", 27054986): "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",
    ("server", 27094742): "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956",
    ("server", 27235125): "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3",
    ("server", 27410843): "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427",
}
# Measured RVA of every unscoped name on each build (evidence; a name missing here must not resolve there).
PINNED = {
    ("server", 26430253): {"characters/ChangeCustomizationApply": 0x1a02f0, "characters/CustomizationUnlockLookup": 0x935f20},
    ("server", 27054986): {"characters/ChangeCustomizationApply": 0x1a3570, "characters/CustomizationUnlockLookup": 0x947220, "@characters/ChangeCustomizationConsume": 0x1aa34a},
    ("server", 27094742): {"characters/ChangeCustomizationApply": 0x1a3570, "characters/CustomizationUnlockLookup": 0x9477b0, "@characters/ChangeCustomizationConsume": 0x1aa34a},
    ("server", 27235125): {"characters/ChangeCustomizationApply": 0x1a3560, "characters/CustomizationUnlockLookup": 0x947640, "@characters/ChangeCustomizationConsume": 0x1aa33a},
    ("server", 27410843): {"characters/ChangeCustomizationApply": 0x1a35b0, "characters/CustomizationUnlockLookup": 0x947820, "@characters/ChangeCustomizationConsume": 0x1aa38a},
    ("client", 26430625): {"characters/ChangeCustomizationApply": 0x3ff010, "characters/CustomizationUnlockLookup": 0xe8ede0, "ui/BuildCustomizationTabs": 0xd59ee0, "ui/ApplyPresetSelect": 0xd7fc80, "ui/CommitSelections": 0xd2cc50, "characters/ApplyPresetToSetup": 0xe86110, "characters/PresetVisuals": 0xe85e50, "@ui/GameCommandDispatch.customization": 0x85d27d, "@characters/ChangeCustomizationActionWrite": 0x3b0fc0, "save/BeginNewCharacter": 0xe24130},
    ("client", 27054636): {"characters/ChangeCustomizationApply": 0x4041f0, "characters/CustomizationUnlockLookup": 0xeae7c0, "@characters/ChangeCustomizationConsume": 0x40afba, "ui/CustomizationPage": 0xb77b20, "ui/BuildCustomizationTabs": 0xd72e80, "ui/ApplyPresetSelect": 0xd99140, "ui/CommitSelections": 0xd45270, "ui/CustomizationOptionGrid": 0xb91130, "ui/CustomizationTabBar": 0xb922e0, "ui/PushCustomizationUpdate": 0xd86b10, "characters/ApplyPresetToSetup": 0xea5ae0, "characters/PresetVisuals": 0xea5820, "ui/BarberPage": 0xbfafd0, "@ui/CreatorPage.call": 0xc7beb4, "ui/AppCommandDispatch": 0x879b70, "ui/GameCommandDispatch": 0x862c40, "@ui/GameCommandDispatch.customization": 0x8636cd, "@characters/ChangeCustomizationActionWrite": 0x3b58d1, "save/SetCharacterSetup": 0xe35b60, "save/BeginNewCharacter": 0xe42200, "save/FinishNewCharacter": 0xdff520, "ui/CharacterSelectionPreviews": 0x84dee0},
    ("client", 27063612): {"characters/ChangeCustomizationApply": 0x4041f0, "characters/CustomizationUnlockLookup": 0xeaf2a0, "@characters/ChangeCustomizationConsume": 0x40afba, "ui/CustomizationPage": 0xb77ad0, "ui/BuildCustomizationTabs": 0xd72d30, "ui/ApplyPresetSelect": 0xd99030, "ui/CommitSelections": 0xd45120, "ui/CustomizationOptionGrid": 0xb910e0, "ui/CustomizationTabBar": 0xb92290, "ui/PushCustomizationUpdate": 0xd86a00, "characters/ApplyPresetToSetup": 0xea65c0, "characters/PresetVisuals": 0xea6300, "ui/BarberPage": 0xbfaf70, "@ui/CreatorPage.call": 0xc7bd44, "ui/AppCommandDispatch": 0x879b30, "ui/GameCommandDispatch": 0x862c00, "@ui/GameCommandDispatch.customization": 0x86368d, "@characters/ChangeCustomizationActionWrite": 0x3b58d1, "save/SetCharacterSetup": 0xe35a50, "save/BeginNewCharacter": 0xe420f0, "save/FinishNewCharacter": 0xdff410, "ui/CharacterSelectionPreviews": 0x84de90},
    ("client", 27093864): {"characters/ChangeCustomizationApply": 0x404320, "characters/CustomizationUnlockLookup": 0xeaf930, "@characters/ChangeCustomizationConsume": 0x40b0ea, "ui/CustomizationPage": 0xb78020, "ui/BuildCustomizationTabs": 0xd733d0, "ui/ApplyPresetSelect": 0xd996c0, "ui/CommitSelections": 0xd457b0, "ui/CustomizationOptionGrid": 0xb91640, "ui/CustomizationTabBar": 0xb927f0, "ui/PushCustomizationUpdate": 0xd87090, "characters/ApplyPresetToSetup": 0xea6c50, "characters/PresetVisuals": 0xea6990, "ui/BarberPage": 0xbfb4e0, "@ui/CreatorPage.call": 0xc7c354, "ui/AppCommandDispatch": 0x879c30, "ui/GameCommandDispatch": 0x862d00, "@ui/GameCommandDispatch.customization": 0x86378d, "@characters/ChangeCustomizationActionWrite": 0x3b5a01, "save/SetCharacterSetup": 0xe360e0, "save/BeginNewCharacter": 0xe42780, "save/FinishNewCharacter": 0xdffaa0, "ui/CharacterSelectionPreviews": 0x84dfa0},
    ("client", 27234833): {"characters/ChangeCustomizationApply": 0x404480, "characters/CustomizationUnlockLookup": 0xeafc60, "@characters/ChangeCustomizationConsume": 0x40b24a, "ui/CustomizationPage": 0xb78290, "ui/BuildCustomizationTabs": 0xd73650, "ui/ApplyPresetSelect": 0xd99940, "ui/CommitSelections": 0xd45a30, "ui/CustomizationOptionGrid": 0xb918b0, "ui/CustomizationTabBar": 0xb92a60, "ui/PushCustomizationUpdate": 0xd87310, "characters/ApplyPresetToSetup": 0xea6f80, "characters/PresetVisuals": 0xea6cc0, "ui/BarberPage": 0xbfb760, "@ui/CreatorPage.call": 0xc7c5d4, "ui/AppCommandDispatch": 0x87a020, "ui/GameCommandDispatch": 0x8630f0, "@ui/GameCommandDispatch.customization": 0x863b7d, "@characters/ChangeCustomizationActionWrite": 0x3b5b61, "save/SetCharacterSetup": 0xe363d0, "save/BeginNewCharacter": 0xe42a70, "save/FinishNewCharacter": 0xdffd70, "ui/CharacterSelectionPreviews": 0x84e670},
    ("client", 27410447): {"characters/ChangeCustomizationApply": 0x404480, "characters/CustomizationUnlockLookup": 0xeafd30, "@characters/ChangeCustomizationConsume": 0x40b24a, "ui/CustomizationPage": 0xb78360, "ui/BuildCustomizationTabs": 0xd73720, "ui/ApplyPresetSelect": 0xd99a10, "ui/CommitSelections": 0xd45b00, "ui/CustomizationOptionGrid": 0xb91980, "ui/CustomizationTabBar": 0xb92b30, "ui/PushCustomizationUpdate": 0xd873e0, "characters/ApplyPresetToSetup": 0xea7050, "characters/PresetVisuals": 0xea6d90, "ui/BarberPage": 0xbfb830, "@ui/CreatorPage.call": 0xc7c6a4, "ui/AppCommandDispatch": 0x87a0b0, "ui/GameCommandDispatch": 0x863180, "@ui/GameCommandDispatch.customization": 0x863c0d, "@characters/ChangeCustomizationActionWrite": 0x3b5b61, "save/SetCharacterSetup": 0xe364a0, "save/BeginNewCharacter": 0xe42b40, "save/FinishNewCharacter": 0xdffe40, "ui/CharacterSelectionPreviews": 0x84e6e0},
}
SCOPED = {"@ui/CustomizationPage.state": "ui/CustomizationPage", "@ui/PushCustomizationUpdate.contract": "ui/PushCustomizationUpdate",
          "@ui/BarberPage.contract": "ui/BarberPage"}
NEW_CLIENTS = [27054636, 27063612, 27093864, 27234833, 27410447]
FEATURES = {
    "server": {"characters.customization_action": [27054986, 27094742, 27235125, 27410843]},
    "client": {"characters.customization_action": NEW_CLIENTS, "ui.character_editor": NEW_CLIENTS,
               "characters.preset_lookup": [26430625] + NEW_CLIENTS},
}
SETUP = {"gender": 0, "voicePackId": 4, "presetId": 8, "hair": 0xC, "beard": 0x10, "hairColorId": 0x14, "beardColorId": 0x18,
         "skinColor": 0x1C, "eyeBrowColor": 0x20, "eyeColor": 0x24, "useNewProportions": 0x28}
ACTION = {"voicePackId": 0, "presetId": 4, "hair": 8, "beard": 0xC, "hairColorPresetId": 0x10, "beardColorPresetId": 0x14,
          "skinColorPresetId": 0x18, "eyeBrowColorPresetId": 0x1C, "eyeColorPresetId": 0x20, "gender": 0x24,
          "useNewProportions": 0x25, "versionData": 0x28}


def builds(side):
    return sorted(b for s, b in SHA if s == side)


def fields(t):
    return {f["name"]: f["offset"] for f in t.get("fields", [])}


def fragments():
    server = json.loads((ROOT / "sigdb/symbols/server.d" / FRAGMENT).read_text())
    client = json.loads((ROOT / "sigdb/symbols/client.d" / FRAGMENT).read_text())
    return server, client


def names(side):
    server, client = fragments()
    out = list(server["symbols"])
    if side == "client":
        out += list(client["symbols"])
    return out


class OfflineRecords(unittest.TestCase):
    def record(self, kind, side, build):
        sha = SHA[(side, build)]
        data = json.loads((ROOT / "sigdb" / kind / side / (sha + ".json")).read_text())
        self.assertEqual((data["side"], data["exe_sha256"]), (side, sha))
        return data[kind]

    def test_types(self):
        for side, build in SHA:
            with self.subTest(side=side, build=build):
                ty = {t["qualifiedName"]: t for t in self.record("types", side, build)}
                setup, action = ty["keen::ecs::CharacterSetup"], ty["keen::ecs::ChangeCustomizationAction"]
                self.assertEqual((setup["size"], action["size"]), (44, 44))
                self.assertEqual(fields(setup), SETUP)
                self.assertEqual(fields(action), ACTION)
                self.assertEqual(fields(ty["keen::ecs::ClientPlayerInputData"])["changeCustomizationAction"], 0x140)
                self.assertEqual(fields(ty["keen::ecs::ServerConsumedPlayerInput"])["consumedChangeCustomizationAction"], 0x50)
                event = ty["keen::ecs::ChangeCustomizationEvent"]
                self.assertEqual(event["size"], 0x38)
                ev = fields(event)
                self.assertEqual((ev["playerEntityId"], ev["voicePackId"], ev["presetId"], ev["gender"], ev["useNewProportions"]),
                                 (8, 0xC, 0x10, 0x30, 0x31))

    def test_programs(self):
        for side, build in SHA:
            with self.subTest(side=side, build=build):
                pr = {p["name"]: p for p in self.record("programs", side, build)}
                lists = pr["inventory_actions"]["lists"]
                self.assertIn("PlayerInput", lists["read"])
                self.assertIn("CharacterSetup", lists["write"])
                self.assertIn("ServerConsumedPlayerInput", lists["write"])
                self.assertIn("CharacterPresetRegistry", lists["sys_read"])
                self.assertIn("G38Knowledge", lists["sys_read"])
                self.assertIn("KnowledgeTriggerQueue", lists["sys_write"])

    def test_fragments(self):
        server, client = fragments()
        self.assertEqual(client["extends"], "server.d/" + FRAGMENT)
        from sigdb_check import parse  # noqa: E402
        consts = dict(server["constants"], **client["constants"])
        for doc, side in ((server, "server"), (client, "client")):
            for name, d in doc["symbols"].items():
                for f in d["find"]:
                    parse(f["pattern"])
                    if "scope" in f:
                        self.assertEqual(SCOPED[name], f["scope"]["symbol"])
            self.assertEqual(sorted(doc["features"]), sorted(FEATURES[side]))
            for feat, want in FEATURES[side].items():
                q = doc["features"][feat]["qualification"]
                self.assertEqual((q["side"], q["level"]), (side, "static"))
                self.assertEqual([b["steam_build"] for b in q["builds"]], want)
                for b in q["builds"]:
                    self.assertEqual(b["exe_sha256"], SHA[(side, b["steam_build"])])
                    self.assertEqual(b["constants"], {c: consts[c]["value"] for c in doc["features"][feat]["constants"]})
                # a feature is on where all its names resolve: those builds list each of its unscoped names
                for b in want:
                    for n in doc["features"][feat]["symbols"]:
                        if n not in SCOPED:
                            self.assertIn(n, PINNED[(side, b)], (feat, b, n))
                for b in builds(side):
                    if b not in want:
                        self.assertTrue(any(n not in PINNED[(side, b)] for n in doc["features"][feat]["symbols"] if n not in SCOPED),
                                        (feat, b))

    def test_pins_cover(self):
        for (side, build), row in PINNED.items():
            self.assertIn((side, build), SHA)
            self.assertLessEqual(set(row), set(names(side)) - set(SCOPED))


def changed(image, edits):
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def exe_cases(side, build, path):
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
            mine = set(names(side))
            server, client = fragments()
            consts = set(server["constants"]) | (set(client["constants"]) if side == "client" else set())
            cls.doc = {
                "symbols": {n: d for n, d in tree.doc["symbols"].items() if n in mine},
                "constants": {n: d for n, d in tree.doc.get("constants", {}).items() if n in consts},
                "features": {n: d for n, d in tree.doc["features"].items() if n in FEATURES[side]},
            }
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()

        def test_build(self):
            self.assertEqual(self.sha, SHA[(side, build)])
            self.assertFalse(self.problems, self.problems)
            self.assertEqual(set(self.doc["symbols"]), set(names(side)))
            print(f"PINNED {side} {build} {self.sha}", flush=True)

        def test_resolves_as_pinned(self):
            pins = PINNED[(side, build)]
            for n in names(side):
                with self.subTest(name=n):
                    r = self.symbols.get(n, {})
                    if n in SCOPED:
                        self.assertEqual(bool(r.get("ok")), SCOPED[n] in pins, r)
                    elif n.startswith("@"):
                        self.assertEqual(bool(r.get("ok")), n in pins, r)
                    elif n in pins:
                        self.assertTrue(r.get("ok"), r)
                        self.assertEqual(r["rva"], pins[n])
                    else:
                        self.assertFalse(r.get("ok"), r)
            on = {f for f, v in self.features.items() if v}
            self.assertEqual(on, {f for f, bs in FEATURES[side].items() if build in bs})
            for name, c in self.constants.items():
                if name in self.doc["constants"] and any(name in self.doc["features"][f]["constants"] for f in on):
                    self.assertTrue(c.get("ok"), (name, c))
            print(f"RESOLVED {side} {build}: {sum(1 for n in names(side) if self.symbols.get(n, {}).get('ok'))}/{len(names(side))}"
                  f" names, features on {sorted(on)}", flush=True)

        def mutated(self, symbol, size, old, new, feature):
            pins = PINNED[(side, build)]
            if symbol not in pins or build not in FEATURES[side][feature]:
                self.skipTest(f"{feature} is off on {side} {build}")
            lo = pins[symbol]
            region = self.image.img[lo:lo + size]
            hits = [i for i in range(len(region) - len(old) + 1) if region[i:i + len(old)] == old]
            self.assertEqual(len(hits), 1, (symbol, old.hex(), hits))
            at = lo + hits[0]
            _, _, features = self.Resolver(changed(self.image, [(at, new)]), self.doc).run()
            self.assertFalse(features.get(feature), (feature, at))
            self.assertTrue(self.features.get(feature))

        def test_command_tag_changed(self):
            if side != "client":
                self.skipTest("client UI")
            self.mutated("ui/PushCustomizationUpdate", 0x167, bytes([0xC6, 0x03, 0x43]), bytes([0xC6, 0x03, 0x44]),
                         "ui.character_editor")

        def test_shown_draft_moved(self):
            if side != "client":
                self.skipTest("client UI")
            self.mutated("ui/PushCustomizationUpdate", 0x167, bytes([0x0F, 0x10, 0x4F, 0x2C]), bytes([0x0F, 0x10, 0x4F, 0x30]),
                         "ui.character_editor")

        def test_barber_state_size_changed(self):
            if side != "client":
                self.skipTest("client UI")
            self.mutated("ui/BarberPage", 0x100, bytes([0x41, 0xB8, 0x10, 0x01, 0x00, 0x00]),
                         bytes([0x41, 0xB8, 0x18, 0x01, 0x00, 0x00]), "ui.character_editor")

        def test_preset_stride_changed(self):
            if side != "client":
                self.skipTest("client registry")
            self.mutated("characters/ApplyPresetToSetup", 0x60, bytes([0x49, 0x81, 0xC1, 0x14, 0x02, 0x00, 0x00]),
                         bytes([0x49, 0x81, 0xC1, 0x10, 0x02, 0x00, 0x00]), "characters.preset_lookup")

        def test_consumed_offset_changed(self):
            self.mutated("@characters/ChangeCustomizationConsume", 0x30, bytes([0x39, 0x48, 0x50]), bytes([0x39, 0x48, 0x54]),
                         "characters.customization_action")

    Exe.__name__ = f"Exe_{side}_{build}"
    return Exe


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--client", action="append", default=[], help="a measured client exe (default: all under " + str(BIN) + ")")
    ap.add_argument("--server", action="append", default=[], help="a measured server exe (default: all under " + str(BIN) + ")")
    args = ap.parse_args()
    suite = unittest.TestSuite()
    loader = unittest.TestLoader()
    suite.addTests(loader.loadTestsFromTestCase(OfflineRecords))
    by_sha = {v: k for k, v in SHA.items()}
    given = [("client", p) for p in args.client] + [("server", p) for p in args.server]
    if not given:
        for (side, build) in sorted(SHA):
            exe = BIN / f"{side}-{build}" / ("enshrouded.exe" if side == "client" else "enshrouded_server.exe")
            if exe.is_file():
                given.append((side, exe))
            else:
                print(f"SKIP {side} {build}: {exe} is not on this machine", flush=True)
    for side, path in given:
        with open(path, "rb") as stream:
            sha = hashlib.file_digest(stream, "sha256").hexdigest()
        key = by_sha.get(sha)
        if key is None or key[0] != side:
            print(f"FAIL {path}: sha256 {sha} is not a measured {side} build", flush=True)
            return 1
        suite.addTests(loader.loadTestsFromTestCase(exe_cases(side, key[1], path)))
    result = unittest.TextTestRunner(verbosity=1).run(suite)
    print(f"character_editor_sigdb: {result.testsRun} run, {len(result.failures) + len(result.errors)} failed, "
          f"{len(result.skipped)} skipped", flush=True)
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
