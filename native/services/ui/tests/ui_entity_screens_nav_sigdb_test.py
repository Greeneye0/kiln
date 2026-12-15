#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify an entity screen's navigation override (ui.entity_screens.nav, kiln#181) on read-only PE copies.

    python3 -I native/services/ui/tests/ui_entity_screens_nav_sigdb_test.py --client <client.exe> --server <server.exe>

Requires Capstone. No game code is run and no file is mutated. Checked here on clients 26430625, 27054636, 27063612 and
27093864 (docs/re/game-ui.md "Entity screen navigation"):
  - the bar's provider u64* Tabs(u8 hud, List* out) has one caller, the screen header, which hands it the HUD screen and
    its list (count 0, the grow callback set), draws no bar for a null result, and gives the result to its navigation
    scope as the selection (params + 0x10) after reading it;
  - the provider keeps `out` (r13) and pushes the NPC case's and the station case's entries into it with the list's push,
    whose callers are only these two; the push copies one 64-byte entry (1 << shift) at the list's count and counts it,
    and returns the entry (0: not pushed);
  - the header's list has inline room for 10 entries and no allocator (list + 0x20 left 0): a push past that room is
    the game's fatal error, never a grow, so KILN_UI_ENTITY_NAV_MAX must fit the room (Kiln also pushes only within
    the list's captured capacity);
  - the header draws each entry of the list (64 bytes, up to the count) with the tab button, which reads exactly the
    fields Kiln writes: the hidden byte (+0), the selected byte, the label's string view and hash, the three markers;
  - every name resolves once at its measured address, the feature's qualification holds each build's values, no server
    exe has the code, the adapter names exactly its two anchors and compiles in no value, and a changed probe turns off
    ui.entity_screens.nav only (no other feature names its symbols or constants).
