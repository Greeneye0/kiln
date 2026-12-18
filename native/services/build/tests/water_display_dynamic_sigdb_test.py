#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb qualification of build.water_display_dynamic across the pinned Enshrouded game clients.

kiln.build grows a player's water display heap "WaterData_Client" when it fills (docs/re/world.md "A player's water
display memory"): the WaterDisplayCreate After-hook attaches it, on a joined player's game and on the host's own game in
a hosted world. This checks, per client exe: every top-level pattern matches at most once and one of them exactly once,
the feature resolves (40 MiB display heap), the create function starts a .pdata entry, makes a plain TlsfAllocator at
the object's +0 (the vtable the world's water heap has, whose alloc is allocInternal) named "WaterData_Client" with
allocator flags 0 through the same TLSF create the world's heap uses, has one caller that keeps the object in its
session field, and that field's teardown ends in TlsfAllocator::destroy (where the registry releases Kiln's pools and puts
the game's vtable back), plus the reference RVAs. On every server exe the same function is an uncalled copy: a dedicated
server makes no display heap, so the feature is client-only.

  python3 -I water_display_dynamic_sigdb_test.py BINARIES_DIR   (client-<build>/enshrouded.exe, server-<build>/enshrouded_server.exe)
  python3 -I water_display_dynamic_sigdb_test.py CLIENT_EXE [SERVER_EXE]
