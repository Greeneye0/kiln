#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Issues 176 and 265: read-only qualification of the shipped client selector contracts. No game execution."""
import argparse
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
from capstone import Cs, CS_ARCH_X86, CS_MODE_64
from peimg import Image
from sides import compose
from sigdb_check import Resolver, parse

BUILDS = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77":
        (26430625, 0x40e5d0, 0x40dfe0, 0x40c150, 0x40c320, 0x40cf00, 0xbe5150, 0xe94470, 0xe86770,
         0x3afa7a, 0x3afb07, 0x2bce29, 0x2bd19a, 0xb35d7d, 0xbe603f, 0x648, 0x31b48,
         [0x2b484b, 0x2bce29, 0x3a9617, 0x3ade49, 0x3afa7a, 0x3afb07, 0x3afcd3]),
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c":
        (27054636, 0x413780, 0x413190, 0x411300, 0x4114d0, 0x4120b0, 0xbef940, 0xeb3e50, 0xea6140,
         0x3b441b, 0x3b441b, 0x2bfc66, 0x2bffd7, 0xb3c6cd, 0xbf082f, 0xa20, 0x320b0,
         [0x2b760b, 0x2bfc66, 0x3adec7, 0x3b2709, 0x3b441b, 0x3b45dd]),
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d":
        (27063612, 0x413780, 0x413190, 0x411300, 0x4114d0, 0x4120b0, 0xbef8e0, 0xeb4930, 0xea6c20,
         0x3b441b, 0x3b441b, 0x2bfc66, 0x2bffd7, 0xb3c66d, 0xbf07cf, 0xa20, 0x320b0,
         [0x2b760b, 0x2bfc66, 0x3adec7, 0x3b2709, 0x3b441b, 0x3b45dd]),
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33":
        (27093864, 0x4138b0, 0x4132c0, 0x411430, 0x411600, 0x4121e0, 0xbefe40, 0xeb4fc0, 0xea72b0,
         0x3b454b, 0x3b454b, 0x2bfd96, 0x2c0107, 0xb3cbbd, 0xbf0d2f, 0xa20, 0x320b0,
         [0x2b773b, 0x2bfd96, 0x3adff7, 0x3b2839, 0x3b454b, 0x3b470d]),
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6":
        (27234833, 0x413a10, 0x413420, 0x411590, 0x411760, 0x412340, 0xbf00c0, 0xeb52f0, 0xea75e0,
         0x3b46ab, 0x3b46ab, 0x2bfe86, 0x2c01f7, 0xb3ce2d, 0xbf0faf, 0xa20, 0x320b0,
         [0x2b782b, 0x2bfe86, 0x3ae157, 0x3b2999, 0x3b46ab, 0x3b486d]),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478":
        (27410447, 0x413a10, 0x413420, 0x411590, 0x411760, 0x412340, 0xbf0190, 0xeb53c0, 0xea76b0,
         0x3b46ab, 0x3b46ab, 0x2bfe86, 0x2c01f7, 0xb3cefd, 0xbf107f, 0xa20, 0x320b0,
         [0x2b782b, 0x2bfe86, 0x3ae157, 0x3b2999, 0x3b46ab, 0x3b486d]),
}
NAMES = ["tools/MaterialSelector", "ui/AmmoFinalizer", "ui/AmmoPick", "ui/AmmoCycle", "ui/AmmoSelectAction",
         "ui/AmmoListDraw", "ui/AmmoItemLookup", "ui/AmmoItemMap", "ui/AmmoSelectReturn", "ui/AmmoCycleReturn",
         "ui/AmmoEventWishReturn", "ui/AmmoCycleEventCount", "ui/AmmoCycleWatch", "ui/AmmoListRevealRead"]

