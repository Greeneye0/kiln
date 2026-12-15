# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for kiln.net's watch over the game's network session and its receive budget (sigdb
features net.packet_pool and net.receive_budget in sigdb/symbols/server.d/net.json; docs/re/network.md "The receive
livelock"; the owner's server stall of 2026-12-01). These tests never execute a game binary.

The session thread's receive step takes every waiting packet before the session sends anything; when packets come in
at least as fast as it handles them it never sends again and the online layer's packet pool (2048 packets) fills. kiln.net
reads that pool once per server frame and, on the dedicated server, ends a call of the receive step after a bound, at the
top of a turn, along the loop's own way out.

    KILN_NET_SERVER_EXE_27410843=<read-only copy of enshrouded_server.exe 8fbc801b> \\
    KILN_NET_SERVER_EXE_27235125=<read-only copy of enshrouded_server.exe 41bef056> \\
    KILN_NET_SERVER_EXE_27094742=<read-only copy of enshrouded_server.exe 3eda8e4e> \\
    KILN_NET_SERVER_EXE_27054986=<read-only copy of enshrouded_server.exe d6037fd6> \\
    KILN_NET_SERVER_EXE=<read-only copy of enshrouded_server.exe f0d824be (26430253)> \\
        python3 -I tools/sigport/tests/test_net_health.py
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver, parse

ROOT = Path(__file__).resolve().parents[3]
FRAGMENT = ROOT / "sigdb/symbols/server.d/net.json"
CLIENT_FRAGMENT = ROOT / "sigdb/symbols/client.d/net.json"

# The reviewed places per server build.
BUILDS = {
    "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": {  # 27410843 (Hotfix 9)
        "env": "KILN_NET_SERVER_EXE_27410843", "steam": 27410843,
        "PacketPoolAlloc": 0x9DD990, "PoolAlloc": 0x5495A0, "OnlineAllocPacket": 0x9DD900,
        "SessionReceiveLoop": 0xA238B0, "SessionReceiveEntry": 0xA238D2, "SessionReceiveNext": 0xA238F8,
        "SessionReceiveExit": 0xA23B41, "provider_receive": 0xA065B0, "free_packet": 0x9E3C80, "pool_made": 0x9DFFED,
        "receive_call": 0xA2361E, "send": 0xA23C60,
    },
    "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": {  # 27235125 (update of 2026-12-08)
        "env": "KILN_NET_SERVER_EXE_27235125", "steam": 27235125,
        "PacketPoolAlloc": 0x9DD7B0, "PoolAlloc": 0x549540, "OnlineAllocPacket": 0x9DD720,
        "SessionReceiveLoop": 0xA236D0, "SessionReceiveEntry": 0xA236F2, "SessionReceiveNext": 0xA23718,
        "SessionReceiveExit": 0xA23961, "provider_receive": 0xA063D0, "free_packet": 0x9E3AA0, "pool_made": 0x9DFE0D,
        "receive_call": 0xA2343E, "send": 0xA23A80,
    },
    "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956": {  # 27094742 (hotfix of 2026-12-02)
        "env": "KILN_NET_SERVER_EXE_27094742", "steam": 27094742,
        "PacketPoolAlloc": 0x9DD920, "PoolAlloc": 0x549530, "OnlineAllocPacket": 0x9DD890,
        "SessionReceiveLoop": 0xA23840, "SessionReceiveEntry": 0xA23862, "SessionReceiveNext": 0xA23888,
        "SessionReceiveExit": 0xA23AD1, "provider_receive": 0xA06540, "free_packet": 0x9E3C10, "pool_made": 0x9DFF7D,
    },
    "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": {  # 27054986 (live since 2026-12-01)
        "env": "KILN_NET_SERVER_EXE_27054986", "steam": 27054986,
        "PacketPoolAlloc": 0x9DD390, "PoolAlloc": 0x549580, "OnlineAllocPacket": 0x9DD300,
        "SessionReceiveLoop": 0xA232B0, "SessionReceiveEntry": 0xA232D2, "SessionReceiveNext": 0xA232F8,
        "SessionReceiveExit": 0xA23541, "provider_receive": 0xA05FB0, "free_packet": 0x9E3680, "pool_made": 0x9DF9ED,
    },
    "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2": {  # 26430253
        "env": "KILN_NET_SERVER_EXE", "steam": 26430253,
        "PacketPoolAlloc": 0x9CB760, "PoolAlloc": 0x545A00, "OnlineAllocPacket": 0x9CB6D0,
        "SessionReceiveLoop": 0xA116A0, "SessionReceiveEntry": 0xA116C2, "SessionReceiveNext": 0xA116E8,
        "SessionReceiveExit": 0xA11931, "provider_receive": None, "free_packet": None, "pool_made": 0x9CDDBD,
    },
}
POOL = {"net/online.pool": 0x38, "net/pool.used": 0x18, "net/pool.peak": 0x1C, "net/pool.allocs": 0x20,
        "net/pool.capacity": 0x28, "net/pool.stride": 0x2C, "net/session.provider": 0x10, "net/provider.online": 0x8,
        "net/gs.session": 0x10}


