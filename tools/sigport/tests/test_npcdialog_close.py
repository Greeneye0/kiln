# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for a topic that closes the talk (sigdb feature npcspeech.close,
sigdb/symbols/client.d/npcdialog.json, docs/re/npc-speech.md section 7, Living Legends #49); never executes a game binary.

Kiln writes "close" as the line's end action PlayOutro (keen::DialogAction 1). The game reads the shown line's end action
only when the player dismisses the speech box, and then only requests a UI state (the one the Ancient Capital Holy
Flame's greeting requests through DialogUpdate); whether the window stays open is the topics' call. So "close" closed
nothing. Since 0.2.0-dev.32.3 kiln.npcspeech ends the talk at the pick: the window's draw (DialogWindow) runs a topic's
click (SayLine) inside it, and a 0 from the draw the HUD's NPC layer calls runs the game's own leave.

    KILN_NPCDIALOG_CLIENT_EXE=<read-only copy of a measured enshrouded.exe (a BUILDS row: 26430625, 27410447)> \\
        python3 -I tools/sigport/tests/test_npcdialog_close.py

The exact-build checks read the exe's row of BUILDS. A client record may qualify npcspeech.close only when its exe has a
row here and these checks pass on that exe (a new build: measure its row, run this on it, then
tools/sigport/build_record.py qualify).
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys
from types import SimpleNamespace
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver, parse

ROOT = Path(__file__).resolve().parents[3]
CLIENT_ENV = "KILN_NPCDIALOG_CLIENT_EXE"
SHA = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77"  # client 26430625
FRAGMENT = ROOT / "sigdb/symbols/client.d/npcdialog.json"
SERVICE = ROOT / "native/services/npcspeech/npcspeech.cpp"
FEATURE = "npcspeech.close"
WINDOW, LAYER, SAY, UPDATE = "npcdialog/DialogWindow", "npcdialog/NpcLayerWindowCall", "npcdialog/SayLine", "npcdialog/DialogUpdate"

# The measured client builds, by exe SHA-256. Per build:
#   DIALOG_WINDOW; LAYER_CALL in doNpcUIWindow: call DialogWindow (LAYER_RET its return); FLAME_CALLS: the pre-altar
#   Flame speech window's two calls; TOPIC_MENU: doVerticalTopicListDialogMenu, called by DialogWindow at
#   TOPIC_MENU_CALL; TOPIC_CLICK: a topic's click, kind 0 -> SayLine(W, entry copy), called at TOPIC_CLICK_CALLS;
#   SAY_CALLS: SayLine's callers -> their functions (the last: DialogUpdate's Flame greeting); EVENT_ALLOC: appends the
#   line's voice event (kind VOICE_EVENT) to the local UI queue at app + QUEUE, not a server-close barrier; HUD_REQUEST:
#   (app, HudScreenType) queues a HUD screen change; CLOSE_SOUND: the leave's third call; LAYER_ESI_ZERO: xor esi, esi,
#   the farewell's line id 0 at the leave; SAY_EVENT_CALL, LEAVE_EVENT_CALL, LEAVE_HUD_CALL: those calls' sites;
#   OUTRO_READS: the only reads of the shown line's end action (W+0x2ae), OUTRO_FROM an instruction boundary before each
#   (the box-dismissal block); SAVED: DialogWindow's copy of W+0x3ce0 (the box hidden at entry) into SAVED_REG, tested at
#   MENU_TEST (jne MENU_SKIP: the menu) and at AFTER_TEST (jne AFTER_SKIP, AFTER_LEN bytes on: over the dismissal block).
BUILDS = {
    SHA: dict(  # client 26430625
        DIALOG_WINDOW=0xB8F690, LAYER_CALL=0xC49A4E, LAYER_RET=0xC49A53, FLAME_CALLS=(0xBC40B3, 0xC6A018),
        TOPIC_MENU=0xB8FFC0, TOPIC_MENU_CALL=0xB8FD1B, TOPIC_CLICK=0xD91D10, TOPIC_CLICK_CALLS=(0xB9096D, 0xB90DA0),
        SAY_LINE=0xD80AB0, SAY_CALLS={0xB90D1D: 0xB8FFC0, 0xD91D7E: 0xD91D10, 0xD95E78: 0xD95CA0},
        EVENT_ALLOC=0xB0F2C0, EVENT_ALLOC_END=0xB0F36C, HUD_REQUEST=0xD74850, HUD_REQUEST_END=0xD7499A,
        CLOSE_SOUND=0xA4F310, QUEUE=0x33CE0, VOICE_EVENT=0x55, LAYER_ESI_ZERO=0xC49452,
        SAY_EVENT_CALL=0xD80B8A, LEAVE_EVENT_CALL=0xC49A65, LEAVE_HUD_CALL=0xC49A7E,
        OUTRO_READS=(0xB3994E, 0xB8FE85), OUTRO_FROM={0xB3994E: 0xB39920, 0xB8FE85: 0xB8FE53},
        SAVED=0xB8F75C, SAVED_REG="r12", MENU_TEST=0xB8F7EF, MENU_SKIP=0xB8FCB9, AFTER_TEST=0xB8FE2B, AFTER_LEN=0x11,
        AFTER_SKIP=0xB8FEEA),
    # client 27410447 (2026-12-19, client-qual-27410447): every address derived from the code, not carried; the derivation
    # reproduced all of 26430625's row. The UI app's queue moved (+0x640) and the voice event's kind is 0x59 (four kinds
    # added before it); the append and the HUD request are otherwise the same code. SAVED_REG is r15 now.
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": dict(
        DIALOG_WINDOW=0xB9A150, LAYER_CALL=0xC57BB8, LAYER_RET=0xC57BBD, FLAME_CALLS=(0xBCF8B0, 0xC7AB88),
        TOPIC_MENU=0xB9AAF0, TOPIC_MENU_CALL=0xB9A7E5, TOPIC_CLICK=0xDABD60, TOPIC_CLICK_CALLS=(0xB9B49D, 0xB9B8D0),
        SAY_LINE=0xD9A8B0, SAY_CALLS={0xB9B84D: 0xB9AAF0, 0xDABDCE: 0xDABD60, 0xDAFBE9: 0xDAFA10},
        EVENT_ALLOC=0xB15E10, EVENT_ALLOC_END=0xB15EBC, HUD_REQUEST=0xD8E570, HUD_REQUEST_END=0xD8E6BA,
        CLOSE_SOUND=0xA561D0, QUEUE=0x34320, VOICE_EVENT=0x59, LAYER_ESI_ZERO=0xC575C2,
        SAY_EVENT_CALL=0xD9A98A, LEAVE_EVENT_CALL=0xC57BCF, LEAVE_HUD_CALL=0xC57BE8,
        OUTRO_READS=(0xB40AFE, 0xB9A9CE), OUTRO_FROM={0xB40AFE: 0xB40AD0, 0xB9A9CE: 0xB9A99C},
        SAVED=0xB9A21C, SAVED_REG="r15", MENU_TEST=0xB9A2AF, MENU_SKIP=0xB9A780, AFTER_TEST=0xB9A974, AFTER_LEN=0x11,
        AFTER_SKIP=0xB9AA22),
}


