# SPDX-License-Identifier: MIT
"""Read-only exact-build checks of kiln.world's entity lifetime points (world.entity_incarnation, dev.33).

The ledger (native/services/world/lifetime.cpp) is complete only while the two hooked routines are the only ways in and
out of the storage's entity map. This pins, on each listed build:
  - both points and the captured result offset (sigdb/symbols/server.d/entity-lifetime.json);
  - the call census: every direct call to the retirement routine (5) and to the emplace (2), and the slot claimer the
    emplace uses (3 callers: the emplace, its unreferenced twin, the rehash copy);
  - that damaging either point, or the result capture, turns the feature off (no partial ledger);
  - on each qualified build, every call that reaches DestroyEntity and the mode it passes, and that SimStep makes
    exactly one mode-1 call (what tells a destroyed world object from an unloaded or swept one).
It never runs a binary: it reads the files. KILN_LIFETIME_SERVER_EXE / KILN_LIFETIME_CLIENT_EXE name them; without one
the check of that side is skipped. The exact 27234833 and 27410447 clients have static grants for hosted server worlds.
    python3 -I native/services/world/tests/entity_lifetime_sigdb_test.py
"""

import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FRAGMENT = ROOT / "sigdb/symbols/server.d/entity-lifetime.json"
FEATURE = "world.entity_incarnation"
RETIRE, EMPLACE = "world/EntityRetire", "world/EntityMapEmplace"
PINS = {"storage.kind": 8, "spawn/storage.entity_map": 328, "spawn/record.id": 16, "world/lifetime.emplace_inserted": 8}

# side -> {sha256: (retire, emplace, slot claimer, retire callers, emplace callers, claimer callers, qualified)}
BUILDS = {
    "server": {
        "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": (
            0x65ACA0, 0x66EF30, 0x678430,
            (0x617BB3, 0x642709, 0x6435AE, 0x6C8400, 0x6C86F2), (0x628A19, 0x63300F), (0x66E53B, 0x66EF56, 0x684C0E), True,
        ),
        "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (
            0x65ADC0, 0x66EF60, 0x678460,
            (0x617AE3, 0x642639, 0x6434DE, 0x6C8640, 0x6C8932), (0x628949, 0x632F3F), (0x66E56B, 0x66EF86, 0x684C3E), True,
        ),
        "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": (
            0x65AE20, 0x66EFC0, 0x6784C0,
            (0x617B43, 0x642699, 0x64353E, 0x6C86A0, 0x6C8992), (0x6289A9, 0x632F9F), (0x66E5CB, 0x66EFE6, 0x684C9E), True,
        ),
    },
    "client": {
        "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (
            0x9C18B0, 0x9D5A20, None, None, None, None, False,
        ),
        "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (
            0x9C1F50, 0x9D5FD0, 0x9DF590,
            (0x97EC73, 0x9A97C9, 0x9AA66E, 0xA2EDB0, 0xA2F0A2), (0x98FAD9, 0x99A0CF), (0x9D55DB, 0x9D5FF6, 0x9EBCBE), True,
        ),
        "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (
            0x9C2020, 0x9D60A0, 0x9DF660,
            (0x97ED43, 0x9A9899, 0x9AA73E, 0xA2EE80, 0xA2F172), (0x98FBA9, 0x99A19F), (0x9D56AB, 0x9D60C6, 0x9EBD8E), True,
        ),
    },
}


