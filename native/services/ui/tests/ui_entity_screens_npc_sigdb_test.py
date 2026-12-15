#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify NPC crafting through the game's NPC window (ui.entity_screens.npc, kiln#179) on read-only PE copies.

    python3 -I native/services/ui/tests/ui_entity_screens_npc_sigdb_test.py --client <client.exe> --server <server.exe>

Requires Capstone. No game code is run and no file is mutated. kiln#179: Ui.OpenEntityScreen(NpcCrafting) set HUD 27
with the target and the workshop and answered Opened, but the game drew no crafting menu. Checked here on clients
26430625, 27054636 and 27063612 (out/npc-craft-179/ROOT-CAUSE.md):
  - the HUD dispatcher draws NpcCrafting (27) only for mode 2 (its head; f(27) is false), StationBasedCrafting (25)
    for any mode;
  - PlayStateUi calls it with mode 3 every frame; the NPC window is its only caller with mode 2; PlayStateUi calls the
    HUD tracker first, then the NPC window, then the dispatcher;
  - the NPC window draws 27 only when the UI's previous HUD screen is NpcDialog (26), else it skips to its end (no
    window, no dispatcher call, no close);
  - the UI's HUD tracker writes that previous screen (GameUiData + 0x10 + tracked_prev = the window's prev) and only when
    play.hud changed;
  - kiln.ui.entityscreens' hook site at the window's gate: whole position-independent instructions for a 5- or 14-byte
    jump, no branch into them (the null-state path's jmp lands on its first byte), rcx the record and r15 the play data;
  - every new name resolves once at its measured address (one strategy per code shape), the feature's qualification
    holds each build's values, the adapter names exactly these anchors and compiles in no value; a changed gate turns
    off ui.entity_screens.npc only.
"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM, X86_OP_MEM, X86_REG_RIP  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "ui.entity_screens.npc"
BASE = "ui.entity_screens"
SHA = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"    # client 26430625
SHA2 = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c"   # client 27054636
SHA3 = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d"   # client 27063612
SHA4 = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33"   # client 27093864
SHA5 = "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6"   # client 27234833
SHA6 = "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478"   # client 27410447
SERVERS = {"f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",  # 26430253
           "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",  # 27054986
           "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956",  # 27094742
           "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3",  # 27235125
           "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"}  # 27410843
HUD_INGAME, HUD_STATION, HUD_DIALOG, HUD_NPC, HUD_46 = 1, 25, 26, 27, 46
NAMES = ("ui/EntityNpcWindow", "ui/EntityNpcGate", "ui/EntityNpcSkip", "ui/EntityNpcDraw", "ui/EntityNpcModeGate",
         "ui/EntityNpcTracker")
CAPTURED = ("ui/EntityNpcWindowCallee",)
CONSTANTS = ("ui/entity_npc.hud", "ui/entity_npc.npc", "ui/entity_npc.dialog", "ui/entity_npc.prev",
             "ui/entity_npc.tracked_prev")


def build(window, gate_strategy, dispatch, tracker_fn, psu, psu_calls, prev, window_end, **names):
    return dict(window=window, gate_strategy=gate_strategy, dispatch=dispatch, tracker_fn=tracker_fn, psu=psu,
                psu_calls=psu_calls, prev=prev, window_end=window_end,
                names={"ui/EntityNpcWindow": window, **names, "ui/EntityNpcWindowCallee": dispatch},
                constants={"ui/entity_npc.hud": 0x1CD8, "ui/entity_npc.npc": HUD_NPC, "ui/entity_npc.dialog": HUD_DIALOG,
                           "ui/entity_npc.prev": prev, "ui/entity_npc.tracked_prev": prev - 0x10})


# Per measured client: the NPC window (its chunks contiguous up to window_end), the names' addresses, PlayStateUi and its
# calls (tracker, window, dispatcher), the UI record's offset from GameUiData.
BUILDS = {
    SHA: build(0xC48D70, 0, 0xBE87D0, 0xB34CE0, 0xC603D0, (0x333, 0xB22, 0xDEF), 0x31A40, 0xC49B8B,
               **{"ui/EntityNpcGate": 0xC48DC7, "ui/EntityNpcSkip": 0xC49988, "ui/EntityNpcDraw": 0xC49AA5,
                  "ui/EntityNpcModeGate": 0xBE885E, "ui/EntityNpcTracker": 0xB34D59}),
    SHA2: build(0xC565E0, 1, 0xBF2F60, 0xB3B630, 0xC706E0, (0x330, 0xB22, 0xDEF), 0x31F90, 0xC5741D,
                **{"ui/EntityNpcGate": 0xC56637, "ui/EntityNpcSkip": 0xC5721A, "ui/EntityNpcDraw": 0xC5732F,
                   "ui/EntityNpcModeGate": 0xBF2FED, "ui/EntityNpcTracker": 0xB3B6A9}),
    SHA3: build(0xC56570, 1, 0xBF2F00, 0xB3B5D0, 0xC70570, (0x330, 0xB22, 0xDEF), 0x31F90, 0xC573AD,
                **{"ui/EntityNpcGate": 0xC565C7, "ui/EntityNpcSkip": 0xC571AA, "ui/EntityNpcDraw": 0xC572BF,
                   "ui/EntityNpcModeGate": 0xBF2F8D, "ui/EntityNpcTracker": 0xB3B649}),
    SHA4: build(0xC56B70, 1, 0xBF3470, 0xB3BB20, 0xC70B70, (0x330, 0xB22, 0xDEF), 0x31F90, 0xC579AD,
                **{"ui/EntityNpcGate": 0xC56BC7, "ui/EntityNpcSkip": 0xC577AA, "ui/EntityNpcDraw": 0xC578BF,
                   "ui/EntityNpcModeGate": 0xBF34FD, "ui/EntityNpcTracker": 0xB3BB99}),
    SHA5: build(0xC56DF0, 1, 0xBF36F0, 0xB3BD90, 0xC70DF0, (0x330, 0xB22, 0xDEF), 0x31F90, 0xC57C2D,
                **{"ui/EntityNpcGate": 0xC56E47, "ui/EntityNpcSkip": 0xC57A2A, "ui/EntityNpcDraw": 0xC57B3F,
                   "ui/EntityNpcModeGate": 0xBF377D, "ui/EntityNpcTracker": 0xB3BE09}),
    SHA6: build(0xC56EC0, 1, 0xBF37C0, 0xB3BE60, 0xC70EC0, (0x330, 0xB22, 0xDEF), 0x31F90, 0xC57CFD,
                **{"ui/EntityNpcGate": 0xC56F17, "ui/EntityNpcSkip": 0xC57AFA, "ui/EntityNpcDraw": 0xC57C0F,
                   "ui/EntityNpcModeGate": 0xBF384D, "ui/EntityNpcTracker": 0xB3BED9}),
}


def changed(image, edits):
    raw = bytearray(image.img)
    for at, data in edits:
        raw[at:at + len(data)] = data
    out = copy.copy(image)
    out.img = bytes(raw)
    return out


def qualified(image, doc, sha):
    """sigdb::qualified's rule over the data: the exe is a listed build and each of its measured values resolved so."""
    gate = doc.get("features", {}).get(FEATURE, {}).get("qualification", {})
    entry = next((b for b in gate.get("builds", []) if b.get("exe_sha256") == sha), None)
    if gate.get("side") != "client" or entry is None:
        return False
    _, constants, features = Resolver(image, doc).run()
    return bool(features.get(FEATURE)) and all(constants.get(n, {}).get("ok") and constants[n]["value"] == v
                                               for n, v in entry.get("constants", {}).items())


def cases(client, server):
    class EntityScreensNpcSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(client)
            with client.open("rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            cls.L = BUILDS.get(cls.sha, BUILDS[SHA])
            cls.tree = Tree(ROOT / "sigdb" / "symbols" / "client.json")
            base = cls.tree.doc["features"][BASE]
            wanted = set(NAMES) | set(base["symbols"])
            cls.doc = {
                "symbols": {n: d for n, d in cls.tree.doc["symbols"].items() if n in wanted},
                "constants": {n: d for n, d in cls.tree.doc["constants"].items()
                              if n in CONSTANTS or n in base["constants"]},
                "features": {n: d for n, d in cls.tree.doc["features"].items() if n in (FEATURE, BASE)},
            }
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.decoder.detail = True
            cls.window = cls.decode_range(cls.L["window"], cls.L["window_end"])
            cls.dispatch_head = cls.decode_range(cls.L["dispatch"], cls.L["dispatch"] + 0x140)
            cls.psu = cls.decode_range(cls.L["psu"], cls.L["psu"] + 0xE10)

        @classmethod
        def decode_range(cls, lo, hi):
            return {i.address: i for i in cls.decoder.disasm(cls.image.img[lo:hi], lo)}

        def at(self, code, address, mnemonic, operands):
            self.assertIn(address, code, f"{address:#x} is not an instruction boundary")
            i = code[address]
            self.assertEqual((i.mnemonic, i.op_str), (mnemonic, operands), f"{address:#x}")

        def calls_to(self, target):
            """Every direct call of `target` in .text (rel32)."""
            im, out = self.image, []
            for m in re.finditer(rb"\xe8", im.text):
                at = im.text_va + m.start()
                if at + 5 + struct.unpack_from("<i", im.text, m.start() + 1)[0] == target:
                    out.append(at)
            return out

        def own(self, name):
            finds = self.doc["symbols"][name]["find"]
            return finds[min(self.L["gate_strategy"], len(finds) - 1)] if len(finds) > 1 else finds[0]

        # ---- resolution ----

        def test_pinned_images(self):
            self.assertIn(self.sha, BUILDS, "the client exe is client 26430625, 27054636, 27063612, 27093864, 27234833 or 27410447")
            with server.open("rb") as stream:
                self.assertIn(hashlib.file_digest(stream, "sha256").hexdigest(), SERVERS)
            self.assertFalse(self.tree.problems, self.tree.problems)

        def test_resolution_is_unique_and_scoped(self):
            feature = self.doc["features"][FEATURE]
            self.assertEqual(set(feature["symbols"]), set(NAMES) | set(CAPTURED))
            self.assertEqual(set(feature["constants"]), set(CONSTANTS))
            for name, want in self.L["names"].items():
                with self.subTest(symbol=name):
                    result = self.symbols.get(name, {})
                    self.assertTrue(result.get("ok"), f"{name}: {result or 'definition missing'}")
                    self.assertEqual(result["rva"], want)
            for name in NAMES:
                finds = self.doc["symbols"][name]["find"]
                self.assertIn(len(finds), (1, 2), name)
                mine = self.own(name)
                for k, spec in enumerate(finds):
                    with self.subTest(pattern=name, strategy=k):
                        lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                        if "scope" in spec:
                            lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                            hi = min(hi, lo + spec["scope"]["size"])
                        else:
                            self.assertIn(name, ("ui/EntityNpcWindow", "ui/EntityNpcTracker"))
                            # an unscoped anchor is unique in the whole image
                            self.assertEqual(len(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi, 3)), 1)
                        self.assertEqual(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi),
                                         [self.L["names"][name] - spec.get("offset", 0)] if spec is mine else [])
            for name, want in self.L["constants"].items():
                with self.subTest(constant=name):
                    self.assertTrue(self.constants[name].get("ok"), self.constants[name])
                    self.assertEqual(self.constants[name]["value"], want)
                    own = json.dumps([self.own(n) for n in NAMES])
                    self.assertGreaterEqual(len(re.findall(re.escape("{" + name + ":"), own)),
                                            self.doc["constants"][name]["min_votes"], "min_votes captures on this build")
            self.assertTrue(self.features.get(FEATURE), f"{FEATURE} is missing or unavailable")
            self.assertTrue(self.features.get(BASE), f"{BASE} is missing or unavailable")
            # the window's dispatcher call is ui.entity_screens' dispatcher (the adapter's twin check)
            self.assertEqual(self.symbols["ui/EntityNpcWindowCallee"]["rva"], self.symbols["ui/EntityScreenDispatch"]["rva"])
            self.assertEqual(self.constants["ui/entity_npc.hud"]["value"], self.constants["ui/entity_screens.hud"]["value"])
            print("RESOLVED client: " + ", ".join(f"{n}={a:#x}" for n, a in self.L["names"].items()), flush=True)

        def test_measured_build_qualification(self):
            gate = self.doc["features"][FEATURE]["qualification"]
            self.assertEqual((gate.get("side"), gate.get("level")), ("client", "static"))
            self.assertEqual([b["exe_sha256"] for b in gate["builds"]], [SHA, SHA2, SHA3, SHA4, SHA5, SHA6])
            for b in gate["builds"]:
                with self.subTest(build=b["steam_build"]):
                    self.assertEqual(b["constants"], BUILDS[b["exe_sha256"]]["constants"])
            self.assertTrue(qualified(self.image, self.doc, self.sha))
            self.assertFalse(qualified(self.image, self.doc, "0" * 64))
            for server_sha in SERVERS:
                self.assertFalse(qualified(self.image, self.doc, server_sha))
            other = SHA2 if self.sha == SHA else SHA
            self.assertFalse(qualified(self.image, self.doc, other), "another build's values never qualify this exe")

        # ---- why NPC crafting needs the NPC window (kiln#179) ----

        def test_dispatcher_draws_27_only_for_mode_2(self):
            d = self.L["dispatch"]
            code = self.dispatch_head
            head = [code[a] for a in sorted(code)]
            # (type, mode): type in cl (kept in r14b/r15b), mode in edx (kept in edi)
            keep = next(i for i in head if i.mnemonic == "movzx" and i.op_str.endswith(", cl"))
            reg8 = {"r14d": "r14b", "r15d": "r15b"}[keep.op_str.split(",")[0]]
            self.assertTrue(any(i.mnemonic == "mov" and i.op_str == "edi, edx" for i in head))
            gate = self.symbols["ui/EntityNpcModeGate"]["rva"]
            self.at(code, gate, "cmp", f"{reg8}, 0x1b")
            self.at(code, gate + 4, "je", hex(gate + 4 + 2 + 6))
            self.at(code, gate + 6, "cmp", f"{reg8}, 0x2e")
            self.at(code, gate + 10, "jne", hex(gate + 10 + 2 + 0xA))
            self.at(code, gate + 12, "cmp", "edi, 2")
            self.at(code, gate + 15, "movzx", "ebx, bl")
            self.at(code, gate + 18, "cmove", "ebx, r12d")
            self.assertTrue(any(i.mnemonic == "mov" and i.op_str == "r12d, 1" and i.address < gate for i in head))
            # before the gate: bl = type 46/25 (sete), 20 (cmove 1), 19 (sete), 18 (cmove 1), 3 or f(type); 27 is none of
            # these unless f(27)
            pre = [i for i in head if i.address < gate]
            cmps = {int(i.op_str.split(", ")[1], 16) for i in pre if i.mnemonic == "cmp" and i.op_str.startswith(reg8)}
            self.assertEqual(cmps, {0x2E, 0x19, 0x14, 0x13, 0x12, 0x03})
            # f(type): the call right after the frame setup; its byte map says 1 only for 4..10 and 44
            f = int(next(i for i in pre if i.mnemonic == "call" and i.address > d + 0x30).op_str, 16)
            fcode = self.decode_range(f, f + 0x30)
            movzx = next(i for i in fcode.values() if i.mnemonic == "movzx" and "rdx + rax" in i.op_str)
            table = int(movzx.op_str.split("+ ")[-1].rstrip("]"), 16)
            self.assertIn("add eax, -4", " | ".join(f"{i.mnemonic} {i.op_str}" for i in fcode.values()))
            self.assertIn("cmp eax, 0x28", " | ".join(f"{i.mnemonic} {i.op_str}" for i in fcode.values()))
            byte_map = self.image.img[table:table + 0x29]
            jumps = struct.unpack_from("<II", self.image.img, table - 8)
            true_case = self.decode_range(jumps[0], jumps[0] + 3)
            self.at(true_case, jumps[0], "mov", "al, 1")
            drawn = [t for t in range(4, 4 + 0x29) if byte_map[t - 4] == 0]
            self.assertEqual(drawn, [4, 5, 6, 7, 8, 9, 10, 44])
            self.assertNotIn(HUD_NPC, drawn)
            # not drawn: al = 0 and return before the switch (no NpcCase, no crafting menu)
            refuse = next(i for i in head if i.mnemonic == "test" and i.op_str == "bl, bl")
            self.assertEqual(code[refuse.address + 2].mnemonic, "je")

        def test_mode_2_is_the_npc_window_and_play_state_ui_uses_mode_3(self):
            d, w = self.L["dispatch"], self.L["window"]
            modes = {}
            for at in self.calls_to(d):
                before = [i for i in self.decoder.disasm(self.image.img[at - 0x10:at], at - 0x10)]
                mode = next((i.op_str for i in reversed(before) if i.op_str.startswith("edx, ")), None)
                modes[at] = mode
            twos = [at for at, m in modes.items() if m == "edx, 2"]
            self.assertEqual(len(twos), 1, modes)
            self.assertEqual(twos[0], self.symbols["ui/EntityNpcDraw"]["rva"] + 0x17)
            self.assertTrue(w <= twos[0] < self.L["window_end"])
            p = self.L["psu"]
            tracker, window, dispatch = (p + o for o in self.L["psu_calls"])
            self.at(self.psu, tracker, "call", hex(self.L["tracker_fn"]))
            self.at(self.psu, window, "call", hex(w))
            self.at(self.psu, dispatch, "call", hex(d))
            self.at(self.psu, dispatch - 0x8, "mov", "edx, 3")
            self.assertLess(tracker, window)
            self.assertLess(window, dispatch)
            self.assertEqual(self.calls_to(w), [window], "PlayStateUi is the NPC window's only caller")
            self.assertEqual(self.calls_to(self.L["tracker_fn"]), [tracker], "PlayStateUi is the HUD tracker's only caller")

        def test_window_draws_27_only_after_the_dialog(self):
            w, g = self.L["window"], self.symbols["ui/EntityNpcGate"]["rva"]
            code = self.window
            prev = self.L["prev"]
            self.at(code, g - 7, "add", f"rcx, {prev:#x}")
            self.at(code, g, "movzx", "edi, byte ptr [r15 + 0x1cd8]")
            after = [code[a] for a in sorted(code) if g < a < g + 0x40]
            text = [f"{i.mnemonic} {i.op_str}" for i in after]
            flag = next(i for i in after if i.mnemonic == "mov" and i.op_str.endswith(", sil")).op_str.split(",")[0]
            k = text.index("cmp dil, 0x1b")
            self.assertEqual(text[k + 1].split()[0], "jne")
            self.assertEqual(text[k + 2], "cmp byte ptr [rcx], 0x1a")
            self.assertEqual(text[k + 3].split()[0], "je")
            self.assertEqual(text[k + 4], f"mov {flag}, sil")
            self.assertEqual(text[k + 5], "cmp dil, 0x1a")
            self.assertEqual(text[k + 6].split()[0], "jne")
            self.assertEqual(text[k + 7], f"mov {flag}, 1")
            self.assertEqual(int(after[k + 3].op_str, 16), after[k + 7].address, "27 after 26 sets the flag")
            # the skip: flag 0 -> mark +0x15, jump to the window's end (its epilogue): no window, no dispatcher, no close
            s = self.symbols["ui/EntityNpcSkip"]["rva"]
            self.at(code, s, "cmp", f"{flag}, 0")
            self.assertEqual(code[s + 7].mnemonic, "jne")
            self.at(code, s + 9, "mov", "byte ptr [r13 + 0x15], 1")
            end = int(code[s + 14].op_str, 16)
            self.assertEqual(code[s + 14].mnemonic, "jmp")
            self.assertGreater(end, self.symbols["ui/EntityNpcDraw"]["rva"], "the skip jumps past the dispatcher call")
            tail = [code[a] for a in sorted(code) if end <= a < end + 0x60]
            self.assertIn("ret", [i.mnemonic for i in tail])
            self.assertFalse([i for i in tail if i.mnemonic == "call" and int(i.op_str, 16) == self.L["dispatch"]])
            # the dispatcher call itself: HUD 27 or 46, mode 2
            dr = self.symbols["ui/EntityNpcDraw"]["rva"]
            self.at(code, dr, "movzx", "ecx, byte ptr [r15 + 0x1cd8]")
            self.at(code, dr + 8, "cmp", "cl, 0x1b")
            self.at(code, dr + 13, "cmp", "cl, 0x2e")
            self.at(code, dr + 18, "mov", "edx, 2")
            self.at(code, dr + 23, "call", hex(self.L["dispatch"]))

        def test_tracker_records_the_previous_screen_on_a_change(self):
            t = self.symbols["ui/EntityNpcTracker"]["rva"]
            code = self.decode_range(self.L["tracker_fn"], t + 0x80)
            tracked = self.L["prev"] - 0x10
            self.assertEqual(self.constants["ui/entity_npc.tracked_prev"]["value"], tracked)
            # base: rbx = GameUiData + 0x10 (state present), the window's rcx = GameUiData + prev
            text = [f"{code[a].mnemonic} {code[a].op_str}" for a in sorted(code)]
            self.assertIn("lea rax, [r12 + 0x10]", text)
            self.assertIn("cmovne rbx, rax", text)
            self.at(code, t, "movzx", "r14d, byte ptr [rdi + 0x1cd8]")
            last = code[t + 8].op_str.split("[rbx + ")[1].rstrip("]")
            self.at(code, t + 8, "movzx", f"r15d, byte ptr [rbx + {last}]")
            stores = [code[a] for a in sorted(code) if a > t and code[a].mnemonic == "mov" and "[rbx + 0x3" in code[a].op_str]
            ops = [i.op_str for i in stores]
            self.assertIn(f"byte ptr [rbx + {last}], r14b", ops)          # last-seen = the HUD now
            self.assertIn(f"byte ptr [rbx + {tracked:#x}], r15b", ops)    # previous = the old last-seen
            self.assertTrue(any(i.mnemonic == "setne" for i in code.values() if i.address > t), "written only on a change")

        def test_hook_site(self):
            g = self.symbols["ui/EntityNpcGate"]["rva"]
            code = self.window
            covered, at = [], g
            while at - g < 14:
                i = code[at]
                covered.append(i)
                at += i.size
            for i in covered:
                with self.subTest(insn=f"{i.address:#x} {i.mnemonic} {i.op_str}"):
                    self.assertFalse(i.mnemonic.startswith("j") or i.mnemonic in ("call", "ret"))
                    for op in i.operands:
                        self.assertFalse(op.type == X86_OP_MEM and op.mem.base == X86_REG_RIP, "rip-relative")
            self.assertGreaterEqual(covered[0].size, 5, "a 5-byte jump covers the first instruction")
            targets = {}
            for i in code.values():
                if (i.mnemonic.startswith("j") or i.mnemonic == "call") and i.operands and i.operands[0].type == X86_OP_IMM:
                    targets.setdefault(i.operands[0].imm, []).append(i.address)
            self.assertFalse([t for t in targets if g < t < at], "no branch lands inside the hooked instructions")
            # the only branch to the site: the null-state path (rcx and rbx get constants) jumps to its first byte
            self.assertEqual(len(targets.get(g, [])), 1)
            jmp = targets[g][0]
            self.assertEqual(code[jmp].mnemonic, "jmp")
            self.assertTrue(self.L["window"] < jmp < g)
            # registers the handler reads: r15 = the play data (state + 0x38), rcx = the record (GameUiData + prev)
            text = [f"{code[a].mnemonic} {code[a].op_str}" for a in sorted(code) if self.L["window"] <= a < g]
            self.assertIn("mov r15, qword ptr [r15 + 0x38]", text)
            self.assertIn(f"add rcx, {self.L['prev']:#x}", text)

        # ---- the adapter ----

        def test_adapter_names(self):
            source = (ROOT / "native/core/src/services/ui_native_entity_screens.cpp").read_text(encoding="utf-8")
            self.assertEqual(re.findall(r'"([0-9a-f]{64})"', source), [])
            self.assertIn('constexpr const char* kNpcRow = "ui.entity_screens.npc";', source)
            self.assertIn('"ui.entity_screens/NpcWindowGate"', source)
            fields = re.search(r"kNpcFields\[\] = \{([^}]*)\}", source).group(1)
            self.assertEqual(re.findall(r'"([^"]+)"', fields), list(CONSTANTS))
            self.assertIn('{"ui/EntityScreenDispatch", "ui/EntityNpcWindowCallee"}', source)
            self.assertIn('sig_symbol("ui/EntityNpcGate", &l.npc_gate)', source)
            self.assertIn("npc_npc != l.screen[KILN_UI_ENTITY_SCREEN_NPC_CRAFTING]", source)  # kiln.types NpcCrafting
            self.assertIn("npc_hud != l.hud", source)
            self.assertEqual(re.findall(r'\{"(ui/entity_npc\.[a-z_]+)", (0x[0-9a-f]+|\d+)\}', source), [])
            named = set(re.findall(r'"(ui/EntityNpc[A-Za-z]+)"', source))
            self.assertEqual(named, {"ui/EntityNpcWindowCallee", "ui/EntityNpcGate"})
            self.assertTrue(named <= set(self.doc["features"][FEATURE]["symbols"]))

        def test_a_changed_gate_turns_off_npc_crafting_only(self):
            g = self.symbols["ui/EntityNpcGate"]["rva"]
            code = self.window
            cmp = next(i for a, i in sorted(code.items()) if a > g and i.op_str == "byte ptr [rcx], 0x1a")
            # the gate compares with another screen: a captured value, so the qualification (data) refuses it
            image = changed(self.image, [(cmp.address + 2, b"\x1b")])
            _, constants, features = Resolver(image, self.doc).run()
            self.assertEqual(constants["ui/entity_npc.dialog"]["value"], 0x1B)
            self.assertFalse(qualified(image, self.doc, self.sha))
            self.assertTrue(features.get(BASE), "ui.entity_screens (station crafting, the v2 kinds) stays on")
            # the gate's code changed (its branch after the NpcCrafting test): it does not resolve, the feature is off
            jne = code[next(a for a in sorted(code) if a > g and code[a].op_str == "dil, 0x1b") + 4]
            self.assertEqual(jne.mnemonic, "jne")
            image = changed(self.image, [(jne.address + 1, b"\x06")])
            symbols, _, features = Resolver(image, self.doc).run()
            self.assertFalse(symbols["ui/EntityNpcGate"].get("ok"))
            self.assertFalse(features.get(FEATURE))
            self.assertTrue(features.get(BASE), "ui.entity_screens (station crafting, the v2 kinds) stays on")
            self.assertFalse(qualified(image, self.doc, self.sha))
            # the mode gate changed: also off
            mg = self.symbols["ui/EntityNpcModeGate"]["rva"]
            image = changed(self.image, [(mg + 14, b"\x03")])  # cmp edi, 3
            _, _, features = Resolver(image, self.doc).run()
            self.assertFalse(features.get(FEATURE))
            self.assertTrue(features.get(BASE))

    return EntityScreensNpcSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