class Definitions(unittest.TestCase):
    """What needs no exe: the definitions' shape."""

    def setUp(self):
        self.doc = json.loads(FRAGMENT.read_text())

    def test_the_features_name_their_pieces_and_no_role_needs_them(self):
        f = self.doc["features"]
        self.assertEqual({"net/PacketPoolAlloc", "@net.packet_pool", "net/PoolAlloc", "@net.session_provider"},
                         set(f["net.packet_pool"]["symbols"]))
        self.assertEqual(set(POOL), set(f["net.packet_pool"]["constants"]))
        self.assertEqual({"net/SessionReceiveLoop", "net/SessionReceiveEntry", "net/SessionReceiveNext",
                          "net/SessionReceiveExit", "@net.receive_exit"}, set(f["net.receive_budget"]["symbols"]))
        # the server role comes up without either (kiln.net's init_health fails soft)
        for feature in ("net.transport", "net.players", "net.kick", "net.transport_take"):
            for name in f["net.packet_pool"]["symbols"] + f["net.receive_budget"]["symbols"]:
                self.assertNotIn(name, f[feature]["symbols"], feature)

    def test_the_budget_is_qualified_on_exactly_the_measured_builds(self):
        # kiln.net installs the receive budget only where KilnApi.feature("qualified/net.receive_budget") is true: the
        # feature on, not held, and the running exe one of its qualification's builds (sigdb::qualified). It sets rip on
        # the game's session thread, so patterns that match on a new build are not enough: the builds are exactly the ones
        # this test measures (ServerBuild below), and nothing about a build is compiled into kiln-net.
        gate = self.doc["features"]["net.receive_budget"]["qualification"]
        self.assertEqual(("server", "static"), (gate["side"], gate["level"]))
        builds = {b["exe_sha256"]: b for b in gate["builds"]}
        self.assertEqual(len(builds), len(gate["builds"]))
        self.assertEqual(set(BUILDS), set(builds))
        self.assertEqual({sha: want["steam"] for sha, want in BUILDS.items()},
                         {sha: b["steam_build"] for sha, b in builds.items()})
        # the feature has no constants: an entry measures the exe alone
        self.assertNotIn("constants", self.doc["features"]["net.receive_budget"])
        self.assertTrue(all(b.get("constants", {}) == {} for b in gate["builds"]))
        self.assertNotIn("qualification", self.doc["features"]["net.packet_pool"])  # guarded reads: on wherever they resolve
        import re
        source = (ROOT / "native/services/net/net.cpp").read_text(encoding="utf-8")
        self.assertIn('feat("qualified/net.receive_budget")', source)
        self.assertEqual([], re.findall(r"[0-9a-f]{64}", source), "no exe SHA in kiln-net")

    def test_the_client_does_not_get_them(self):
        # client.d/net.json stands alone (no "extends"): a hosting client keeps the game's own receive step
        client = json.loads(CLIENT_FRAGMENT.read_text())
        self.assertNotIn("extends", client)
        self.assertNotIn("net.receive_budget", client["features"])
        self.assertNotIn("net.packet_pool", client["features"])

    def test_the_mid_sites_are_whole_instructions_without_rip(self):
        s = self.doc["symbols"]
        entry = s["net/SessionReceiveEntry"]["find"][0]
        nxt = s["net/SessionReceiveNext"]["find"][0]
        # xor ebx, ebx; nop dword [rax] (6 bytes) / mov r8, [r15 + disp32] (7 bytes): what kiln.hooks moves
        self.assertTrue(entry["pattern"].startswith("33 DB 0F 1F 40 00 "))
        self.assertTrue(nxt["pattern"].startswith("4D 8B 87 ?? ?? ?? ?? "))
        self.assertEqual("net/SessionReceiveLoop", entry["scope"]["symbol"])
        self.assertEqual("net/SessionReceiveLoop", nxt["scope"]["symbol"])
        _, holes, _ = parse(s["net/SessionReceiveLoop"]["find"][0]["pattern"])
        self.assertEqual(("net/SessionReceiveExit", "rel32"), holes[-1][:2])