# sha256 -> {call rva: the mode it passes to DestroyEntity}, forwarders followed. kiln.world reads mode 2 as unloaded,
# mode 0 as destroyed, and mode 1 as destroyed only from SimStep: every sweep of the whole world (teardown and scene
# swap, session reset, savegame load, replaced entity, orphan cleanup) must stay a mode-1 call outside SimStep.
DESTROYS = {
    "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": {
        0x60EBB0: "1", 0x60EEF0: "1", 0x61123B: "1", 0x6293C0: "1", 0x639D83: "1", 0x640C42: "1", 0x640D52: "1",
        0x67B9B2: "0 or 2", 0x6C33ED: "0", 0x6CC142: "2", 0x6CCC9F: "1", 0x7B7868: "0", 0x7BC7BD: "0",
        0x7BD64F: "0", 0x7CA672: "0",
    },
    "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": {
        0x60EAE0: "1", 0x60EE20: "1", 0x61116B: "1", 0x6292F0: "1", 0x639CB3: "1", 0x640B72: "1", 0x640C82: "1",
        0x67B9E2: "0 or 2", 0x6C362D: "0", 0x6CC382: "2", 0x6CCEDF: "1", 0x7B7C88: "0", 0x7BCBDD: "0",
        0x7BDA6F: "0", 0x7CAA92: "0",
    },
    "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": {
        0x60EB40: "1", 0x60EE80: "1", 0x6111CB: "1", 0x629350: "1", 0x639D13: "1", 0x640BD2: "1", 0x640CE2: "1",
        0x67BA42: "0 or 2", 0x6C368D: "0", 0x6CC3E2: "2", 0x6CCF3F: "1", 0x7B7CE8: "0", 0x7BCC3D: "0",
        0x7BDACF: "0", 0x7CAAF2: "0",
    },
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": {
        0x975C70: "1", 0x975FB0: "1", 0x9782FB: "1", 0x990480: "1", 0x9A0E43: "1", 0x9A7D02: "1", 0x9A7E12: "1",
        0x9E2B12: "0 or 2", 0xA29D9D: "0", 0xA32AF2: "2", 0xA3364F: "1", 0xE725F8: "0", 0xE7747D: "0",
        0xE7830F: "0", 0xE84B32: "0",
    },
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": {
        0x975D40: "1", 0x976080: "1", 0x9783CB: "1", 0x990550: "1", 0x9A0F13: "1", 0x9A7DD2: "1", 0x9A7EE2: "1",
        0x9E2BE2: "0 or 2", 0xA29E6D: "0", 0xA32BC2: "2", 0xA3371F: "1", 0xE726C8: "0", 0xE7754D: "0",
        0xE783DF: "0", 0xE84C02: "0",
    },
}


def calls_to(image, target):
    """RVAs of every E8 rel32 call in .text that lands on `target` (the call instruction's address)."""
    text, va = image.text, image.text_va
    out = []
    at = text.find(b"\xe8")
    while at >= 0:
        if at + 5 <= len(text) and va + at + 5 + struct.unpack_from("<i", text, at + 1)[0] == target:
            out.append(va + at)
        at = text.find(b"\xe8", at + 1)
    return out


def jumps_to(image, target):
    text, va = image.text, image.text_va
    out = []
    at = text.find(b"\xe9")
    while at >= 0:
        if at + 5 <= len(text) and va + at + 5 + struct.unpack_from("<i", text, at + 1)[0] == target:
            out.append(va + at)
        at = text.find(b"\xe9", at + 1)
    return out


def function_start(image, rva):
    """The entry of the function holding `rva`: its .pdata row, chained rows followed to the primary one (what
    kiln::function_start does at run time)."""
    base, size = image.sections[".pdata"]
    rows = [struct.unpack_from("<III", image.img, at) for at in range(base, base + size - 11, 12)]
    for begin, end, unwind in rows:
        if begin <= rva < end:
            while image.img[unwind] >> 3 & 4:  # UNW_FLAG_CHAININFO: the parent's row follows the codes
                codes = image.img[unwind + 2]
                begin, _, unwind = struct.unpack_from("<III", image.img, unwind + 4 + (codes + 1 & ~1) * 2)
            return begin
    return None


# The instructions that set DestroyEntity's mode (r8b) in front of a call, on every listed build.
MODES = {
    bytes.fromhex("4533c0"): "0",  # xor r8d, r8d
    bytes.fromhex("41b001"): "1",  # mov r8b, 1
    bytes.fromhex("41b002"): "2",  # mov r8b, 2
    bytes.fromhex("41b101450fb6c1"): "1",  # mov r9b, 1; movzx r8d, r9b
    bytes.fromhex("440f42c3"): "0 or 2",  # mov r8d, 2; ... cmovb r8d, ebx (ebx 0): the received destroy message
}
# Two forwarders keep their caller's r8: `add rcx, imm32; xor r9d, r9d; jmp DestroyEntity` and, in front of that,
# `mov rcx, [rcx + 8]; jmp forwarder`.
FORWARDERS = (bytes.fromhex("4533c9"), bytes.fromhex("488b4908"))


def destroy_sites(image, destroy):
    """Every direct call that reaches DestroyEntity, itself or through its forwarders: {call rva: mode}."""
    sites, targets = {}, [destroy]
    while targets:
        target = targets.pop()
        for site in jumps_to(image, target):
            before = image.img[site - 7:site]
            if before.endswith(FORWARDERS[0]):
                targets.append(site - 10)
            elif before.endswith(FORWARDERS[1]):
                targets.append(site - 4)
            else:
                sites[site] = "jmp"
        for site in calls_to(image, target):
            window = image.img[site - 40:site]
            found = max(((window.rfind(code) + len(code), mode) for code, mode in MODES.items() if code in window),
                        default=(0, "?"))
            sites[site] = found[1]
    return sites


