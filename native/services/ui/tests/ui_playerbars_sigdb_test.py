#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify kiln.ui.playerbars (sigdb features ui.player_bars and ui.focus_full_cue) on read-only PE copies.

    python3 -I native/services/ui/tests/ui_playerbars_sigdb_test.py [--client <client.exe>]...

Without --client only the definitions and source hygiene are checked. With --client: every symbol and constant
resolves; ui/ResourceBar's entry has >= 5 clean bytes; the three HUD styles belong to the bars the HUD fills from the play
data's health, mana and stamina pairs (followed through HudStatus: play pair -> frame slot -> ResourceBarUpdate's bar ->
the ResourceBar call with that bar and style); the focus style's call follows the focus pass's ResourceBarUpdate of the
same bar; the tick fraction is the float ResourceBar compares with 0 before drawing ticks; the HUD cue posts the type
the focus bar pass consumes. ResourceBar reads six colour pairs from the HUD style, including the shield's rising pair.
"""
import argparse
import json
from pathlib import Path
import re
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = "ui.player_bars"
CUE = "ui.focus_full_cue"
SYMBOLS = ("ui/ResourceBar", "ui/ResourceBarUpdate", "ui/HudStatus", "ui/GameUiFrame", "ui/UiApp")
CONSTANTS = ("ui/pb.style_health", "ui/pb.style_mana", "ui/pb.style_stamina", "ui/pb.style_focus", "ui/pb.bundle",
             "ui/pb.bar_tick", "ui/pb.bar_values", "ui/sys.frame_arg", "ui/sys.viewport", "ui/sys.px_per_unit")
CLIENTS = []


def tree():
    return Tree(ROOT / "sigdb" / "symbols" / "client.json")


class Definitions(unittest.TestCase):
    def test_features(self):
        doc = tree().doc
        own = json.loads((ROOT / "sigdb/symbols/client.d/ui-player-bars.json").read_text(encoding="utf-8"))
        feat = doc["features"][FEATURE]
        self.assertLessEqual(set(SYMBOLS), set(feat["symbols"]))
        self.assertLessEqual(set(CONSTANTS), set(feat["constants"]))
        self.assertIn("ui/HudEventPost", doc["features"][CUE]["symbols"])
        self.assertIn("ui/hud.special_full", doc["features"][CUE]["constants"])
        for name, d in own["symbols"].items():
            for spec in d["find"]:
                self.assertIn("pattern", spec, name)
                self.assertNotIn("rva", spec, name)

    def test_no_hardcoded_offsets(self):
        rx = re.compile(r"\b0x[0-9a-fA-F]{3,}\b")
        # the bounds checks in ui_playerbars_core.h (layout_fits) are sanity limits, not offsets
        for rel in ("native/core/abi/services/kiln_ui_playerbars.h", "native/core/src/services/ui_native_playerbars.cpp"):
            text = (ROOT / rel).read_text(encoding="utf-8")
            code = "\n".join(l.split("//")[0] for l in text.splitlines())
            self.assertEqual(rx.findall(code), [], f"{rel} must take game offsets from sigdb")


def insns(img, rva, size):
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = False
    return list(md.disasm(img.img[rva:rva + size], rva))


def target(ins):
    try:
        return int(ins.op_str, 16)
    except ValueError:
        return None


def client_case(path):
    class Client(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.img = Image(str(path))
            cls.syms, cls.consts, cls.feats = Resolver(cls.img, tree().doc).run()

        def rva(self, name):
            return self.syms[name]["rva"]

        def c(self, name):
            return self.consts[name]["value"]

        def test_resolve(self):
            self.assertTrue(self.feats.get(FEATURE), f"{path}: {FEATURE} off")
            self.assertTrue(self.feats.get(CUE), f"{path}: {CUE} off")
            for s in SYMBOLS + ("ui/HudEventPost",):
                self.assertTrue(self.syms.get(s, {}).get("ok"), s)
            for k in CONSTANTS + ("ui/hud.special_full",):
                self.assertTrue(self.consts.get(k, {}).get("ok"), k)
            styles = [self.c(f"ui/pb.style_{n}") for n in ("health", "mana", "stamina", "focus")]
            self.assertEqual(len(set(styles)), 4, "four distinct bar styles")
            self.assertTrue(0 <= self.c("ui/pb.bar_tick") < 0x100 and 0 <= self.c("ui/pb.bar_values") < 0x100)

        def test_shield_style_extent(self):
            self.assertTrue(self.feats.get("ui.shield_bars"))
            size = self.c("ui/pb.style_stamina") - self.c("ui/pb.style_health")
            self.assertEqual(size, 6 * 8)
            self.assertEqual(self.c("ui/pb.style_rising") + 8, size)
            # ResourceBar saves its style argument (R8) in R14. Stop when that register is reused.
            style, offsets = False, set()
            for ins in insns(self.img, self.rva("ui/ResourceBar"), 8192):
                if ins.mnemonic == "mov" and ins.op_str == "r14, r8":
                    style = True
                elif style and (ins.op_str.startswith("r14, ") or ins.mnemonic == "ret"):
                    break
                elif style and (m := re.search(r"qword ptr \[r14(?: \+ (0x[0-9a-f]+|\d+))?\]", ins.op_str)):
                    offsets.add(int(m.group(1) or "0", 0))
            self.assertEqual(offsets, set(range(0, size, 8)))

        def test_overhead_shield_style_extent(self):
            self.assertTrue(self.feats.get("ui.shield_overhead"))
            self.assertEqual(self.c("ui/ohb.trail_colour"), 4 * 8)
            # The widget passes a block of three 16-byte groups. Its trail uses all eight bytes of colour five.
            code = insns(self.img, self.rva("ui/OverheadBarFill"), 1024)
            self.assertTrue(any(i.mnemonic == "mov" and i.op_str == "r15, rdx" for i in code))
            self.assertTrue(any(i.mnemonic == "mov" and i.op_str == "rax, qword ptr [r15 + 0x20]" for i in code))

        def test_entry_hook(self):
            code = insns(self.img, self.rva("ui/ResourceBar"), 32)
            covered = 0
            for ins in code:
                self.assertFalse(ins.mnemonic.startswith(("j", "call", "ret")), "no branch in the entry bytes")
                covered += ins.size
                if covered >= 5:
                    break
            self.assertGreaterEqual(covered, 5)

        def test_hud_styles_are_the_vitals(self):
            # Follow HudStatus: movsd xmmN, [rax + play.<pair>] -> movsd [rsp + S], xmmN -> lea rdx, [rsp + S] + rcx =
            # bar -> call ResourceBarUpdate; then lea r8, [rsi + style] + lea rdx, [rdi + bar] -> call ResourceBar.
            play = {self.consts[f"ui/play.{k}"]["value"]: k for k in ("health", "mana", "stamina")}
            upd, bar_fn = self.rva("ui/ResourceBarUpdate"), self.rva("ui/ResourceBar")
            xmm, slot, bar_of_reg, rdx_slot, rcx_bar, r8, rdx_bar = {}, {}, {}, None, None, None, None
            bar_resource, style_resource = {}, {}
            for ins in insns(self.img, self.rva("ui/HudStatus"), 4096):
                op = ins.op_str
                m = re.match(r"(xmm\d+), qword ptr \[rax \+ (0x[0-9a-f]+)\]", op)
                if ins.mnemonic == "movsd" and m and int(m.group(2), 16) in play:
                    xmm[m.group(1)] = play[int(m.group(2), 16)]
                m = re.match(r"qword ptr \[rsp \+ (0x[0-9a-f]+)\], (xmm\d+)", op)
                if ins.mnemonic == "movsd" and m and m.group(2) in xmm:
                    slot[int(m.group(1), 16)] = xmm[m.group(2)]
                m = re.match(r"rdx, \[rsp \+ (0x[0-9a-f]+)\]", op)
                if ins.mnemonic == "lea" and m:
                    rdx_slot = int(m.group(1), 16)
                m = re.match(r"(rcx|rbx), \[rdi \+ (0x[0-9a-f]+)\]", op)
                if ins.mnemonic == "lea" and m:
                    bar_of_reg[m.group(1)] = int(m.group(2), 16)
                    if m.group(1) == "rcx":
                        rcx_bar = int(m.group(2), 16)
                if ins.mnemonic == "mov" and op == "rcx, rbx" and "rbx" in bar_of_reg:
                    rcx_bar = bar_of_reg["rbx"]
                m = re.match(r"r8, \[rsi \+ (0x[0-9a-f]+)\]", op)
                if ins.mnemonic == "lea" and m:
                    r8 = int(m.group(1), 16)
                m = re.match(r"rdx, \[rdi \+ (0x[0-9a-f]+)\]", op)
                if ins.mnemonic == "lea" and m:
                    rdx_bar = int(m.group(1), 16)
                if ins.mnemonic == "call":
                    t = target(ins)
                    if t == upd and rdx_slot in slot and rcx_bar is not None:
                        bar_resource[rcx_bar] = slot[rdx_slot]
                    if t == bar_fn and r8 is not None and rdx_bar in bar_resource:
                        style_resource[r8] = bar_resource[rdx_bar]
                    rcx_bar = None
            self.assertEqual(style_resource, {self.c("ui/pb.style_health"): "health", self.c("ui/pb.style_mana"): "mana",
                                              self.c("ui/pb.style_stamina"): "stamina"})

        def test_focus_style_and_tick(self):
            # The focus pass: ResourceBarUpdate(rdi = bar) then ResourceBar(rdx = rdi, style focus) on the same bar.
            rb = self.rva("ui/ResourceBar")
            calls = [r for r in self.img.find("E8 ?? ?? ?? ??", 10 ** 6)
                     if r + 5 + int.from_bytes(self.img.img[r + 1:r + 5], "little", signed=True) == rb]
            focus_sites = []
            for r in calls:
                before = self.img.img[r - 7:r]
                if before[:3] == b"\x49\x81\xc0" and int.from_bytes(before[3:7], "little") == self.c("ui/pb.style_focus"):
                    focus_sites.append(r)
            self.assertEqual(len(focus_sites), 1, "one ResourceBar call with the focus style")
            # the tick fraction: movss xmm4, [rdi + tick] then compared with 0 (xmm6 = 0.0) before the tick loop
            code = insns(self.img, rb, 512)
            idx = [i for i, ins in enumerate(code) if ins.mnemonic == "movss" and
                   ins.op_str == f"xmm4, dword ptr [rdi + {hex(self.c('ui/pb.bar_tick'))}]"]
            self.assertEqual(len(idx), 1)
            nxt = [f"{x.mnemonic} {x.op_str}" for x in code[idx[0] + 1:idx[0] + 4]]
            self.assertIn("comiss xmm4, xmm6", nxt)

        def test_cue_type_consumed_by_focus_pass(self):
            # The focus pass asks the HUD event list for the same type (mov cl, type; call UiEventTake).
            t = self.c("ui/hud.special_full")
            sites = self.img.find(f"33 D2 B1 {t:02X} E8 ?? ?? ?? ?? 84 C0 74 ?? 48 8B 0D", 10)
            self.assertEqual(len(sites), 1, "one consumer of the focus-full HUD event")

    Client.__name__ = f"ClientPlayerBars_{Path(path).parent.name}"
    return Client


def load_tests(loader, tests, pattern):
    suite = unittest.TestSuite()
    suite.addTests(loader.loadTestsFromTestCase(Definitions))
    for c in CLIENTS:
        suite.addTests(loader.loadTestsFromTestCase(client_case(c)))
    return suite


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--client", action="append", default=[])
    args, rest = ap.parse_known_args()
    CLIENTS = args.client
    unittest.main(argv=[sys.argv[0]] + rest)