class ServerBuild(unittest.TestCase):
    sha = None

    @classmethod
    def setUpClass(cls):
        if cls.sha is None:
            raise unittest.SkipTest("base class")
        cls.want = BUILDS[cls.sha]
        exe = os.environ.get(cls.want["env"])
        if not exe:
            raise unittest.SkipTest(f"set {cls.want['env']} to a read-only copy of the server exe {cls.sha[:8]}")
        cls.exe = Path(exe)
        cls.image = Image(cls.exe)
        cls.resolver = Resolver(cls.image, merged(ROOT / "sigdb/symbols/server.json"))
        cls.syms, cls.consts, cls.features = cls.resolver.run()

    def call_target(self, at):
        img = self.image.img
        self.assertEqual(0xE8, img[at])
        return at + 5 + struct.unpack_from("<i", img, at + 1)[0]

    def test_exact_build(self):
        self.assertEqual(self.sha, hashlib.sha256(self.exe.read_bytes()).hexdigest())

    def test_the_features_resolve_at_the_reviewed_places(self):
        self.assertTrue(self.features.get("net.packet_pool"))
        self.assertTrue(self.features.get("net.receive_budget"))
        for name in ("PacketPoolAlloc", "PoolAlloc", "OnlineAllocPacket", "SessionReceiveLoop", "SessionReceiveEntry",
                     "SessionReceiveNext", "SessionReceiveExit"):
            self.assertEqual(self.want[name], self.syms[f"net/{name}"]["rva"], name)
        for name, value in POOL.items():
            self.assertEqual(value, self.consts[name]["value"], name)

    def test_the_pool_holds_2048_packets_of_1500_bytes(self):
        img = self.image.img
        at = self.want["pool_made"]  # call pool_init(online + 0x38, {buffer, 0x2fc000}, 0x5f8)
        self.assertEqual(bytes.fromhex("41 b8 f8 05 00 00"), bytes(img[at - 0x15:at - 0xF]))
        self.assertEqual(bytes.fromhex("49 8d 4c 24 38"), bytes(img[at - 5:at]))
        size = struct.unpack_from("<I", img, at - 0x19)[0]  # mov qword [rsp+0x38], 0x2fc000 (its imm32) just before
        self.assertEqual(0x2FC000, size)
        self.assertEqual(2048, size // 0x5F8)
        self.assertEqual(0, size % 0x5F8)
        # the allocation refuses more than one packet: cmp rdx, 0x5dc (1500)
        self.assertEqual(bytes.fromhex("48 81 fa dc 05 00 00"), bytes(img[self.want["PacketPoolAlloc"] + 0x12:self.want["PacketPoolAlloc"] + 0x19]))

    def test_the_loop_returns_only_when_no_packet_waits(self):
        img = self.image.img
        loop, nxt, exit_ = self.want["SessionReceiveLoop"], self.want["SessionReceiveNext"], self.want["SessionReceiveExit"]
        # the take: mov r8, [r15 + ..]; lea rcx, [rbp-0x68]; mov rdx, [r15+0x10]; mov r9, rbx (rbx = 0: no wait); call
        self.assertEqual(bytes.fromhex("48 8d 4d 98 49 8b 57 10 4c 8b cb"), bytes(img[nxt + 7:nxt + 18]))
        self.assertEqual(bytes.fromhex("33 db"), bytes(img[self.want["SessionReceiveEntry"]:self.want["SessionReceiveEntry"] + 2]))
        if self.want["provider_receive"]:
            self.assertEqual(self.want["provider_receive"], self.call_target(nxt + 18))
        # the status test: cmp [rbp-0x68], bl; jne exit (the only way out of the online mode's loop)
        self.assertEqual(bytes.fromhex("38 5d 98 0f 85"), bytes(img[nxt + 23:nxt + 28]))
        self.assertEqual(exit_, nxt + 32 + struct.unpack_from("<i", img, nxt + 28)[0])
        # the exit is the epilogue: r13 from the frame, the stack back, the prologue's pushes popped
        self.assertEqual(bytes.fromhex("4c 8b ac 24 80 01 00 00 48 81 c4 30 01 00 00 41 5f 41 5e 41 5c 5f 5e 5b 5d c3"),
                         bytes(img[exit_:exit_ + 26]))
        self.assertEqual(bytes.fromhex("4c 89 ac 24 80 01 00 00"), bytes(img[loop + 0x1A:loop + 0x22]))  # where r13 was saved
        # the loop back-edge: each turn frees its packet, then jmp to the turn's top (above the take)
        rx, _, _ = parse("49 8B 4F 10 49 8B D5 E8 ?? ?? ?? ?? 0F 10 05 ?? ?? ?? ?? 0F 11 45 18 E9")
        hits = self.resolver.scan(rx, loop, loop + 1024)
        self.assertEqual(1, len(hits))
        jmp = hits[0] + 23
        top = jmp + 5 + struct.unpack_from("<i", img, jmp + 1)[0]
        self.assertTrue(loop < top < nxt, f"the back-edge goes to {top:#x}, above the take at {nxt:#x}")
        if self.want["free_packet"]:
            self.assertEqual(self.want["free_packet"], self.call_target(hits[0] + 7))
        if "receive_call" in self.want:
            # The caller ignores the receive result and immediately sends on the same session (mov rcx, rbx).
            at = self.want["receive_call"]
            self.assertEqual(loop, self.call_target(at))
            self.assertEqual(bytes.fromhex("48 8B CB"), img[at + 5:at + 8])
            self.assertEqual(self.want["send"], self.call_target(at + 8))
            # Both routines release their own provider lock before returning to the loop.
            for name, acquire, release in (("provider_receive", 0x2A, 0x6F), ("free_packet", 0x1E, 0x75)):
                addr = self.want[name]
                self.assertEqual(bytes.fromhex("F0 81 07 00 00 01 00"), img[addr + acquire:addr + acquire + 7])
                self.assertEqual(bytes.fromhex("F0 81 07 00 00 FF 7F"), img[addr + release:addr + release + 7])


    def test_no_branch_lands_inside_the_patched_bytes(self):
        # kiln.hooks writes a 5-byte jmp over each mid site, or 14 bytes when no memory is near the exe: no rel32 call,
        # jmp or jcc anywhere in .text, and no rel8 branch of the loop, may target a byte after the first of those 14
        import re
        img, text, base = self.image.img, self.image.text, self.image.text_va
        windows = [(self.want[n] + 1, self.want[n] + 14) for n in ("SessionReceiveEntry", "SessionReceiveNext")]
        bad = []
        for m in re.finditer(rb"[\xe8\xe9]", text):
            i = m.start()
            if i + 5 <= len(text):
                tgt = base + i + 5 + struct.unpack_from("<i", text, i + 1)[0]
                bad += [(base + i, tgt) for a, b in windows if a <= tgt < b]
        for m in re.finditer(rb"\x0f[\x80-\x8f]", text):
            i = m.start()
            if i + 6 <= len(text):
                tgt = base + i + 6 + struct.unpack_from("<i", text, i + 2)[0]
                bad += [(base + i, tgt) for a, b in windows if a <= tgt < b]
        loop = self.want["SessionReceiveLoop"]
        for i in range(loop, self.want["SessionReceiveExit"]):
            if img[i] in range(0x70, 0x80) or img[i] == 0xEB:
                tgt = i + 2 + struct.unpack_from("<b", img, i + 1)[0]
                # a byte that only looks like a rel8 branch is no branch: only targets inside a window count, and
                # those are reported for a look
                bad += [(i, tgt) for a, b in windows if a <= tgt < b and img[i - 1] not in (0x0F,)]
        self.assertEqual([], [(hex(a), hex(t)) for a, t in bad])


class Server27410843(ServerBuild):
    sha = "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"


class Server27235125(ServerBuild):
    sha = "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"


class Server27094742(ServerBuild):
    sha = "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956"


class Server27054986(ServerBuild):
    sha = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605"


class Server26430253(ServerBuild):
    sha = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2"


del ServerBuild

if __name__ == "__main__":
    unittest.main()