class AmmoBuilds(unittest.TestCase):
    def clients(self):
        doc = next(d for n, d, _ in compose("client") if n == "tools-presentation.json")
        for path in self.paths:
            sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
            self.assertIn(sha, BUILDS)
            row = BUILDS[sha]
            image = Image(path)
            resolver = Resolver(image, doc)
            symbols, constants, features = resolver.run()
            yield sha, row, image, resolver, doc, symbols, constants, features

    def test_unique_patterns_and_measured_qualification(self):
        for sha, row, image, resolver, doc, symbols, constants, features in self.clients():
            with self.subTest(build=row[0]):
                for name, rva in zip(NAMES, row[1:15]):
                    self.assertTrue(symbols[name]["ok"], name)
                    self.assertEqual(symbols[name]["rva"], rva, name)
                for name in ("tools/MaterialSelectorBody", "tools/MaterialSelectorDone"):
                    self.assertEqual(symbols[name]["rva"], row[1]+(0x23 if name.endswith("Body") else 0xa8a))
                for name, definition in doc["symbols"].items():
                    if not (name.startswith("ui/") or name.startswith("@ui/") or name.startswith("tools/MaterialSelector")):
                        continue
                    matches = 0
                    for strategy in definition["find"]:
                        lo, hi = resolver.text_lo, resolver.text_hi
                        if "scope" in strategy:
                            lo = symbols[strategy["scope"]["symbol"]]["rva"]
                            hi = lo+strategy["scope"]["size"]
                        hits = resolver.scan(parse(strategy["pattern"])[0], lo, hi, limit=100)
                        self.assertLessEqual(len(hits), 1, (name, hits))
                        matches += len(hits)
                    self.assertGreater(matches, 0, name)
                for feature in ("ui.ammo.list", "ui.ammo.pick", "ui.ammo.reveal", "ui.ammo.cursor", "ui.ammo.trace",
                                "ui.ammo.catalog", "ui.ammo.context"):
                    self.assertTrue(features[feature], feature)
                for feature in ("ui.ammo.list", "ui.ammo.pick"):
                    gate = doc["features"][feature]
                    builds = gate["qualification"]["builds"]
                    self.assertCountEqual([b["exe_sha256"] for b in builds], BUILDS.keys())
                    q = next(b for b in builds if b["exe_sha256"] == sha)
                    self.assertCountEqual(q["constants"].keys(), gate["constants"])
                    self.assertEqual(q["steam_build"], row[0])
                    for name, value in q["constants"].items():
                        self.assertTrue(constants[name]["ok"], name)
                        self.assertEqual(constants[name]["value"], value, name)
                self.assertEqual(constants["ui/ammo.group_stride"]["value"], row[15])
                self.assertEqual(constants["ui/ammo.group_selected"]["value"], row[15]-0x20)
                self.assertEqual(constants["ui/ammo.group_valid"]["value"], row[15]-0x18)
                self.assertEqual(constants["ui/ammo.group_active"]["value"], row[15]*7)
                self.assertEqual(constants["ui/ammo.groups"]["value"], 0x14fd0)
                self.assertEqual(constants["ui/ammo.cycle_count"]["value"], 0x2fe8)
                self.assertEqual(constants["ui/ammo.reveal_time"]["value"], row[16])
                record = json.loads((ROOT/f"sigdb/builds/client/{sha}.json").read_text())
                self.assertTrue(record["verified"])
                for feature in ("ui.ammo.list","ui.ammo.pick","ui.ammo.reveal"):
                    self.assertTrue(record["features"][feature],feature)
                for name in doc["constants"]:
                    self.assertEqual(int(record["constants"][name],16),constants[name]["value"],name)
                print(f"client {row[0]}: every applicable ammo pattern unique; seven features and measured constants resolve")

    def test_selector_mid_registers_and_all_exits(self):
        for _, row, image, _, _, _, _, _ in self.clients():
            with self.subTest(build=row[0]):
                fn, body, done = row[1], row[1]+0x23, row[1]+0xa8a
                code = list(Cs(CS_ARCH_X86, CS_MODE_64).disasm(image.img[fn:fn+0xac6], fn))
                at = {i.address: i for i in code}
                self.assertEqual(at[body].op_str, f"r15, [rcx + {row[15]-0x10:#x}]")
                self.assertEqual(at[done].op_str, "rbx, qword ptr [rsp + 0x1d0]")
                pre = [i for i in code if i.address < body]
                self.assertFalse([i for i in pre if i.mnemonic.startswith("j") or i.mnemonic == "call"])
                self.assertFalse([i for i in pre if i.op_str.split(",")[0] in ("rcx", "rdx", "r8", "r8b")])
                middle = [i for i in code if body <= i.address < done]
                self.assertEqual([(i.mnemonic,i.op_str) for i in middle if i.op_str.split(",")[0] in ("rsi","esi")
                                  and i.mnemonic not in ("cmp","test")], [("mov","rsi, rcx")])
                self.assertFalse([i for i in middle if i.mnemonic in ("push","pop") or i.op_str.split(",")[0] == "rsp"])
                rets = [i.address for i in code if i.mnemonic == "ret"]
                self.assertEqual(rets, [done+0x1a])
                targets = {int(i.op_str,16) for i in code if i.mnemonic.startswith("j") and i.op_str.startswith("0x")}
                tables = [int(m,16) for i in code for m in re.findall(r"\+ (0x[0-9a-f]+)\]",i.op_str)
                          if fn < int(m,16) < fn+0xc00 and i.mnemonic == "mov" and "*4" in i.op_str]
                self.assertEqual(len(tables),4)
                for table in tables:
                    for k in range(64):
                        value = struct.unpack_from("<I",image.img,table+4*k)[0]
                        if not fn <= value < fn+0xac6: break
                        targets.add(value)
                self.assertFalse([t for t in targets if body<t<body+7 or done<t<=rets[0]])
                # Another mod's entry scan and finalizer redirect remain intact: hooks are after its 35-byte prefix.
                self.assertGreaterEqual(body-fn,35)
                self.assertEqual(image.img[fn+0xa76],0xe8)
                self.assertEqual(fn+0xa7b+struct.unpack_from("<i",image.img,fn+0xa77)[0],row[2])

    def test_pick_cycle_reveal_and_shared_user_call(self):
        for _, row, image, resolver, _, _, _, _ in self.clients():
            with self.subTest(build=row[0]):
                pick, cycle, stride = row[3], row[4], row[15]
                calls = []
                for m in re.finditer(b"\xe8",image.text):
                    r = image.text_va+m.start()
                    if r+5<resolver.text_hi and r+5+struct.unpack_from("<i",image.img,r+1)[0] == pick:
                        calls.append(r+5)
                self.assertEqual(calls,row[17])
                for ret in row[9:12]:
                    self.assertEqual(image.img[ret-5],0xe8)
                    self.assertEqual(ret+struct.unpack_from("<i",image.img,ret-4)[0],pick)
                self.assertNotIn(row[11],row[9:11],"automatic event pick never reveals a mod row")
                if row[0] != 26430625:
                    self.assertEqual(row[9],row[10],"absolute and relative wishes share one pick call")
                    # Both input branches converge on the shared call. Cycle resolves through the group's row list.
                    # the branches' block starts 0xdc before the shared call and jumps to 0x1b before it (27054636 0x3b433f/0x3b4400)
                    code = list(Cs(CS_ARCH_X86,CS_MODE_64).disasm(image.img[row[9]-0xdc:row[9]],row[9]-0xdc))
                    self.assertIn(("jmp",hex(row[9]-0x1b)),[(i.mnemonic,i.op_str) for i in code])
                    self.assertIn(("call",hex(cycle)),[(i.mnemonic,i.op_str) for i in code])
                # Negative cycling wraps with unsigned division, positive cycling modulo row count; both store the cursor.
                code = list(Cs(CS_ARCH_X86,CS_MODE_64).disasm(image.img[cycle:cycle+0xb0],cycle))
                self.assertEqual(sum(i.mnemonic == "div" for i in code),2)
                self.assertIn(("mov",f"qword ptr [r10 + {stride-0x20:#x}], r8"),[(i.mnemonic,i.op_str) for i in code])
                self.assertIn(b"\x8b\x44\x24\x28\x89\x82\x98\x00\x00\x00\x44\x89\x8a\x9c\x00\x00\x00",
                              image.img[pick:pick+0xb0],"native wish still writes the version and selected item only")

    def test_hook_abi_fingerprints(self):
        from abifp import compute, to_dict
        expected = None
        for _, row, image, _, _, _, _, _ in self.clients():
            fingerprints = [to_dict(compute(lambda a,n:image.img[a:a+n],row[index])) for index in (1,2,3,5,6)]
            if expected is None: expected = fingerprints
            self.assertEqual(fingerprints,expected,f"client {row[0]}")
            # A jump-table tail / 300-instruction truncation is not a complete argument proof. The tests above
            # separately enumerate the pick's wishes and selector exits instead of declaring those passes complete.
            self.assertTrue(fingerprints[0].get("truncated"))
            self.assertEqual(fingerprints[1]["stack"],["0x28","0x30"])
            self.assertEqual(fingerprints[3]["stack"],["0x28","0x30","0x38","0x40"])

    def test_catalog_backpack_and_row_layout(self):
        source = (ROOT/"native/services/tools/ammo_runtime.inl").read_text()
        for sha, row, image, _, _, _, _, _ in self.clients():
            with self.subTest(build=row[0]):
                ts = json.loads((ROOT/f"sigdb/types/client/{sha}.json").read_text())["types"]
                by = {t["qualifiedName"]:t for t in ts}
                def offset(t,n): return next(f["offset"] for f in by[t]["fields"] if f["name"] == n)
                for name,size in (("keen::ecs::InventorySetup",84),("keen::ecs::Inventory",96),("keen::ItemStack",12)):
                    self.assertEqual(by[name]["size"],size)
                # ammo_inventory_layout will refuse the reader if any copied field moved or changed width.
                setup = by["keen::ecs::InventorySetup"]["fields"]
                self.assertEqual({f["name"]: (f["offset"], by[f["type"]]["size"]) for f in setup}, {
                    "linksEntities": (0, 64), "linksCategories": (64, 16), "inventoryFlags": (80, 1),
                    "genericSlotCount": (81, 1), "availableSlotCount": (82, 1), "isInitialized": (83, 1),
                })
                self.assertEqual(offset("keen::ecs::ClientPlayerInputData","inventoryStockCycleAction"),152)
                self.assertEqual(offset("keen::ecs::InventoryStockCycleAction","selectedItemId"),4)
                cats = {v["name"]:v["value"] for v in by["keen::InventoryCategory"]["values"]}
                self.assertEqual((cats["Generic"],cats["Virtual"]),(4,5))
                # Runtime's unchanged item-registry adapters must match on each client, not only resolve a name.
                for var,index in (("lookup",7),("map",8)):
                    patterns = re.findall(r'!qualify_layout\(\s*' + var + r'\s*,\s*"([^"]+)"', source)
                    self.assertEqual(len(patterns), 1, f"expected one read-only layout check for {var}")
                    rx,_,length = parse(patterns[0]);rva=row[index]
                    self.assertIsNotNone(rx.fullmatch(image.img[rva:rva+length]),var)
                # The original lookup must use the same map that startup validated, including on clients with Find.
                call = row[7] + 21
                self.assertEqual(image.img[call], 0xe8)
                self.assertEqual(call + 5 + struct.unpack_from("<i", image.img, call+1)[0], row[8])
                # ItemInfo is absent from these compact reflection exports; qualify its category and subtype
                # against the selector's own catalog routing, rather than inventing reflected fields.
                selector = image.img[row[1]:row[1]+0xac6]
                decoded = list(Cs(CS_ARCH_X86,CS_MODE_64).disasm(selector,row[1]))
                routing = [(i.mnemonic,i.op_str) for i in decoded]
                self.assertIn(("movzx","edx, byte ptr [r15 + 0xcc]"),routing)
                self.assertIn(("movzx","ecx, byte ptr [r15 + 0xcd]"),routing)
                self.assertIn(("mov","rdx, qword ptr [rbx + 0x50]"),routing)
                # Each selector row remains {u32 item, 12B source, u64 count}. Enumeration zeroes count at +16.
                self.assertIn(("lea","rcx, [rcx + 0x18]"),[(i.mnemonic,i.op_str) for i in decoded])
                self.assertIn(("mov","qword ptr [rax + rcx - 8], rbp"),[(i.mnemonic,i.op_str) for i in decoded])
                # The builder's row-adder proves data/count/capacity at +0/+8/+16 and 24-byte rows with count +16.
                call = row[1]+0x1ba
                self.assertEqual(image.img[call],0xe8)
                add = call+5+struct.unpack_from("<i",image.img,call+1)[0]
                adder = [(i.mnemonic,i.op_str) for i in Cs(CS_ARCH_X86,CS_MODE_64).disasm(image.img[add:add+0x130],add)]
                for instruction in (("mov","rdx, qword ptr [rdi + 8]"),("lea","r8, [rdi + 0x10]"),
                                    ("mov","rax, qword ptr [rdi]"),("mov","qword ptr [rcx + 0x10], rbp")):
                    self.assertIn(instruction,adder)
                finalizer = [(i.mnemonic,i.op_str) for i in Cs(CS_ARCH_X86,CS_MODE_64).disasm(image.img[row[2]:row[2]+0x590],row[2])]
                self.assertIn(("mov","rcx, qword ptr [r9 + 0x78]"),finalizer)
                mapped = [(i.mnemonic,i.op_str) for i in Cs(CS_ARCH_X86,CS_MODE_64).disasm(image.img[row[8]:row[8]+0x70],row[8])]
                self.assertIn(("mov","r10, qword ptr [r9 + 0x28]"),mapped)

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client",action="append",required=True)
    AmmoBuilds.paths = parser.parse_args().client
    unittest.main(argv=[sys.argv[0]],verbosity=2)