def fragment():
    return json.loads(FRAGMENT.read_text())


def disasm(image, lo, hi):
    import capstone
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    return list(md.disasm(bytes(image.img[lo:hi]), lo))


class CloseDefinitions(unittest.TestCase):
    """What needs no exe: the fragment and kiln.npcspeech agree."""

    def test_the_feature_names_the_window_its_layer_call_and_the_captures(self):
        doc = fragment()
        f = doc["features"][FEATURE]
        for name in (WINDOW, "@npcdialog/DialogWindow.fields", LAYER, SAY, "@npcdialog/SayLine.fields", "ui/UiApp",
                     "npcspeech/NpcBubble", "npcspeech/BubbleDraw"):
            self.assertIn(name, f["symbols"])
        for name in ("npcdialog/win.entry", "npcdialog/win.say_end", "npcdialog/win.line", "npcdialog/entry.end_action",
                     "ui/play.target"):
            self.assertIn(name, f["constants"])
        (layer,) = doc["symbols"][LAYER]["find"]
        self.assertEqual(8, layer["offset"])  # the call's return address: 3 bytes of mov rcx, r13 + 5 of the call
        self.assertTrue(layer["pattern"].startswith("49 8B CD E8 ?? ?? ?? ?? 84 C0 75"))
        self.assertIn(FEATURE, merged(ROOT / "sigdb/symbols/client.json")["features"])
        self.assertNotIn(FEATURE, merged(ROOT / "sigdb/symbols/server.json").get("features", {}))

    def test_quest_close_descriptions_do_not_promise_a_server_effect_barrier(self):
        # Quest do is driven by the game's ServerSelectDialogOptionEvent, not the deferred Kiln talk-page pick.
        for schema, definition in (("kiln-quests", "option"), ("kiln-blocks", "dialogueOption")):
            with self.subTest(schema=schema):
                doc = json.loads((ROOT / f"schema/{schema}.schema.json").read_text())
                text = doc["$defs"][definition]["properties"]["close"]["description"]
                self.assertIn("not delayed until the close or farewell", text)
                self.assertIn("must not rely on the talk screen being open or closed", text)

    def test_the_service_gates_on_the_measured_build_and_the_ui_tick(self):
        source = SERVICE.read_text()
        # the measured builds are build record data (since 0.2.0-dev.32.15): no exe hash in the service
        self.assertIn(f'kCloseQualified = "qualified/{FEATURE}"', source)
        self.assertNotRegex(source, r'"[0-9a-f]{64}"')
        self.assertIn(f'kCloseRow = "{FEATURE}"', source)
        self.assertIn("subscribe_ui_tick", source)
        # the hooks go in from the UI tick only
        install = re.search(r"void install_close\(\)", source)
        self.assertIsNotNone(install)
        callers = [m.start() for m in re.finditer(r"\binstall_close\(\);", source)]
        tick = source.index("void KILN_CALL on_ui_tick(")
        self.assertEqual(1, len(callers))
        self.assertTrue(tick < callers[0] < source.index("}", tick + 60) + 200)


    def test_the_measured_build_s_record_qualifies_the_close(self):
        # client 26430625's record qualifies npcspeech.close; every record that does says on what (level, evidence)
        qualified = {}
        for f in sorted((ROOT / "sigdb/builds/client").glob("*.json")):
            entry = (json.loads(f.read_text()).get("qualified") or {}).get(FEATURE)
            if entry is not None:
                qualified[f.stem] = entry
        self.assertIn(SHA, qualified)
        for sha, entry in qualified.items():
            self.assertIn(entry.get("level"), ("static", "lab", "seen"), sha)
            self.assertTrue(entry.get("evidence"), sha)
            # only a measured build: its row is here, so CloseOnTheClient can be run on its exe
            self.assertIn(sha, BUILDS, f"{sha[:12]} qualifies {FEATURE} but has no BUILDS row")
        for f in (ROOT / "sigdb/builds/server").glob("*.json"):
            self.assertNotIn(FEATURE, json.loads(f.read_text()).get("qualified") or {}, f.name)