def resolve(image, side):
    doc = merged(str(ROOT / f"sigdb/symbols/{side}.json"))
    for name in [n for n, d in doc.get("symbols", {}).items() if isinstance(d, dict) and "sig" in d and "find" not in d]:
        doc.setdefault("sigs", {})[name] = doc["symbols"].pop(name)["sig"]
    return doc, Resolver(image, doc).run()


class Definitions(unittest.TestCase):
    def test_fragment_declares_one_feature_on_both_points(self):
        data = json.loads(FRAGMENT.read_text())
        self.assertEqual({FEATURE}, data["features"].keys())
        feature = data["features"][FEATURE]
        self.assertTrue({RETIRE, EMPLACE} <= set(feature["symbols"]))
        self.assertEqual(set(PINS), set(feature["constants"]))
        q = feature["qualification"]
        self.assertEqual(set(BUILDS["server"]), {b["exe_sha256"] for b in q["builds"]})
        self.assertEqual(len(BUILDS["server"]), len(q["builds"]))
        for steam_build, sha in (
            (27054986, "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605"),
            (27235125, "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"),
            (27410843, "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"),
        ):
            builds = [b for b in q["builds"] if b.get("steam_build") == steam_build]
            self.assertEqual(1, len(builds))
            self.assertEqual(sha, builds[0]["exe_sha256"])
            self.assertEqual(PINS, builds[0]["constants"])

    def test_hosted_profile(self):
        def record(side, sha):
            return json.loads((ROOT / f"sigdb/builds/{side}/{sha}.json").read_text())

        servers = {r["steam_build"]: r for r in (record("server", sha) for sha in BUILDS["server"])}
        pairs = {27234833: 27235125, 27410447: 27410843}
        for sha, expected in BUILDS["client"].items():
            client = record("client", sha)
            grants = client.get("qualified", {})
            self.assertEqual(expected[-1], FEATURE in grants)
            if not expected[-1]:
                continue
            server = servers[pairs[client["steam_build"]]]
            self.assertEqual(server["svn"], client["svn"])
            self.assertNotIn("queries.collider_registration", grants)
            definitions = merged(str(ROOT / "sigdb/symbols/client.json"))["features"]
            for key in (FEATURE, "world.rider_realm", "world.rider_teleport", "world.rider_fall_guard",
                        "queries.collider_volume", "queries.collider_residency", "items.gear.perks", "taming.native_flow"):
                self.assertTrue(server["features"][key] and client["features"][key], key)
                if key != "taming.native_flow":
                    self.assertIn(key, grants)
                for name in definitions[key].get("constants", []):
                    self.assertEqual(server["constants"][name], client["constants"][name], name)
            def origins(rec):
                path = ROOT / f"sigdb/engine/{rec['side']}/{rec['steam_build']}.json"
                layout = json.loads(path.read_text())["ecsReadLayout"]
                layout.pop("clientSceneOwnerOffset", None)
                return layout
            self.assertEqual(origins(server), origins(client))


