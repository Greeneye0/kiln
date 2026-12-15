#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Statically qualify EMF's remote client messages (emf.net_client) on an explicit read-only client exe copy.

    python3 -I native/plugins/emf/tests/emf_net_client_sigdb_test.py --client <enshrouded.exe>

Requires Capstone. No game code is run and no file is mutated. api_net_client.cpp hooks the client's ChatLogAdd and
ClientOutboxFlush and calls ChatClientSend with the GameClient's chat system, GameClient+emf/gc.chat. Checked here:
the names resolve once on this client; emf/gc.chat is the slot the game's own ClientOutboxFlush loads the chat system
from before its calls (0xf8); emf/chat_add.value (since 0.2.0-dev.32.16) is where ChatLogAdd's own early-out writes
its result's u32 (4: api_net_client.cpp compiled in +4 before), and losing its capture turns off emf.net_client and
nothing else; the feature's qualification (data, sigdb::qualified; the plugin asks
KilnApi.feature("qualified/emf.net_client")) names this exe, with the values measured on it; the plugin compiles in
no SHA, no slot and no result offset.
"""
import argparse
import copy
import hashlib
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

FEATURE = "emf.net_client"
# client 26430625, 27054636, 27063612 (0.2.0-dev.32.6) and 27093864: ChatClientSend, ClientOutboxFlush and ChatLogAdd are the same
# instructions on both (relocations aside)
BUILDS = {"5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77":
          {"emf/ChatClientSend": 0xEB1220, "emf/ClientOutboxFlush": 0x871EF0, "chat/ChatLogAdd": 0xE6E1C0},
          "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c":
          {"emf/ChatClientSend": 0xED1070, "emf/ClientOutboxFlush": 0x878310, "chat/ChatLogAdd": 0xE8DB80},
          # client hotfix 27063612: 27054636's code moved
          "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d":
          {"emf/ChatClientSend": 0xED1B50, "emf/ClientOutboxFlush": 0x8782D0, "chat/ChatLogAdd": 0xE8E660},
          # client hotfix 27093864: 27063612's code moved
          "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33":
          {"emf/ChatClientSend": 0xED21E0, "emf/ClientOutboxFlush": 0x8783D0, "chat/ChatLogAdd": 0xE8ECF0},
          # client 27234833: 27093864's code moved
          "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6":
          {"emf/ChatClientSend": 0xED2510, "emf/ClientOutboxFlush": 0x8787C0, "chat/ChatLogAdd": 0xE8F020},
          "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478":
          {"emf/ChatClientSend": 0xED25E0, "emf/ClientOutboxFlush": 0x878850, "chat/ChatLogAdd": 0xE8F0F0}}


def cases(client):
    class EmfNetClientSigdbTest(unittest.TestCase):
        @classmethod
        def setUpClass(cls):
            cls.image = Image(client)
            with client.open("rb") as stream:
                cls.sha = hashlib.file_digest(stream, "sha256").hexdigest()
            cls.tree = Tree(ROOT / "sigdb" / "symbols" / "client.json")
            cls.full = Resolver(cls.image, cls.tree.doc)
            cls.symbols, cls.constants, cls.features = cls.full.run()

        def test_pinned_image(self):
            self.assertIn(self.sha, BUILDS, "client 26430625, 27054636, 27063612, 27093864, 27234833 or 27410447")

        def test_resolution_and_the_chat_slot(self):
            self.assertIn(FEATURE, self.tree.doc["features"])
            self.assertTrue(self.features.get(FEATURE), FEATURE)
            for name, want in BUILDS[self.sha].items():
                with self.subTest(symbol=name):
                    self.assertEqual(self.symbols[name]["rva"], want)
            self.assertEqual(self.constants["emf/gc.chat"]["value"], 0xF8)
            # the slot is the one the game's own flush loads its chat system from (rcx = the GameClient)
            flush = BUILDS[self.sha]["emf/ClientOutboxFlush"]
            md = Cs(CS_ARCH_X86, CS_MODE_64)
            code = list(md.disasm(self.image.img[flush:flush + 0x30], flush))
            self.assertEqual([(i.mnemonic, i.op_str) for i in code[5:8]],
                             [("mov", "rsi, rcx"), ("lea", "rdx, [rbp + 0x418]"), ("mov", "rcx, qword ptr [rcx + 0xf8]")])

        def test_chat_add_result(self):
            # ChatLogAdd's early-out fills the result it returns: the u32 at emf/chat_add.value, then the code byte at +0
            self.assertEqual(self.constants["emf/chat_add.value"], {"ok": True, "value": 4, "source": "1 captures agree"})
            add = BUILDS[self.sha]["chat/ChatLogAdd"]
            md = Cs(CS_ARCH_X86, CS_MODE_64)
            code = list(md.disasm(self.image.img[add + 0x28:add + 0x31], add + 0x28))
            self.assertEqual([(i.mnemonic, i.op_str) for i in code],
                             [("mov", "dword ptr [rcx + 4], ebp"), ("mov", "rax, rcx"), ("mov", "byte ptr [rcx], 0x12")])
            # ... and its success path writes the same field (r13 = the result)
            code = list(md.disasm(self.image.img[add + 0x36A:add + 0x372], add + 0x36A))
            self.assertEqual([(i.mnemonic, i.op_str) for i in code],
                             [("mov", "dword ptr [r13 + 4], ebp"), ("mov", "byte ptr [r13], bpl")])

        def test_lost_result_capture_turns_off_net_client_only(self):
            lost = "@emf/ChatLogAdd.result"
            doc = copy.deepcopy(self.tree.doc)
            doc["symbols"][lost]["find"][0]["pattern"] = "DE AD BE EF 11 22 33 44 55 66 77 88"
            again = Resolver(self.image, doc)
            for name, r in self.symbols.items():  # no whole-exe rescans for the unchanged names
                if name != lost and name in doc["symbols"]:
                    again.symbols[name], again.state[name] = r, 2
            again.const_votes = {n: [v for v in votes if not v[1].startswith(lost + ".")]
                                 for n, votes in copy.deepcopy(self.full.const_votes).items()}
            again.sym_votes = copy.deepcopy(self.full.sym_votes)
            _syms, consts, feats = again.run()
            self.assertFalse(consts["emf/chat_add.value"]["ok"])
            moved = sorted(n for n, on in feats.items() if on != self.features.get(n))
            self.assertEqual(moved, [FEATURE])

        def test_qualification_is_data(self):
            gate = self.tree.doc["features"][FEATURE]["qualification"]
            shas = [b["exe_sha256"] for b in gate["builds"]]
            self.assertIn(self.sha, shas)
            self.assertEqual(len(shas), len(set(shas)))
            measured = next(b for b in gate["builds"] if b["exe_sha256"] == self.sha)["constants"]
            self.assertEqual(measured, {"emf/gc.chat": 0xF8, "emf/chat_add.value": 4})
            source = (ROOT / "native/plugins/emf/src/api_net_client.cpp").read_text(encoding="utf-8")
            self.assertEqual(re.findall(r'"([0-9a-f]{64})"', source), [], "no exe SHA in the plugin")
            self.assertIn('kstr("qualified/emf.net_client")', source)
            self.assertNotIn("gc + 0xF8", source)
            self.assertIn('kstr("emf/gc.chat")', source)
            self.assertNotRegex(source, r"out \+ \d", "no result offset in the plugin")
            self.assertIn('kstr("emf/chat_add.value")', source)

    return EmfNetClientSigdbTest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, required=True)
    args = parser.parse_args()
    suite = unittest.defaultTestLoader.loadTestsFromTestCase(cases(args.client))
    return 0 if unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