class CloseOnTheClient(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(CLIENT_ENV)
        if not exe:
            raise unittest.SkipTest(f"set {CLIENT_ENV} to a read-only copy of a measured enshrouded.exe (BUILDS)")
        cls.exe = Path(exe)
        cls.sha = hashlib.sha256(cls.exe.read_bytes()).hexdigest()
        if cls.sha not in BUILDS:
            raise AssertionError(f"{CLIENT_ENV}: {cls.sha[:12]} is no measured build (BUILDS)")
        cls.b = SimpleNamespace(**BUILDS[cls.sha])
        cls.image = Image(cls.exe)
        cls.resolver = Resolver(cls.image, merged(ROOT / "sigdb/symbols/client.json"))
        cls.syms, cls.consts, cls.features = cls.resolver.run()

    def rel32(self, at):
        img = self.image.img
        self.assertIn(img[at], (0xE8, 0xE9), hex(at))
        return at + 5 + struct.unpack_from("<i", img, at + 1)[0]

    def calls_to(self, target):
        text, va = self.image.text, self.image.text_va
        return sorted(m.start() + va for m in re.finditer(rb"\xe8", text)
                      if m.start() + 5 <= len(text) and m.start() + va + 5 + struct.unpack_from("<i", text, m.start() + 1)[0] == target)

    def test_exact_build(self):
        self.assertIn(self.sha, BUILDS)

    def test_the_feature_resolves_at_the_reviewed_places(self):
        b = self.b
        self.assertTrue(self.features.get(FEATURE))
        self.assertEqual(b.DIALOG_WINDOW, self.syms[WINDOW]["rva"])
        self.assertEqual(b.LAYER_RET, self.syms[LAYER]["rva"])
        self.assertEqual(b.SAY_LINE, self.syms[SAY]["rva"])
        entry, say_end = self.consts["npcdialog/win.entry"]["value"], self.consts["npcdialog/win.say_end"]["value"]
        self.assertEqual((0x1C, 0x2AE), (entry, say_end))
        self.assertEqual(say_end, entry + self.consts["npcdialog/entry.end_action"]["value"])
        lo, hi = self.resolver.text_lo, self.resolver.text_hi
        for name in (WINDOW, LAYER):
            (strategy,) = fragment()["symbols"][name]["find"]
            self.assertEqual(1, len(self.resolver.scan(parse(strategy["pattern"])[0], lo, hi, limit=3)), name)

    def test_the_window_has_the_npc_layer_and_the_two_flame_calls(self):
        b = self.b
        self.assertEqual(sorted((b.LAYER_CALL,) + b.FLAME_CALLS), self.calls_to(b.DIALOG_WINDOW))
        self.assertEqual(b.LAYER_RET, b.LAYER_CALL + 5)
        # only the NPC layer's call is the one kiln.npcspeech acts for: the Flame calls return elsewhere
        self.assertNotIn(b.LAYER_RET, [c + 5 for c in b.FLAME_CALLS])

    def test_a_zero_from_the_npc_layers_call_runs_the_games_leave(self):
        b = self.b
        ins = disasm(self.image, b.LAYER_RET, b.LAYER_RET + 0x52)
        ops = [f"{i.mnemonic} {i.op_str}" for i in ins]
        self.assertEqual("test al, al", ops[0])
        self.assertTrue(ops[1].startswith("jne "))
        after = int(ins[1].op_str, 16)
        leave = [i for i in ins if i.address < after]
        calls = [int(i.op_str, 16) for i in leave if i.mnemonic == "call"]
        self.assertEqual(b.EVENT_ALLOC, calls[0])  # the voice event {play.target, line}: the farewell the server hears
        self.assertIn("mov dword ptr [rax + 4], ebx", ops)
        self.assertIn("mov dword ptr [rax + 8], esi", ops)
        self.assertIn("mov ebx, dword ptr [r15 + 0x2c50]", ops)  # play.target
        self.assertEqual([b.EVENT_ALLOC, b.HUD_REQUEST, b.CLOSE_SOUND], calls)  # farewell, normal screen, close sound
        hud = [i for i in leave if i.mnemonic == "mov" and i.op_str == "dl, 1"]
        self.assertEqual(1, len(hud))  # HudScreenType 1, InGame: the normal screen
        # esi is 0 there: cleared at LAYER_ESI_ZERO and not written again on the way to the call (rsi is callee-saved)
        self.assertEqual("xor esi, esi", " ".join(f"{i.mnemonic} {i.op_str}" for i in disasm(self.image, b.LAYER_ESI_ZERO, b.LAYER_ESI_ZERO + 2)))
        path = disasm(self.image, b.LAYER_ESI_ZERO + 2, b.LAYER_CALL)
        self.assertEqual(b.LAYER_CALL, path[-1].address + path[-1].size)
        self.assertFalse([i for i in path if re.match(r"(e?si|rsi|sil)(,|$)", i.op_str) and i.mnemonic not in ("cmp", "test", "push")])

    def test_a_topics_click_runs_inside_the_windows_draw(self):
        b = self.b
        self.assertEqual(b.TOPIC_MENU, self.rel32(b.TOPIC_MENU_CALL))
        self.assertEqual([b.TOPIC_MENU_CALL], self.calls_to(b.TOPIC_MENU))
        self.assertTrue(b.DIALOG_WINDOW < b.TOPIC_MENU_CALL < b.LAYER_CALL)
        self.assertEqual(list(b.TOPIC_CLICK_CALLS), self.calls_to(b.TOPIC_CLICK))
        self.assertTrue(all(b.TOPIC_MENU < c < b.TOPIC_MENU + 0x1000 for c in b.TOPIC_CLICK_CALLS))
        self.assertEqual(sorted(b.SAY_CALLS), self.calls_to(b.SAY_LINE))
        self.assertEqual({b.TOPIC_MENU, b.TOPIC_CLICK, self.syms[UPDATE]["rva"]}, set(b.SAY_CALLS.values()))
        # SayLine copies the entry into W + win.entry and queues the line's voice event (the pick), never sends it
        say = disasm(self.image, b.SAY_LINE, b.SAY_LINE + 0x12A)
        ops = [f"{i.mnemonic} {i.op_str}" for i in say]
        self.assertIn("add rcx, 0x1c", ops)
        self.assertIn(b.EVENT_ALLOC, [int(i.op_str, 16) for i in say if i.mnemonic == "call"])

    def test_the_game_queues_pick_then_farewell_then_screen_request_not_a_server_barrier(self):
        # SayLine's event append occurs inside the draw; only after the draw returns does the NPC layer append the
        # farewell and request the normal screen. Neither game's event is Kiln's deferred talk-page PickedMsg.
        b = self.b
        self.assertEqual(b.EVENT_ALLOC, self.rel32(b.SAY_EVENT_CALL))
        self.assertEqual(b.EVENT_ALLOC, self.rel32(b.LEAVE_EVENT_CALL))
        self.assertEqual(b.HUD_REQUEST, self.rel32(b.LEAVE_HUD_CALL))
        alloc = [f"{i.mnemonic} {i.op_str}" for i in disasm(self.image, b.EVENT_ALLOC, b.EVENT_ALLOC_END)]
        self.assertIn(f"mov rbx, qword ptr [rax + {b.QUEUE:#x}]", alloc)
        self.assertIn(f"mov byte ptr [rdi], {b.VOICE_EVENT:#x}", alloc)
        self.assertIn("inc qword ptr [rbx + 0x10]", alloc)
        request = [f"{i.mnemonic} {i.op_str}" for i in disasm(self.image, b.HUD_REQUEST, b.HUD_REQUEST_END)]
        self.assertIn(f"mov rbx, qword ptr [rax + {b.QUEUE:#x}]", request)
        self.assertIn("mov word ptr [rdi], 1", request)
        self.assertIn("inc qword ptr [rbx + 0x10]", request)

    def test_a_picks_new_box_cannot_read_playoutro_in_the_same_draw(self):
        # The menu is drawn only when the box was hidden at entry; that saved flag also skips the dismissal block
        # after the click returns. Clearing PlayOutro on leaving the draw therefore precedes either game's read.
        b, r = self.b, self.b.SAVED_REG
        saved = disasm(self.image, b.SAVED, b.SAVED + 8)
        self.assertEqual([f"movzx {r}d, byte ptr [rsi + 0x3ce0]"], [f"{i.mnemonic} {i.op_str}" for i in saved])
        menu = disasm(self.image, b.MENU_TEST, b.MENU_TEST + 9)
        self.assertEqual([f"test {r}b, {r}b", f"jne {b.MENU_SKIP:#x}"], [f"{i.mnemonic} {i.op_str}" for i in menu])
        self.assertTrue(b.MENU_SKIP <= b.TOPIC_MENU_CALL < b.AFTER_TEST)  # the menu path holds the topic menu's call
        after = disasm(self.image, b.AFTER_TEST, b.AFTER_TEST + b.AFTER_LEN)
        self.assertEqual(f"test {r}b, {r}b", f"{after[0].mnemonic} {after[0].op_str}")
        self.assertEqual(f"jne {b.AFTER_SKIP:#x}", f"{after[-1].mnemonic} {after[-1].op_str}")
        # what lies between keeps the flags (a mov), so the jne tests the saved flag
        self.assertTrue(all(i.mnemonic == "mov" for i in after[1:-1]), [f"{i.mnemonic} {i.op_str}" for i in after])
        self.assertGreater(b.AFTER_SKIP, b.OUTRO_READS[1])

    def test_the_end_action_is_read_only_when_the_box_is_dismissed(self):
        b = self.b
        text, va = self.image.text, self.image.text_va
        reads = set()
        for m in re.finditer(re.escape(struct.pack("<I", 0x2AE)), text):
            at = m.start() + va
            for back in (4, 3, 2):  # the earliest decode that ends at the displacement (+ an imm8) wins
                ins = disasm(self.image, at - back, at + 5)
                if ins and ins[0].address + ins[0].size in (at + 4, at + 5) and ins[0].mnemonic == "cmp" and \
                        ins[0].op_str.startswith("byte ptr [") and "+ 0x2ae]" in ins[0].op_str:
                    reads.add(ins[0].address)
                    break
        self.assertEqual(list(b.OUTRO_READS), sorted(reads))
        for at in b.OUTRO_READS:
            (cmp,) = disasm(self.image, at, at + 8)[:1]
            m = re.fullmatch(r"byte ptr \[(r[cs][xi]) \+ 0x2ae\], (1|r14b)", cmp.op_str)
            self.assertIsNotNone(m, cmp.op_str)
            before = [f"{i.mnemonic} {i.op_str}" for i in disasm(self.image, b.OUTRO_FROM[at], at)]
            # the box is hidden right before (W+0x3ce0 = the compared value, 1): the player dismissed the reply
            self.assertIn(f"mov byte ptr [{m[1]} + 0x3ce0], {m[2]}", before, hex(at))
            after = [f"{i.mnemonic} {i.op_str}" for i in disasm(self.image, at, at + 0x20)]
            self.assertIn("mov byte ptr [rcx + 0xc], 5", after)  # the UI state request, nothing that closes
        self.assertTrue(b.DIALOG_WINDOW < b.OUTRO_READS[1] < b.LAYER_CALL)

if __name__ == "__main__":
    unittest.main()