class Dependents(unittest.TestCase):
    """Every capability row whose producer refuses without kiln.world's lifetime ledger names world.entity_incarnation
    (directly or through a row that does), so the manifest says which rows the ledger lifts (review-lifetime)."""

    # row -> the code that holds it without the ledger
    GATED = {
        "kiln.internal.world.lifetime": "native/services/world/lifetime.cpp t_ready",
        "attachments.root": "native/services/world/attachments.cpp attachments_ready (lifetime_refusal)",
        "attachments.slot": "native/services/world/attachments.cpp attachments_ready (lifetime_refusal)",
        "attachments.visuals": "native/services/world/attachments.cpp attachments_ready (lifetime_refusal)",
        "creature_control.ground": "native/services/creature_control/control.cpp on_ready (g_lifetime)",
        "creature_control.ground.jump": "native/services/creature_control/control.cpp on_ready (g_lifetime)",
        "creature_control.flight": "native/services/creature_control/control.cpp on_ready (kFlightUnderLedger)",
        "creature_control.flight.landing": "native/services/creature_control/control.cpp on_ready (kFlightUnderLedger)",
        "creature_control.flight.profiles": "native/services/creature_control/control.cpp on_ready (kFlightUnderLedger)",
        "anim.nonplayer_identity": "native/services/playeranim/playback.cpp report_actor_lifetime",
        "queries.placement_exclusions": "native/services/queries/queries.cpp on_ready (exclusions)",
    }

    def test_gated_rows_depend_on_the_ledger(self):
        caps = {}
        for f in sorted((ROOT / "sigdb/capabilities").glob("*.json")):
            caps.update(json.loads(f.read_text()).get("capabilities", {}))

        def reaches(name, seen=()):
            entry = caps.get(name)
            if entry is None or name in seen:
                return False
            deps = entry.get("inputs", {}).get("capabilities", [])
            return FEATURE in deps or any(reaches(d, seen + (name,)) for d in deps)

        for row, why in self.GATED.items():
            self.assertTrue(row in caps, f"{row}: no manifest entry ({why})")
            self.assertTrue(reaches(row), f"{row} is held without the lifetime ledger ({why}) but does not depend on {FEATURE}")

    def test_attachment_rows_say_the_ledger_holds_them(self):
        """On an unqualified hosted or dedicated build, Capabilities.Why on each row attachments_ready holds names
        the ledger's refusal, never an earlier placeholder such as a service still waiting."""
        source = (ROOT / "native/services/world/attachments.cpp").read_text()
        start = source.index("if (const char* reason = ::kw::lifetime_refusal()) {")
        block = source[start:source.index("return;", start)]
        rows = [row for row, why in self.GATED.items() if why.endswith("attachments_ready (lifetime_refusal)")]
        self.assertIn("attachments.visuals", rows)
        for row in rows:
            self.assertIn(f'report("{row}", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, reason);', block, row)


class Builds(unittest.TestCase):
    def check(self, side):
        path = os.environ.get(f"KILN_LIFETIME_{side.upper()}_EXE")
        if not path:
            self.skipTest(f"KILN_LIFETIME_{side.upper()}_EXE names the {side} binary")
        digest = hashlib.sha256(Path(path).read_bytes()).hexdigest()
        self.assertIn(digest, BUILDS[side], f"unexpected {side} sha256 {digest}")
        retire, emplace, claimer, retire_calls, emplace_calls, claimer_calls, _ = BUILDS[side][digest]
        image = Image(path)
        doc, (symbols, constants, features) = resolve(image, side)
        self.assertTrue(features[FEATURE], f"{FEATURE} is off on the {side} build")
        self.assertEqual(retire, symbols[RETIRE]["rva"])
        self.assertEqual(emplace, symbols[EMPLACE]["rva"])
        for name, value in PINS.items():
            self.assertEqual(value, constants[name]["value"], name)
        # who destroys, and with which mode (lifetime_retired.h): one mode-1 call is SimStep's destroy list
        if digest in DESTROYS:
            sites = destroy_sites(image, symbols["spawn/DestroyEntity"]["rva"])
            self.assertEqual(DESTROYS[digest], sites, {hex(a): m for a, m in sites.items()})
            sim = symbols["SimStep"]["rva"]
            self.assertEqual(["1"], [m for a, m in sites.items() if function_start(image, a) == sim])
        # the census: every direct call (and no tail jump) to each point
        found_retire, found_emplace = calls_to(image, retire), calls_to(image, emplace)
        if retire_calls is not None:
            self.assertEqual(sorted(retire_calls), found_retire)
            self.assertEqual(sorted(emplace_calls), found_emplace)
            self.assertEqual(sorted(claimer_calls), calls_to(image, claimer))
            self.assertIn(emplace + 0x26, claimer_calls)
            self.assertEqual([], jumps_to(image, claimer))
        else:
            self.assertEqual(5, len(found_retire), [hex(a) for a in found_retire])
            self.assertEqual(2, len(found_emplace), [hex(a) for a in found_emplace])
        self.assertEqual([], jumps_to(image, retire))
        self.assertEqual([], jumps_to(image, emplace))
        # no partial ledger: damage one point or the result capture (in memory only) and the feature is off
        original = image.img
        result = image.compile("48 8B 06 48 89 03 40 88 6B 08 E9").search(original, emplace, emplace + 352)
        self.assertIsNotNone(result, "the emplace's inserted-byte store")
        for at in (retire, emplace, result.start() + 6):
            image.img = original[:at] + b"\xcc\xcc" + original[at + 2:]
            va, vsz = image.sections[".text"]
            image.text = image.img[va:va + vsz]
            _, _, availability = Resolver(image, doc).run()
            self.assertFalse(availability[FEATURE], hex(at))
        image.img = original
        image.text = original[image.text_va:image.text_va + len(image.text)]

    def test_server_build(self):
        self.check("server")

    def test_client_build(self):
        self.check("client")


if __name__ == "__main__":
    unittest.main()