"""
import hashlib
import json
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import HOLE, Resolver

FEATURE = "build.water_display_dynamic"
CREATE = "build/WaterDisplayCreate"
DISPLAY_SIZE = 0x2800000  # 40 MiB
NAME = b"WaterData_Client"

# Reference RVAs (found by hand on every pinned client build, docs/re/world.md "A player's water display memory"):
# create, its one call site, the session field it is kept in, the teardown that field goes to, and the teardown's
# TlsfAllocator::destroy call.
KNOWN = {
    26430625: (0x110D0C0, 0x84C992, 0x4671C0, 0x1113E20, 0x111408B),
    27054636: (0x1136D90, 0x852C82, 0x46A7D0, 0x113E020, 0x113E28B),
    27063612: (0x1137870, 0x852C42, 0x46A7D0, 0x113EB00, 0x113ED6B),
    27093864: (0x1136DF0, 0x852D42, 0x46A7D0, 0x113E080, 0x113E2EB),
    27234833: (0x1137320, 0x853412, 0x46A7D0, 0x113E5B0, 0x113E81B),
    27410447: (0x1137570, 0x8534A2, 0x46A7D0, 0x113E800, 0x113EA6B),
}
# The server exes' uncalled copy of the create function.
SERVER_COPY = {26430253: 0x8928B0, 27054986: 0x89EB30, 27094742: 0x89F0C0, 27235125: 0x89EF50, 27410843: 0x89F130}
NEW_BUILDS = {27410447}  # its build record is refreshed with the feature


def _wild(pattern):
    return HOLE.sub(
        lambda m: "??" if m.group(2) == "d8" else ("?? ??" if m.group(2) == "d16" else "?? ?? ?? ??"), pattern
    )


def _build_of(side, path):
    m = re.fullmatch(rf"{side}-(\d+)", path.parent.name)
    if m:
        return int(m.group(1))
    rec = ROOT / f"sigdb/builds/{side}/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
    return json.loads(rec.read_text())["steam_build"] if rec.is_file() else None


def _pdata(image):
    start, size = image.sections[".pdata"]
    return [struct.unpack_from("<III", image.img, p) for p in range(start, start + size - 11, 12)]


def _rip_targets(image, begin, end):
    """RVAs that the lea reg, [rip + disp32] instructions in [begin, end) load, with their offsets."""
    body = bytes(image.img[begin:end])
    out = []
    for m in re.finditer(rb"[\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d]", body):
        o = m.start()
        if o + 7 <= len(body):
            out.append((begin + o, begin + o + 7 + struct.unpack_from("<i", body, o + 3)[0]))
    return out


def _calls(image, begin, end):
    body = bytes(image.img[begin:end])
    return [(begin + o, begin + o + 5 + struct.unpack_from("<i", body, o + 1)[0])
            for o in (m.start() for m in re.finditer(rb"\xe8", body)) if o + 5 <= len(body)]


def _callers(image, target):
    """Every call rel32 in .text that lands on target."""
    begin, size = image.sections[".text"]
    return [site for site, tgt in _calls(image, begin, begin + size) if tgt == target]


class WaterDisplaySigdbTest(unittest.TestCase):
    def test_clients(self):
        clients = [p for side, p in TARGETS if side == "client"]
        self.assertTrue(clients, "no client binaries supplied")
        doc = {name: d for name, d, _ in compose("client")}["build.json"]
        feature = doc["features"][FEATURE]
        for sym in (CREATE, f"@{CREATE}.fields", "build/TlsfAllocatorDestroy", "build/TlsfAddPool", "build/TlsfFree"):
            self.assertIn(sym, feature["symbols"], f"{FEATURE} lacks {sym}")
        self.assertIn("build/water.display_size", feature["constants"])
        for path in clients:
            with self.subTest(exe=str(path)):
                self._client(doc, path)

    def _client(self, doc, path):
        image = Image(path)
        build = _build_of("client", path)
        tag = f"client {build or path.parent.name}"

        # Top-level pattern: none ambiguous, one exact.
        counts = [len(image.find(_wild(s["pattern"]))) for s in doc["symbols"][CREATE]["find"]]
        self.assertTrue(all(c <= 1 for c in counts), f"{tag}: {CREATE} ambiguous {counts}")
        self.assertIn(1, counts, f"{tag}: {CREATE} matched nowhere")

        # The production resolver: every probe and the votes. The world's heap (a hosted game's) resolves here too.
        symbols, fields, features = Resolver(image, doc).run()
        self.assertTrue(features[FEATURE], f"{tag}: {FEATURE} off")
        self.assertTrue(features["build.water_store_dynamic"], f"{tag}: build.water_store_dynamic off")
        size = fields["build/water.display_size"]
        self.assertTrue(size["ok"], f"{tag}: build/water.display_size failed: {size}")
        self.assertEqual(size["value"], DISPLAY_SIZE, f"{tag}: display size drifted")

        pdata = _pdata(image)
        ends = {b: e for b, e, _ in pdata}
        create = symbols[CREATE]["rva"]
        self.assertIn(create, ends, f"{tag}: {CREATE} not a .pdata function start")
        world = symbols["build/WaterHeapCreate"]["rva"]

        # The object: a plain TlsfAllocator at +0 (its ctor, the first call, stores the vtable the world's heap has,
        # whose alloc slot calls allocInternal: the Fallback-then-fatal path a full heap takes without Kiln).
        calls = _calls(image, create, ends[create])
        self.assertGreaterEqual(len(calls), 2, f"{tag}: create's calls")
        ctor = calls[0][1]
        ctor_vt = [t for o, t in _rip_targets(image, ctor, ctor + 0x20)]
        world_vt = [t for o, t in _rip_targets(image, world, world + 0x100)]
        self.assertEqual(len(ctor_vt), 1, f"{tag}: the ctor's vtable")
        vt = ctor_vt[0]
        self.assertIn(vt, world_vt, f"{tag}: the display heap's vtable is not the world heap's")
        self.assertIn(b"\x48\x89\x01", bytes(image.img[ctor:ctor + 0x20]), f"{tag}: ctor stores [rcx] = vtable")
        alloc_slot = struct.unpack_from("<Q", image.img, vt + 8)[0] - image.base
        self.assertIn(symbols["build/TlsfAllocatorAllocInternal"]["rva"],
                      [t for _, t in _calls(image, alloc_slot, alloc_slot + 0x40)], f"{tag}: vtable alloc slot")

        # Named "WaterData_Client", made with flags 0 (xor r9d, r9d) and 40 MiB through the world heap's TLSF create,
        # on the object (rcx = rsi, the ctor's result) with the parent allocator (rdx = rbx).
        body = bytes(image.img[create:ends[create]])
        names = [o for o, t in _rip_targets(image, create, ends[create])
                 if bytes(image.img[t:t + len(NAME) + 1]) == NAME + b"\0"]
        self.assertEqual(len(names), 1, f"{tag}: the heap's name")
        site = body.find(bytes.fromhex("41 b8") + struct.pack("<I", DISPLAY_SIZE))
        self.assertGreater(site, 0, f"{tag}: 40 MiB")
        call = body.find(bytes.fromhex("48 8b d3 48 8b ce e8"), site)
        self.assertGreater(call, site, f"{tag}: TLSF create call")
        self.assertLess(call - site, 0x20, f"{tag}: TLSF create call")
        self.assertIn(b"\x45\x33\xc9", body[names[0] - create:call], f"{tag}: flags 0")
        tlsf_create = create + call + 11 + struct.unpack_from("<i", body, call + 7)[0]
        wbody = bytes(image.img[world:ends[world]])
        wsite = wbody.find(bytes.fromhex("45 33 c9 41 b8 00 00 e0 0b"))
        self.assertGreater(wsite, 0, f"{tag}: the world heap's TLSF create")
        world_create = [t for o, t in _calls(image, world + wsite, world + wsite + 0x30)]
        self.assertTrue(world_create and world_create[0] == tlsf_create, f"{tag}: not the world heap's TLSF create")

        # One caller, which keeps the object in its session field.
        callers = _callers(image, create)
        self.assertEqual(len(callers), 1, f"{tag}: callers {[hex(c) for c in callers]}")
        after = bytes(image.img[callers[0] + 5:callers[0] + 0x40])
        m = re.search(rb"\x48\x89\x87(....)", after, re.S)
        self.assertIsNotNone(m, f"{tag}: the session field store")
        field = struct.unpack_from("<I", m.group(1))[0]

        # The field's teardown (mov rdx, [r14 + field]; mov rcx, [r14]; call teardown) ends in TlsfAllocator::destroy
        # on the object: the registry's destroy hooks release Kiln's pools and put the vtable back there.
        text_begin, text_size = image.sections[".text"]
        text = bytes(image.img[text_begin:text_begin + text_size])
        teardowns = set()
        for mm in re.finditer(rb"\x49\x8b\x96" + struct.pack("<I", field), text):
            win = text[mm.start():mm.start() + 0x30]
            k = win.find(b"\xe8", 7)
            while k >= 0:
                if win[k - 3:k] == b"\x49\x8b\x0e":
                    teardowns.add(text_begin + mm.start() + k + 5 + struct.unpack_from("<i", win, k + 1)[0])
                    break
                k = win.find(b"\xe8", k + 1)
        self.assertEqual(len(teardowns), 1, f"{tag}: teardowns {[hex(t) for t in teardowns]}")
        teardown = teardowns.pop()
        self.assertIn(teardown, ends, f"{tag}: teardown not a .pdata function start")
        destroy = symbols["build/TlsfAllocatorDestroy"]["rva"]
        tail = re.compile(rb"\x48\x8d\x54\x24\x20\x48\x8b\xcf\xe8(....)\x48\x8b\xcf\xe8....\x49\x8b\x07\x45\x33\xc0"
                          rb"\x48\x8b\xd7\x49\x8b\xcf\xff\x50\x10", re.S)
        tbody = bytes(image.img[teardown:ends[teardown]])
        sites = [teardown + t.start() for t in tail.finditer(tbody)
                 if teardown + t.start() + 13 + struct.unpack_from("<i", t.group(1))[0] == destroy]
        self.assertEqual(len(sites), 1, f"{tag}: the teardown's TlsfAllocator::destroy")

        known = KNOWN.get(build)
        if known:
            self.assertEqual((create, callers[0], field, teardown, sites[0]), known, f"{tag}: reference RVAs")

        rec_path = ROOT / f"sigdb/builds/client/{hashlib.sha256(path.read_bytes()).hexdigest()}.json"
        if rec_path.is_file() and build in NEW_BUILDS:
            rec = json.loads(rec_path.read_text())
            self.assertTrue(rec["features"][FEATURE], f"{tag}: build record lacks {FEATURE}")
            self.assertEqual(int(rec["symbols"][CREATE], 16), create, f"{tag}: record {CREATE}")
            self.assertEqual(int(rec["constants"]["build/water.display_size"], 16), DISPLAY_SIZE, f"{tag}: record size")

        print(f"client {build} {FEATURE} OK: create={create:#x} caller={callers[0]:#x} field={field:#x} "
              f"teardown={teardown:#x} destroy-at={sites[0]:#x}")

    def test_servers_have_no_display_heap(self):
        servers = [p for side, p in TARGETS if side == "server"]
        if not servers:
            self.skipTest("no server binaries supplied")
        client = {name: d for name, d, _ in compose("client")}["build.json"]
        server = {name: d for name, d, _ in compose("server")}["build.json"]
        self.assertNotIn(CREATE, server["symbols"], "the display create is client-only")
        self.assertNotIn(FEATURE, server["features"], f"{FEATURE} is client-only")
        pattern = _wild(client["symbols"][CREATE]["find"][0]["pattern"])
        for path in servers:
            with self.subTest(exe=str(path)):
                image = Image(path)
                build = _build_of("server", path)
                hits = image.find(pattern)
                self.assertEqual(len(hits), 1, f"server {build}: the copy")
                copy = hits[0]
                self.assertEqual(_callers(image, copy), [], f"server {build}: the copy has a caller")
                if build in SERVER_COPY:
                    self.assertEqual(copy, SERVER_COPY[build], f"server {build}: reference RVA")
                print(f"server {build}: uncalled copy at {copy:#x}")


def _discover(argv):
    if len(argv) == 2 and Path(argv[1]).is_dir():
        found = []
        for d in sorted(Path(argv[1]).iterdir()):
            if d.name.startswith("client-") and (d / "enshrouded.exe").is_file():
                found.append(("client", d / "enshrouded.exe"))
            elif d.name.startswith("server-") and (d / "enshrouded_server.exe").is_file():
                found.append(("server", d / "enshrouded_server.exe"))
        return found
    if len(argv) in (2, 3):
        return [("client", Path(argv[1]))] + ([("server", Path(argv[2]))] if len(argv) == 3 else [])
    raise SystemExit("usage: water_display_dynamic_sigdb_test.py CLIENT_EXE [SERVER_EXE]  OR  BINARIES_DIR")


if __name__ == "__main__":
    TARGETS = _discover(sys.argv)
    unittest.main(argv=sys.argv[:1])
