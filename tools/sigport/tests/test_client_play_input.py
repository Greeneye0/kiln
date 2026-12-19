# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for kiln.client.game_input's plays (v3, since 0.2.0-dev.33.18; Kiln.GameInputPlayer;
docs/re/game-input.md "Holds, taps and releases" and "The movement stick"); these tests never execute a game binary.

The movement stick (sigdb feature client.movement_input, sigdb/symbols/client.d/client-movement.json): the input sample's
digital fill (client/InputDigital) stores keen::ecs::ClientPlayerInputData.movementStick (keen::float2: x right, y
forward), y first and x next, before kiln.client's observation point; a play's KILN_GAME_STEP_STICK writes it there.

The game's input mapper times (compiled into Kiln: client_game_input.h kMainhandTimeNs, kContextualTimeNs): the mapper's
per-action time getter (27410447 0xeb3510, called by its trigger evaluator 0xeb6ca0 and the hold progress 0xeb3660) is
a byte table over the engine's action ids from 11 with four cases and a default, each case one keen::Time constant. The
digital fill maps PlayerInputType bit b (0..13) to engine action b + 10, so MainhandAction_Tap/_Hold are actions 11/12,
ContextualAction_Tap/_Hold 16/17 and SpecialAbility_Tap/_Hold 20/21.

    KILN_PLAY_INPUT_CLIENT_EXES=<26430625 copy>:<27054636 copy>:...:<27410447 copy> \\
        python3 -I -m unittest tools/sigport/tests/test_client_play_input.py
(any subset, in any order; each is matched to its build by its sha256)
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_PLAY_INPUT_CLIENT_EXES"
FRAGMENT = ROOT / "sigdb/symbols/client.d/client-movement.json"
SERVICE = ROOT / "native/core/src/services/client_game_input_service.cpp"
RULES_H = ROOT / "native/core/src/services/client_game_input.h"
MS = 1_000_000
# build -> (sha256, the stick's offset or None where the fill stores it another way, the mapper's time getter)
BUILDS = {
    26430625: ("5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77", None),
    27054636: ("9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c", 0x2B8),
    27063612: ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", 0x2B8),
    27093864: ("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", 0x2B8),
    27234833: ("598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", 0x2B8),
    27410447: ("189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", 0x2B8),
}
# the time getter: movzx eax, cl; add eax, -11; cmp eax, last; ja default; lea rdx, [image base]; cdqe;
# movzx eax, byte [rdx + rax + table]; mov ecx, [rdx + rax*4 + jumps]; add rcx, rdx; jmp rcx. The same shape with another
# first id is five other byte-table switches of every client (first 2, 4, 13, 10 and 4): only the one from action 11 is it.
GETTER = re.compile(rb"\x0f\xb6\xc1\x83\xc0\xf5\x83\xf8(.)\x77(.)\x48\x8d\x15....\x48\x98\x0f\xb6\x84\x02(....)"
                    rb"\x8b\x8c\x82(....)\x48\x03\xca\xff\xe1", re.S)
# engine action -> what Kiln compiles in for it (PlayerInputType bit + 10)
WANT = {11: 250 * MS, 12: 250 * MS, 16: 600 * MS, 17: 600 * MS, 20: 600 * MS, 21: 600 * MS}


def reflection(sha):
    doc = json.loads((ROOT / f"sigdb/types/client/{sha}.json").read_text())
    return {t["qualifiedName"]: t for t in doc["types"]}


def field(types, qualified, name):
    return next(f for f in types[qualified]["fields"] if f["name"] == name)


def record(sha):
    return json.loads((ROOT / f"sigdb/builds/client/{sha}.json").read_text())