"""
import argparse
import copy
import hashlib
from pathlib import Path
import re
import struct
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = "ui.entity_screens.nav"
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
NAMES = ("ui/EntityNavTabs", "ui/EntityNavNpcTabs", "ui/EntityNavStationTabs", "ui/EntityNavNpcLoop",
         "ui/EntityNavStationLoop", "ui/EntityNavPush", "ui/EntityNavHeader", "ui/EntityNavHeaderLoop",
         "ui/EntityNavButton", "ui/EntityNavButtonSelected", "ui/EntityNavButtonText", "ui/EntityNavButtonBadge",
         "ui/EntityNavButtonMarks")
UNSCOPED = ("ui/EntityNavTabs", "ui/EntityNavPush", "ui/EntityNavHeader", "ui/EntityNavButton")
VALUES = {"ui/entity_nav.npc": 27, "ui/entity_nav.station": 25, "ui/entity_nav.count": 8, "ui/entity_nav.shift": 6,
          "ui/entity_nav.selected": 0x30, "ui/entity_nav.text": 0x18, "ui/entity_nav.text_hash": 0x28,
          "ui/entity_nav.mark_a": 0x38, "ui/entity_nav.mark_b": 0x39, "ui/entity_nav.mark_c": 0x3A,
          "ui/entity_nav.capacity": 0x10}


def build(tabs, npc, station, npc_loop, station_loop, push, header, header_loop, button, npc_entries):
    return dict(npc_entries=npc_entries, names={
        "ui/EntityNavTabs": tabs, "ui/EntityNavNpcTabs": npc, "ui/EntityNavStationTabs": station,
        "ui/EntityNavNpcLoop": npc_loop, "ui/EntityNavStationLoop": station_loop, "ui/EntityNavPush": push,
        "ui/EntityNavHeader": header, "ui/EntityNavHeaderLoop": header_loop, "ui/EntityNavButton": button,
        "ui/EntityNavButtonSelected": button + 0x16E, "ui/EntityNavButtonText": button + 0x372,
        "ui/EntityNavButtonBadge": button + 0x4C6, "ui/EntityNavButtonMarks": button + 0x5B0})


# Per measured client: the provider, its two cases and pushes, the push, the header's call and loop, the tab button; the
# NPC case's entry count (the provider's loop bound).
BUILDS = {
    SHA: build(0xD24F50, 0xD258A0, 0xD256AE, 0xD25A2F, 0xD25877, 0xD6C0C0, 0xBEA7FB, 0xBEAC50, 0xCE3270, 4),
    SHA2: build(0xD3D270, 0xD3DBDA, 0xD3D9CE, 0xD3DD7B, 0xD3DB97, 0xD85160, 0xBF500B, 0xBF5460, 0xCFBFE0, 5),
    SHA3: build(0xD3D120, 0xD3DA8A, 0xD3D87E, 0xD3DC2B, 0xD3DA47, 0xD85050, 0xBF4FAB, 0xBF5400, 0xCFBE70, 5),
    SHA4: build(0xD3D770, 0xD3E0DA, 0xD3DECE, 0xD3E27B, 0xD3E097, 0xD856E0, 0xBF551B, 0xBF5970, 0xCFC4C0, 5),
    SHA5: build(0xD3D9F0, 0xD3E35A, 0xD3E14E, 0xD3E4FB, 0xD3E317, 0xD85960, 0xBF579B, 0xBF5BF0, 0xCFC740, 5),
    SHA6: build(0xD3DAC0, 0xD3E42A, 0xD3E21E, 0xD3E5CB, 0xD3E3E7, 0xD85A30, 0xBF586B, 0xBF5CC0, 0xCFC810, 5),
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
    class EntityScreensNavSigdbTest(unittest.TestCase):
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
                              if n in VALUES or n in base["constants"]},
                "features": {n: d for n, d in cls.tree.doc["features"].items() if n in (FEATURE, BASE)},
            }
            cls.symbols, cls.constants, cls.features = Resolver(cls.image, cls.doc).run()
            cls.decoder = Cs(CS_ARCH_X86, CS_MODE_64)
            cls.decoder.detail = True
            n = cls.L["names"]
            cls.tabs = cls.decode_range(n["ui/EntityNavTabs"], n["ui/EntityNavTabs"] + 0xC1C)
            # the header function starts 0x33b before its provider call on every measured client
            cls.header = cls.decode_range(n["ui/EntityNavHeader"] - 0x33B, n["ui/EntityNavHeader"] + 0x2A0)
            cls.loop = cls.decode_range(n["ui/EntityNavHeaderLoop"], n["ui/EntityNavHeaderLoop"] + 0xB0)
            cls.push = cls.decode_range(n["ui/EntityNavPush"], n["ui/EntityNavPush"] + 0x95)
            cls.button = cls.decode_range(n["ui/EntityNavButton"], n["ui/EntityNavButton"] + 0x700)

        @classmethod
        def decode_range(cls, lo, hi):
            return {i.address: i for i in cls.decoder.disasm(cls.image.img[lo:hi], lo)}

        def text(self, code, lo=0, hi=1 << 62):
            return [f"{code[a].mnemonic} {code[a].op_str}" for a in sorted(code) if lo <= a < hi]

        def at(self, code, address, mnemonic, operands):
            self.assertIn(address, code, f"{address:#x} is not an instruction boundary")
            i = code[address]
            self.assertEqual((i.mnemonic, i.op_str), (mnemonic, operands), f"{address:#x}")

        def calls_to(self, target):
            """Every direct call (and tail jump) of `target` in .text (rel32)."""
            im, out = self.image, []
            for m in re.finditer(rb"[\xe8\xe9]", im.text):
                at = im.text_va + m.start()
                if at + 5 + struct.unpack_from("<i", im.text, m.start() + 1)[0] == target:
                    out.append(at)
            return out

        # ---- resolution ----

        def test_pinned_images(self):
            self.assertIn(self.sha, BUILDS, "the client exe is client 26430625, 27054636, 27063612, 27093864, 27234833 or 27410447")
            with server.open("rb") as stream:
                self.assertIn(hashlib.file_digest(stream, "sha256").hexdigest(), SERVERS)
            self.assertFalse(self.tree.problems, self.tree.problems)

        def test_resolution_is_unique_and_scoped(self):
            feature = self.doc["features"][FEATURE]
            self.assertEqual(set(feature["symbols"]), set(NAMES))
            self.assertEqual(set(feature["constants"]), set(VALUES))
            for name, want in self.L["names"].items():
                with self.subTest(symbol=name):
                    result = self.symbols.get(name, {})
                    self.assertTrue(result.get("ok"), f"{name}: {result or 'definition missing'}")
                    self.assertEqual(result["rva"], want)
                    finds = self.doc["symbols"][name]["find"]
                    self.assertEqual(len(finds), 1, "one strategy per name: all measured builds share each shape")
                    spec = finds[0]
                    lo, hi = self.image.text_va, self.image.text_va + len(self.image.text)
                    if "scope" in spec:
                        self.assertNotIn(name, UNSCOPED)
                        lo = self.symbols[spec["scope"]["symbol"]]["rva"]
                        hi = min(hi, lo + spec["scope"]["size"])
                    else:
                        self.assertIn(name, UNSCOPED)
                    self.assertEqual(Resolver(self.image, {}).scan(parse(spec["pattern"])[0], lo, hi, 3), [want])
            for name, want in VALUES.items():
                with self.subTest(constant=name):
                    self.assertTrue(self.constants[name].get("ok"), self.constants[name])
                    self.assertEqual(self.constants[name]["value"], want)
                    own = " ".join(self.doc["symbols"][n]["find"][0]["pattern"] for n in NAMES)
                    self.assertGreaterEqual(own.count("{" + name + ":"), self.doc["constants"][name]["min_votes"])
            self.assertTrue(self.features.get(FEATURE), f"{FEATURE} is missing or unavailable")
            self.assertTrue(self.features.get(BASE), f"{BASE} is missing or unavailable")
            print("RESOLVED client: " + ", ".join(f"{n}={a:#x}" for n, a in self.L["names"].items()), flush=True)

        def test_no_server_has_the_bar(self):
            image = Image(server)
            symbols, _, features = Resolver(image, {k: v for k, v in self.doc.items()}).run()
            self.assertFalse(features.get(FEATURE), "a dedicated server has no game UI")
            for name in UNSCOPED:
                self.assertFalse(symbols[name].get("ok"), name)

        def test_measured_build_qualification(self):
            gate = self.doc["features"][FEATURE]["qualification"]
            self.assertEqual((gate.get("side"), gate.get("level")), ("client", "static"))
            self.assertEqual([b["exe_sha256"] for b in gate["builds"]], [SHA, SHA2, SHA3, SHA4, SHA5, SHA6])
            for b in gate["builds"]:
                with self.subTest(build=b["steam_build"]):
                    self.assertEqual(b["constants"], VALUES)
            self.assertTrue(qualified(self.image, self.doc, self.sha))
            self.assertFalse(qualified(self.image, self.doc, "0" * 64))
            for server_sha in SERVERS:
                self.assertFalse(qualified(self.image, self.doc, server_sha))

        # ---- the game's bar ----

        def test_the_header_is_the_providers_only_caller(self):
            n = self.L["names"]
            tabs, site = n["ui/EntityNavTabs"], n["ui/EntityNavHeader"]
            call = site + 0x29
            self.assertEqual(self.calls_to(tabs), [call], "one call of the provider in the whole image")
            code = self.header
            self.at(code, site, "lea", "rdx, [rbp + 0x1c0]")             # the list
            self.assertEqual((code[site + 0x7].mnemonic, code[site + 0x7].op_str[:9]), ("lea", "rax, [rip"))  # grow
            self.at(code, site + 0x10, "movzx", "ecx, r14b")              # the HUD screen
            self.at(code, site + 0x14, "mov", "qword ptr [rbp + 0x1d8], rax")  # the grow callback (list + 0x18)
            self.at(code, site + 0x22, "mov", "qword ptr [rbp + 0x1c8], rdi")  # count 0 (list + 8)
            self.at(code, call, "call", hex(tabs))
            self.at(code, call + 5, "mov", "rbx, rax")
            self.at(code, call + 8, "test", "rax, rax")
            self.assertEqual(code[call + 11].mnemonic, "jne", "a null result skips the bar")
            # the list's room: inline storage for 10 entries (data = rbp + 0x1e8, capacity at list + capacity) before
            # the call, and no allocator (list + 0x20 = rdi = 0): the list never grows, a push past its room is the
            # game's fatal error. Kiln's bound fits the room.
            before = self.text(code, site - 0x60, site)
            room_at = 0x1C0 + VALUES["ui/entity_nav.capacity"]
            self.assertIn(f"mov qword ptr [rbp + {room_at:#x}], 0xa", before)
            self.assertIn("lea rax, [rbp + 0x1e8]", before)
            self.assertIn("mov qword ptr [rbp + 0x1c0], rax", before)
            self.at(code, site + 0x0E, "xor", "edi, edi")
            self.at(code, site + 0x1B, "mov", "qword ptr [rbp + 0x1e0], rdi")  # the allocator: none
            header = (ROOT / "native/core/abi/services/kiln_ui_entity_screens.h").read_text(encoding="utf-8")
            bound = int(re.search(r"#define KILN_UI_ENTITY_NAV_MAX (\d+)u", header).group(1))
            self.assertLessEqual(bound, 10, "every entry Kiln allows fits the header's list (it cannot grow)")
            self.assertEqual(0x1E8 - 0x1C0, 0x28, "the inline room follows the list's five fields")
            # the result is the navigation scope's selection: read (is the first tab selected), stored at params + 0x10
            # (rbp + 0x120; params at rbp + 0x110), then the params go to the scope's begin
            after = self.text(code, call, call + 0x260)
            self.assertIn("cmp qword ptr [rbx], rdi", after)
            k = after.index("mov qword ptr [rbp + 0x120], rbx")
            self.assertIn("lea rcx, [rbp + 0x110]", after[k:])
            self.assertEqual(0x1C8 - 0x1C0, VALUES["ui/entity_nav.count"])

        def test_the_provider_pushes_both_cases_into_the_callers_list(self):
            n = self.L["names"]
            tabs, push = n["ui/EntityNavTabs"], n["ui/EntityNavPush"]
            code = self.tabs
            self.at(code, tabs + 0x28, "mov", "r13, rdx")      # out, kept
            self.at(code, tabs + 0x2F, "movzx", "edi, cl")     # the HUD screen
            for loop, counter, bound in (("ui/EntityNavNpcLoop", "rbx", self.L["npc_entries"]),
                                         ("ui/EntityNavStationLoop", "rdi", 3)):
                at = n[loop]
                self.at(code, at, "lea", "rdx, [rsp + 0x40]")
                self.at(code, at + 5, "mov", "rcx, r13")
                self.at(code, at + 8, "call", hex(push))
                self.at(code, at + 13, "inc", counter)
                tail = self.text(code, at + 13, at + 0x30)
                self.assertIn(f"cmp {counter}, {bound}", tail)
            self.assertEqual(sorted(self.calls_to(push)), sorted([n["ui/EntityNavNpcLoop"] + 8,
                                                                  n["ui/EntityNavStationLoop"] + 8]))
            self.at(code, n["ui/EntityNavNpcTabs"], "cmp", f"dil, {VALUES['ui/entity_nav.npc']:#x}")
            self.at(code, n["ui/EntityNavStationTabs"], "cmp", f"dil, {VALUES['ui/entity_nav.station']:#x}")

        def test_push_copies_one_entry_and_returns_it(self):
            p = self.L["names"]["ui/EntityNavPush"]
            code = self.push
            text = self.text(code)
            count = VALUES["ui/entity_nav.count"]
            self.assertIn(f"mov rdx, qword ptr [rcx + {count}]", text)
            self.assertIn(f"lea r8, [rcx + {VALUES['ui/entity_nav.capacity']:#x}]", text)  # capacity
            self.assertIn(f"cmp rdx, qword ptr [r8]", text)  # count + 1 against it: past it, the grow callback
            self.assertIn("mov rax, qword ptr [rcx + 0x18]", text)  # the grow callback
            self.assertIn(f"shl rcx, {VALUES['ui/entity_nav.shift']}", text)
            for k in range(4):
                self.assertIn(f"movups xmmword ptr [rcx + rax{f' + {k * 16:#x}' if k else ''}], "
                              f"xmm{k % 2}", text)
            self.assertEqual(1 << VALUES["ui/entity_nav.shift"], 4 * 16, "the push copies the whole entry")
            self.assertIn(f"inc qword ptr [rbx + {count}]", text)
            self.assertIn("xor eax, eax", text)  # not pushed: 0
            self.assertIn("add rax, -0x40", text)  # pushed: the entry
            self.assertEqual(code[p].op_str, "qword ptr [rsp + 0x10], rbx")

        def test_the_header_draws_each_entry_with_the_button(self):
            n = self.L["names"]
            at, button = n["ui/EntityNavHeaderLoop"], n["ui/EntityNavButton"]
            code = self.loop
            self.at(code, at, "mov", "rcx, qword ptr [rbp + 0x1c0]")
            text = self.text(code)
            self.assertIn(f"call {button:#x}", text)
            self.assertIn(f"add rbx, {1 << VALUES['ui/entity_nav.shift']:#x}", text)
            self.assertIn("cmp rsi, qword ptr [rbp + 0x1c8]", text)
            self.assertIn(at + 0x49, self.calls_to(button))  # the game's other tab bars use the same button

        def test_the_button_reads_the_fields_kiln_writes(self):
            b = self.L["names"]["ui/EntityNavButton"]
            code = self.button
            self.at(code, b + 0x13, "cmp", "byte ptr [rcx], 0")  # hidden: +0
            text = self.text(code)
            v = VALUES
            self.assertIn(f"movzx r8d, byte ptr [rbx + {v['ui/entity_nav.selected']:#x}]", text)
            self.assertIn(f"movups xmm0, xmmword ptr [rbx + {v['ui/entity_nav.text']:#x}]", text)
            self.assertIn(f"cmp qword ptr [rbx + {v['ui/entity_nav.text'] + 8:#x}], r15", text)  # the length
            self.assertIn(f"movsd xmm1, qword ptr [rbx + {v['ui/entity_nav.text_hash']:#x}]", text)
            self.assertEqual(v["ui/entity_nav.text_hash"], v["ui/entity_nav.text"] + 16)
            for mark in ("mark_a", "mark_b", "mark_c"):
                self.assertIn(f"cmp byte ptr [rbx + {v['ui/entity_nav.' + mark]:#x}], r15b", text)
            # every field Kiln writes is inside the entry the push copies
            size = 1 << v["ui/entity_nav.shift"]
            for name in ("selected", "mark_a", "mark_b", "mark_c"):
                self.assertLess(v["ui/entity_nav." + name], size)
            self.assertLessEqual(v["ui/entity_nav.text"] + 24, size)

        # ---- the adapter ----

        def test_adapter_names(self):
            source = (ROOT / "native/core/src/services/ui_native_entity_nav.cpp").read_text(encoding="utf-8")
            self.assertEqual(re.findall(r'"([0-9a-f]{64})"', source), [])
            self.assertIn('constexpr const char* kNavRow = "ui.entity_screens.nav";', source)
            self.assertIn('"ui.entity_screens/NavTabs"', source)
            fields = re.search(r"kNavFields\[\] = \{([^}]*)\}", source).group(1)
            self.assertEqual(re.findall(r'"([^"]+)"', fields), list(VALUES))
            self.assertIn('sig_symbol("ui/EntityNavTabs", &l.tabs)', source)
            self.assertIn('sig_symbol("ui/EntityNavPush", &l.push)', source)
            named = set(re.findall(r'"(ui/EntityNav[A-Za-z]+)"', source))
            self.assertEqual(named, {"ui/EntityNavTabs", "ui/EntityNavPush"})
            self.assertEqual(re.findall(r'\{"(ui/entity_nav\.[a-z_]+)", (0x[0-9a-f]+|\d+)\}', source), [])

        def test_a_changed_probe_turns_off_the_override_only(self):
            # no other feature of the client tree names (or scopes, or captures) the override's names and values
            for fname, f in self.tree.doc["features"].items():
                if fname == FEATURE:
                    continue
                self.assertFalse(set(f.get("symbols", [])) & set(NAMES), fname)
                self.assertFalse(set(f.get("constants", [])) & set(VALUES), fname)
            for sname, d in self.tree.doc["symbols"].items():
                if sname in NAMES:
                    continue
                for spec in d.get("find", []) if isinstance(d, dict) else []:
                    blob = spec.get("pattern", "") + str(spec.get("scope", {}).get("symbol", ""))
                    self.assertFalse(re.search(r"ui/EntityNav|ui/entity_nav\.", blob), sname)
            n = self.L["names"]
            # the NPC case compares with another screen: a captured value, so the qualification (data) refuses it
            image = changed(self.image, [(n["ui/EntityNavNpcTabs"] + 3, b"\x1c")])
            _, constants, features = Resolver(image, self.doc).run()
            self.assertEqual(constants["ui/entity_nav.npc"]["value"], 0x1C)
            self.assertFalse(qualified(image, self.doc, self.sha))
            self.assertTrue(features.get(BASE), "opening the screens (ui.entity_screens) stays on")
            # each probe's code changed (its first byte): the override is off, or (a function another probe calls:
            # the provider, the push, the button) the name still resolves at the same address through that call;
            # ui.entity_screens stays on either way
            captured = {"ui/EntityNavTabs", "ui/EntityNavPush", "ui/EntityNavButton"}
            for name in NAMES:
                with self.subTest(probe=name):
                    spec = self.doc["symbols"][name]["find"][0]
                    self.assertRegex(spec["pattern"].split()[0], r"^[0-9A-F]{2}$")
                    at = n[name] - spec.get("offset", 0)
                    image = changed(self.image, [(at, bytes([self.image.img[at] ^ 0xFF]))])
                    symbols, _, features = Resolver(image, self.doc).run()
                    if name in captured and symbols[name].get("ok"):
                        self.assertTrue(symbols[name]["source"].startswith("captured by"), symbols[name])
                        self.assertEqual(symbols[name]["rva"], n[name])
                    else:
                        self.assertFalse(symbols[name].get("ok"))
                        self.assertFalse(features.get(FEATURE))
                    self.assertTrue(features.get(BASE))

    return EntityScreensNavSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client, args.server))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