class PlayDefinitions(unittest.TestCase):
    """What needs no exe: the fragment, the build records, the reflection, the core's checks and its compiled times."""

    @classmethod
    def setUpClass(cls):
        cls.doc = json.loads(FRAGMENT.read_text())

    def test_the_feature_reads_only_its_own_captures(self):
        self.assertEqual("client", self.doc["side"])
        feature = self.doc["features"]["client.movement_input"]
        self.assertEqual(sorted(["client/InputDigital", *self.doc["symbols"]]), sorted(feature["symbols"]))
        self.assertEqual(sorted(self.doc["constants"]), sorted(feature["constants"]))
        for name, c in self.doc["constants"].items():
            self.assertNotIn("value", c, name)  # captured on each build, never fixed
        patterns = " ".join(f["pattern"] for s in self.doc["symbols"].values() for f in s["find"])
        self.assertEqual(1, patterns.count("{client/cpi.move_stick:d32}"))
        self.assertEqual(1, patterns.count("{client/cpi.move_stick_y:d32}"))
        self.assertNotIn("{client/cpi.digital", patterns)  # a lost probe turns only this feature off
        service = SERVICE.read_text()
        for name in [*self.doc["constants"], "client.movement_input", "client.game_input_stick"]:
            self.assertIn(f'"{name}"', service, name)

    def test_the_records_resolve_it_where_the_fill_stores_it_so(self):
        for build, (sha, stick) in BUILDS.items():
            r = record(sha)
            self.assertEqual(stick is not None, r["features"]["client.movement_input"], build)
            if stick is None:
                self.assertNotIn("client/cpi.move_stick", r["constants"], build)
                continue
            self.assertEqual(hex(stick), r["constants"]["client/cpi.move_stick"], build)
            self.assertEqual(hex(stick + 4), r["constants"]["client/cpi.move_stick_y"], build)

    def test_the_reflection_has_the_stick_where_the_fill_stores_it(self):
        for build, (sha, stick) in BUILDS.items():
            if stick is None:
                continue
            t = reflection(sha)
            at = field(t, "keen::ecs::ClientPlayerInput", "data")["offset"] + \
                field(t, "keen::ecs::ClientPlayerInputData", "movementStick")["offset"]
            self.assertEqual(stick, at, build)
            self.assertEqual("keen::float2", field(t, "keen::ecs::ClientPlayerInputData", "movementStick")["type"], build)

    def test_the_core_checks_the_capture_against_the_reflection(self):
        src = SERVICE.read_text()
        for name in ('"keen::ecs::ClientPlayerInput"', '"data"', '"keen::ecs::ClientPlayerInputData"', '"movementStick"'):
            self.assertIn(name, src)

    def test_the_compiled_times_are_the_ones_checked_below(self):
        rules = RULES_H.read_text()
        self.assertIn("kMainhandTimeNs = 250'000'000", rules)
        self.assertIn("kContextualTimeNs = 600'000'000", rules)

    def test_the_server_composition_has_no_movement_input(self):
        doc = merged(ROOT / "sigdb/symbols/server.json")
        self.assertNotIn("client.movement_input", doc.get("features", {}))


class PlaySignatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        paths = [p for p in os.environ.get(ENV, "").split(":") if p]
        if not paths:
            raise unittest.SkipTest(f"set {ENV} to read-only copies of enshrouded.exe {' / '.join(map(str, BUILDS))}")
        cls.exes = {}
        for p in paths:
            sha = hashlib.sha256(Path(p).read_bytes()).hexdigest()
            build = next((b for b, v in BUILDS.items() if v[0] == sha), None)
            if build is None:
                raise AssertionError(f"{p}: sha256 {sha} is none of the client builds this test knows")
            cls.exes[build] = Path(p)

    def test_the_stick_pattern_captures_the_reflected_offset(self):
        for build, exe in sorted(self.exes.items()):
            _sha, stick = BUILDS[build]
            syms, consts, features = Resolver(Image(exe), merged(ROOT / "sigdb/symbols/client.json")).run()
            self.assertEqual(stick is not None, features["client.movement_input"], build)
            if stick is not None:
                self.assertEqual((True, stick), (consts["client/cpi.move_stick"]["ok"], consts["client/cpi.move_stick"]["value"]),
                                 build)
                self.assertEqual(stick + 4, consts["client/cpi.move_stick_y"]["value"], build)

    def test_the_mapper_times_are_the_compiled_ones(self):
        for build, exe in sorted(self.exes.items()):
            img = bytes(Image(exe).img)
            found = list(GETTER.finditer(img))
            self.assertEqual(1, len(found), build)
            m = found[0]
            first = 11  # add eax, -11
            last = m.group(1)[0]
            at = m.start()
            default = at + 11 + m.group(2)[0]  # ja's target
            table = struct.unpack("<I", m.group(3))[0]
            jumps = struct.unpack("<I", m.group(4))[0]

            def value_at(target):
                # mov rax, [rip + disp32]; ret
                self.assertEqual(b"\x48\x8b\x05", img[target:target + 3], (build, hex(target)))
                self.assertEqual(0xC3, img[target + 7], (build, hex(target)))
                return struct.unpack_from("<q", img, target + 7 + struct.unpack_from("<i", img, target + 3)[0])[0]

            def time_of(action):
                i = action - first
                if i < 0 or i > last:
                    return value_at(default)
                case = img[table + i]
                return value_at(struct.unpack_from("<I", img, jumps + case * 4)[0])

            self.assertGreaterEqual(last, 21 - first, build)  # the table reaches SpecialAbility_Hold (21)
            for action, ns in WANT.items():
                self.assertEqual(ns, time_of(action), (build, action))
            self.assertEqual(600 * MS, value_at(default), build)  # every action not in the table: the 0.6 s default


if __name__ == "__main__":
    unittest.main()
