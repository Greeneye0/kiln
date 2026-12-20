# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for kiln.decisions' build-piece producer (kind 32, sigdb feature events.build.pieces,
sigdb/symbols/server.d/decisions-build.json; the rules: native/services/decisions/build_core.h; the binding:
native/services/decisions/build_piece.cpp). These tests never execute a game binary.

What they pin, on every reviewed build (servers 27054986, 27094742, 27235125, 27410843; clients 27054636, 27063612,
27093864, 27234833, 27410447; the client composes the server file unchanged):
- the two placement programs' collect setups, loop heads and the cursor transform selector resolve at the reviewed
  addresses, each unscoped pattern matches once in the whole image, and every capture has the reviewed value;
- no branch in the function lands inside the bytes the hook displaces at either head (14 bytes, whole instructions);
- the hook's registers: r15 is the program's ProgramContext (set from rcx once in the prologue, never written again
  in the function), rbp its frame (set once), and at the block head rsi is the material the three paths right before it
  chose (no other jump reaches the head); the prop head is reached by fall-through only;
- the frame slots the hook reads (ServerCursor, actor, PlayerInput) lie in the block the row iterator fills and nothing
  else in the function writes them; before the head only the collect setup writes the event array's locals;
- each loop reads its count from memory again after the head (an edited count within capacity is what it runs over);
- the selector is a leaf that only reads its arguments and writes the 0x38 bytes at its first one, returning it;
- on server 26430253 / client 26430625 (another block loop) the feature does not resolve.

    KILN_DECISIONS_BUILD_BINARIES=<directory with <side>-<steam build>/<exe> read-only copies> \\
        python3 -I -m unittest tools/sigport/tests/test_decisions_build.py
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
from sigdb_check import Resolver, parse

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_DECISIONS_BUILD_BINARIES"
FRAGMENT = ROOT / "sigdb/symbols/server.d/decisions-build.json"
BINDING = ROOT / "native/services/decisions/build_piece.cpp"
FEATURE = "events.build.pieces"
SELECTOR = "events/BuildCursorTransform"
# directory -> (sha256, block collect, block head, prop collect, prop head, selector), from the static reading
BUILDS = {
    "client-27054636": ("9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c", 0x2DB404, 0x2DB5B6, 0x2DD2D5, 0x2DD33F, 0x21E5E0),
    "client-27063612": ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", 0x2DB404, 0x2DB5B6, 0x2DD2D5, 0x2DD33F, 0x21E5E0),
    "client-27093864": ("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", 0x2DB534, 0x2DB6E6, 0x2DD405, 0x2DD46F, 0x21E710),
    "client-27234833": ("598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", 0x2DB624, 0x2DB7D6, 0x2DD4F5, 0x2DD55F, 0x21E760),
    "client-27410447": ("189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", 0x2DB624, 0x2DB7D6, 0x2DD4F5, 0x2DD55F, 0x21E760),
    "server-27054986": ("d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605", 0xC5F84, 0xC6136, 0xC7E55, 0xC7EBF, 0x3A250),
    "server-27094742": ("3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956", 0xC5F84, 0xC6136, 0xC7E55, 0xC7EBF, 0x3A250),
    "server-27235125": ("41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3", 0xC5F74, 0xC6126, 0xC7E45, 0xC7EAF, 0x3A250),
    "server-27410843": ("8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427", 0xC5FC4, 0xC6176, 0xC7E95, 0xC7EFF, 0x3A2A0),
}
# builds whose block loop has another shape: the feature stays off (fail closed)
OFF = {
    "client-26430625": "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77",
    "server-26430253": "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
}
# the values every reviewed build answers (the binding reads them from sigdb; these only pin the reading). The slots
# are rbp displacements captured unsigned (d8): 0xc8 = -0x38, 0x98 = -0x68, 0xa8 = -0x58.
VALUES = {
    "events/build.block.data": 0x3B0, "events/build.block.count": 0x3B8, "events/build.block.capacity": 0x3C0,
    "events/build.block.event": 0xDE627227, "events/build.block.cursor_slot": 0xC8,
    "events/build.block.actor_slot": 0x98, "events/build.block.input_slot": 0xA8,
    "events/build.prop.data": 0x400, "events/build.prop.count": 0x408, "events/build.prop.capacity": 0x410,
    "events/build.prop.event": 0x92273809, "events/build.prop.cursor_slot": 0xC8,
    "events/build.prop.actor_slot": 0x98, "events/build.prop.input_slot": 0xA8, "events/build.prop.place_mode": 1,
    "events/build.cursor_item": 0x30, "events/build.mode_field": 4, "events/build.mode_at": 0x64,
}
TRANSFORM = 0x38  # bytes the selector writes and both programs consume
PROGRAM_SPAN = 0x1000  # each loop's body lies within this many bytes after its head


def s8(v):
    return v - 0x100 if v >= 0x80 else v


class DecisionsBuildDefinitions(unittest.TestCase):
    """What needs no exe: the fragment's shape and what the binding reads."""

    def test_the_feature_names_every_symbol_and_constant_of_the_fragment(self):
        doc = json.loads(FRAGMENT.read_text())
        self.assertEqual("server", doc["side"])
        feature = doc["features"][FEATURE]
        self.assertEqual(sorted([*doc["symbols"], SELECTOR]), sorted(feature["symbols"]))
        self.assertEqual(sorted(doc["constants"]), sorted(feature["constants"]))
        self.assertEqual(sorted(VALUES), sorted(doc["constants"]))
        for name in feature["constants"]:  # captured per build, never a fixed value
            self.assertEqual({"min_votes": 1}, doc["constants"][name], name)

    def test_the_heads_are_scoped_from_their_collect_setups(self):
        sym = json.loads(FRAGMENT.read_text())["symbols"]
        self.assertEqual({"symbol": "events/BuildBlockCollect", "size": 1024}, sym["events/BuildBlockHead"]["find"][0]["scope"])
        self.assertEqual({"symbol": "events/BuildPropCollect", "size": 256}, sym["events/BuildPropHead"]["find"][0]["scope"])
        for name in ("events/BuildBlockCollect", "events/BuildPropCollect"):
            self.assertNotIn("scope", sym[name]["find"][0], name)

    def test_the_client_composes_the_server_file_unchanged(self):
        self.assertFalse((ROOT / "sigdb/symbols/client.d/decisions-build.json").exists())
        doc = merged(ROOT / "sigdb/symbols/client.json")
        self.assertIn(FEATURE, doc["features"])
        self.assertEqual(json.loads(FRAGMENT.read_text())["features"][FEATURE], doc["features"][FEATURE])

    def test_the_binding_reads_exactly_the_features_constants(self):
        code = BINDING.read_text()
        feature = json.loads(FRAGMENT.read_text())["features"][FEATURE]
        self.assertEqual(sorted(feature["constants"]), sorted(set(re.findall(r'cst\("([^"]+)"', code))))
        self.assertIn(f'ks("{FEATURE}")', code)
        users = sorted(str(p.relative_to(ROOT)) for p in (ROOT / "native").rglob("*.[ch]pp")
                       if '"events/build.' in p.read_text(errors="replace"))
        self.assertEqual(["native/services/decisions/build_piece.cpp"], users)


@unittest.skipUnless(os.environ.get(ENV), f"set {ENV} to the read-only exe copies")
class DecisionsBuildOnEveryBuild(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        import capstone  # the runners with game-exes have it (tools/run --need game-exes)

        cls.cs = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
        cls.cs.detail = True
        cls.x86 = capstone.x86
        base = Path(os.environ[ENV])
        doc = json.loads(FRAGMENT.read_text())
        cls.runs, cls.pdata = {}, {}
        for d, sha in [*((d, v[0]) for d, v in BUILDS.items()), *OFF.items()]:
            side = d.split("-")[0]
            exe = base / d / ("enshrouded_server.exe" if side == "server" else "enshrouded.exe")
            data = exe.read_bytes()
            if hashlib.sha256(data).hexdigest() != sha:
                raise AssertionError(f"{d}: executable identity mismatch")
            img = Image(str(exe))
            cls.runs[d] = (img, *Resolver(img, doc).run())
            cls.pdata[d] = cls.exception_table(data, img)

    # ---- helpers ----
    @staticmethod
    def exception_table(data, img):
        """[(begin, end, unwind)] of the exe's exception table (the headers come from the file: Image maps sections only)."""
        pe = struct.unpack_from("<I", data, 0x3C)[0]
        exc_rva, exc_size = struct.unpack_from("<II", data, pe + 24 + 112 + 3 * 8)  # PE32+: directory 3, exception
        return [struct.unpack_from("<III", img.img, at) for at in range(exc_rva, exc_rva + exc_size, 12)]

    def function_of(self, d, rva):
        """(entry, end): the start of the function whose code holds rva (its chained unwind entries followed back to the
        prologue, which must run on into the part rva is in) and the end of that part."""
        img = self.runs[d][0]
        part = next(((b, e, u) for b, e, u in self.pdata[d] if b <= rva < e), None)
        self.assertIsNotNone(part, f"{d}: no exception table entry holds {rva:#x}")
        begin, end, unwind = part
        while img.img[unwind] >> 3 & 4:  # UNW_FLAG_CHAININFO: the parent's RUNTIME_FUNCTION follows the codes
            codes = img.img[unwind + 2]
            parent = struct.unpack_from("<III", img.img, unwind + 4 + ((codes + 1) & ~1) * 2)
            self.assertEqual(begin, parent[1], f"{d}: the part at {begin:#x} does not follow its parent")
            begin, unwind = parent[0], parent[2]
        return begin, end

    def code(self, img, lo, hi):
        out = list(self.cs.disasm(img.img[lo:hi], lo))
        self.assertTrue(out and out[-1].address + out[-1].size == hi, f"{lo:#x}..{hi:#x} does not decode to its end")
        return out

    def writes(self, ins, reg_names):
        _, written = ins.regs_access()
        return any(ins.reg_name(r) in reg_names for r in written)

    # instructions whose first memory operand is only read (capstone leaves the access flags of SSE stores unset, so a
    # first memory operand counts as written unless the instruction is one of these)
    READS_FIRST = {"cmp", "test", "push", "call", "jmp", "bt", "nop", "comiss", "comisd", "ucomiss", "ucomisd"}

    def mem_writes(self, ins):
        """[(base, disp)] of the memory operands this instruction writes."""
        out = []
        for k, op in enumerate(ins.operands):
            if op.type != self.x86.X86_OP_MEM or ins.mnemonic == "lea":
                continue
            first = k == 0 and ins.mnemonic not in self.READS_FIRST and not ins.mnemonic.startswith("j")
            if op.access & 2 or first:  # CS_AC_WRITE
                out.append((ins.reg_name(op.mem.base) if op.mem.base else None, op.mem.disp))
        return out

    def mem_reads(self, ins, base, disp):
        return any(op.type == self.x86.X86_OP_MEM and op.access & 1 and op.mem.base and ins.reg_name(op.mem.base) == base
                   and op.mem.disp == disp for op in ins.operands)

    # ---- tests ----
    def test_the_feature_resolves_at_the_reviewed_addresses(self):
        for d, (_sha, bc, bh, pc, ph, sel) in BUILDS.items():
            _img, symbols, constants, features = self.runs[d]
            with self.subTest(build=d):
                self.assertTrue(features[FEATURE])
                self.assertEqual(bc, symbols["events/BuildBlockCollect"]["rva"])
                self.assertEqual(bh, symbols["events/BuildBlockHead"]["rva"])
                self.assertEqual(pc, symbols["events/BuildPropCollect"]["rva"])
                self.assertEqual(ph, symbols["events/BuildPropHead"]["rva"])
                self.assertEqual(sel, symbols[SELECTOR]["rva"])
                for name, value in VALUES.items():
                    self.assertEqual(value, constants[name]["value"], name)

    def test_the_feature_stays_off_where_the_block_loop_has_another_shape(self):
        for d in OFF:
            _img, symbols, _constants, features = self.runs[d]
            with self.subTest(build=d):
                self.assertFalse(features[FEATURE])
                self.assertFalse(symbols["events/BuildBlockHead"]["ok"])

    def test_each_unscoped_pattern_is_unique_in_the_whole_image(self):
        doc = json.loads(FRAGMENT.read_text())
        for d in BUILDS:
            img = self.runs[d][0]
            r = Resolver(img, doc)
            for name in ("events/BuildBlockCollect", "events/BuildPropCollect"):
                with self.subTest(build=d, symbol=name):
                    self.assertEqual(1, len(r.scan(parse(doc["symbols"][name]["find"][0]["pattern"])[0], r.text_lo, r.text_hi, limit=100)))

    def test_the_selector_is_a_leaf_that_fills_its_first_argument(self):
        for d, (*_r, sel) in BUILDS.items():
            img = self.runs[d][0]
            with self.subTest(build=d):
                rets, written = 0, set()
                for ins in self.cs.disasm(img.img[sel:sel + 0x100], sel):
                    self.assertNotIn(ins.mnemonic, ("call", "push", "pop", "sub", "lea"), f"{ins.address:#x} {ins.mnemonic} {ins.op_str}")
                    for base, disp in self.mem_writes(ins):
                        self.assertEqual("rcx", base, f"{ins.address:#x} {ins.op_str}")
                        written.add((disp, ins.operands[0].size))
                    if ins.mnemonic == "mov" and ins.op_str == "rax, rcx":
                        written.add("returns rcx")
                    if ins.mnemonic == "ret":
                        rets += 1
                        if rets == 2:
                            break
                self.assertEqual(2, rets)  # two branches (actor state), each a copy and a return
                self.assertEqual({(0, 16), (0x10, 16), (0x20, 16), (0x30, 8), "returns rcx"}, written)
                self.assertEqual(TRANSFORM, max(disp + n for disp, n in (w for w in written if isinstance(w, tuple))))

    def test_an_empty_cursor_places_nothing_in_either_program(self):
        # Item id 0 has no item: the lookup both programs share answers null for it, the block program then leaves the row
        # before its head and the prop loop goes on to the next event. build_core.h leaves such an event to the game
        # without asking a mod: were there a build that places one, that would be a way around a cancel.
        item = f"ecx, dword ptr [rcx + {VALUES['events/build.cursor_item']:#x}]"
        for d, (_sha, bc, bh, pc, ph, _sel) in BUILDS.items():
            img = self.runs[d][0]
            lookups = set()
            for prog, collect, head in (("block", bc, bh), ("prop", pc, ph)):
                with self.subTest(build=d, program=prog):
                    _begin, end = self.function_of(d, head)
                    code = self.code(img, collect, end)
                    reads = [k for k, i in enumerate(code[:-1]) if i.mnemonic == "mov" and i.op_str == item and code[k + 1].mnemonic == "call"]
                    self.assertEqual(1, len(reads), "the program reads its cursor's item in more than one place")
                    call, keep, test, leave = code[reads[0] + 1:reads[0] + 5]
                    at = call.address
                    self.assertEqual(["call", "mov", "test", "je"], [i.mnemonic for i in (call, keep, test, leave)])
                    self.assertEqual("rax, rax", test.op_str)
                    self.assertTrue(keep.op_str.endswith(", rax"), keep.op_str)
                    lookups.add(call.operands[0].imm)
                    to = leave.operands[0].imm
                    if prog == "block":  # before the head, and past the whole loop: the head is never reached
                        self.assertTrue(collect < at < head)
                        back = max(i.address for i in code if i.mnemonic == "jb" and head < i.operands[0].imm < head + 0x40)
                        self.assertTrue(to > back, hex(to))
                    else:  # in the loop: on to the next event (inc index; cmp index, count; jb)
                        self.assertTrue(at > head)
                        self.assertEqual(["inc", "cmp", "jb"], [i.mnemonic for i in self.code(img, to, end)[:3]])
            with self.subTest(build=d, lookup=sorted(map(hex, lookups))):
                self.assertEqual(1, len(lookups))
                body = []
                for i in self.cs.disasm(img.img[min(lookups):min(lookups) + 0x40], min(lookups)):
                    body.append(i)
                    if i.mnemonic == "ret" and len([x for x in body if x.mnemonic == "ret"]) == 2:
                        break
                zero = next(k for k, i in enumerate(body) if i.mnemonic == "test")
                self.assertEqual(("ecx, ecx", "je"), (body[zero].op_str, body[zero + 1].mnemonic))
                self.assertFalse(any(self.writes(i, {"ecx", "rcx"}) or i.mnemonic == "call" for i in body[:zero]))
                null = [i for i in body if i.address >= body[zero + 1].operands[0].imm]
                self.assertEqual(["xor eax, eax", "add", "ret"], [f"{null[0].mnemonic} {null[0].op_str}", *(i.mnemonic for i in null[1:])])

    def test_the_hook_registers_and_slots_hold_at_each_head(self):
        for d, (_sha, bc, bh, pc, ph, _sel) in BUILDS.items():
            img, _symbols, constants, _f = self.runs[d]
            for prog, collect, head in (("block", bc, bh), ("prop", pc, ph)):
                with self.subTest(build=d, program=prog):
                    begin, end = self.function_of(d, head)
                    self.assertEqual(begin, self.function_of(d, collect)[0])
                    before = self.code(img, begin, head)
                    body = before + self.code(img, head, end)  # the row loop comes back to the head from below
                    # the prologue: push rbp; push r15; lea rbp, [rsp - X]; ...; mov r15, rcx; nothing else in the body
                    # writes them (the epilogue's pops aside)
                    r15 = [i for i in body if self.writes(i, {"r15", "r15d", "r15w", "r15b"}) and i.mnemonic not in ("push", "pop")]
                    self.assertEqual(["mov r15, rcx"], [f"{i.mnemonic} {i.op_str}" for i in r15])
                    rbp = [i for i in body if self.writes(i, {"rbp", "ebp", "bp", "bpl"}) and i.mnemonic not in ("push", "pop")]
                    self.assertEqual(["lea"], [i.mnemonic for i in rbp])
                    self.assertTrue(rbp[0].address < r15[0].address < collect)
                    # the row iterator fills the frame block [rbp+base, rbp+base+size) the slots are in
                    slots = [s8(constants[f"events/build.{prog}.{k}"]["value"]) for k in ("cursor_slot", "actor_slot", "input_slot")]
                    fill = [(i, n) for i, n in zip(before, before[1:]) if i.mnemonic == "mov" and i.op_str.startswith("r8d, ")
                            and n.mnemonic == "lea" and n.op_str.startswith("rdx, [rbp")]
                    self.assertTrue(fill)
                    size = fill[0][0].operands[1].imm
                    base = fill[0][1].operands[1].mem.disp
                    for slot in slots:
                        self.assertTrue(base <= slot and slot + 8 <= base + size, (hex(base), hex(size), hex(slot)))
                    # nothing writes the slots directly, and only the collect setup writes the array's locals
                    locals_ = {constants[f"events/build.{prog}.{k}"]["value"] for k in ("data", "count", "capacity")}
                    for i in body:
                        for wbase, disp in self.mem_writes(i):
                            if wbase != "rbp":
                                continue
                            self.assertNotIn(disp, slots, f"{i.address:#x} {i.mnemonic} {i.op_str}")
                            if disp in locals_ and i.address < head:
                                self.assertTrue(collect <= i.address, f"{i.address:#x} {i.mnemonic} {i.op_str}")

    def test_only_the_material_paths_reach_the_block_head_and_the_prop_head_falls_through(self):
        for d, (_sha, _bc, bh, _pc, ph, _sel) in BUILDS.items():
            img = self.runs[d][0]
            for prog, head, sources in (("block", bh, {bh - 10, bh - 5}), ("prop", ph, set())):
                with self.subTest(build=d, program=prog):
                    begin, end = self.function_of(d, head)
                    jumps = {i.address for i in self.code(img, begin, end)
                             if i.group(self.x86.X86_GRP_JUMP) and i.operands and i.operands[0].type == self.x86.X86_OP_IMM
                             and i.operands[0].imm == head}
                    self.assertEqual(sources, jumps)
                    if prog == "block":  # mov rsi, [rax+8]; jmp; mov rsi, r14; jmp; mov rsi, rbx: every path sets rsi
                        self.assertEqual(bytes.fromhex("488B7008EB08498BF6EB03488BF3"), img.img[head - 14:head])

    def test_no_branch_lands_in_the_bytes_the_hook_displaces(self):
        # the Gate writes a 5-byte jmp rel32 (near trampoline) or a 14-byte absolute jump (far) over whole instructions
        # at the head (safetyhook relocates what it moves, relative branches included); a branch from the function into
        # those bytes after the patch would run half an instruction
        for d, (_sha, _bc, bh, _pc, ph, _sel) in BUILDS.items():
            img = self.runs[d][0]
            for prog, head in (("block", bh), ("prop", ph)):
                with self.subTest(build=d, program=prog):
                    begin, end = self.function_of(d, head)
                    span = 0
                    for i in self.code(img, head, end):
                        if span >= 14:
                            break
                        span += i.size
                    inside = [f"{i.address:#x} {i.mnemonic} {i.op_str}" for i in self.code(img, begin, end)
                              if (i.group(self.x86.X86_GRP_JUMP) or i.group(self.x86.X86_GRP_CALL)) and i.operands
                              and i.operands[0].type == self.x86.X86_OP_IMM and head < i.operands[0].imm < head + span]
                    self.assertEqual([], inside)
                    self.assertFalse(any(head < b < head + span for b, _e, _u in self.pdata[d]))

    def test_each_loop_reads_its_count_again_after_the_head(self):
        for d, (_sha, _bc, bh, _pc, ph, _sel) in BUILDS.items():
            img, _symbols, constants, _f = self.runs[d]
            for prog, head in (("block", bh), ("prop", ph)):
                with self.subTest(build=d, program=prog):
                    count = constants[f"events/build.{prog}.count"]["value"]
                    _begin, end = self.function_of(d, head)
                    after = self.code(img, head, min(end, head + PROGRAM_SPAN))
                    self.assertTrue(self.mem_reads(after[0], "rbp", count))  # the head itself
                    again = [i for i in after[1:] if self.mem_reads(i, "rbp", count)]
                    self.assertTrue(again, "the loop's bound is read once only")
                    for i in after:  # and the loop never writes the count or the data pointer itself
                        for wbase, disp in self.mem_writes(i):
                            self.assertFalse(wbase == "rbp" and disp in (count, constants[f"events/build.{prog}.data"]["value"]),
                                             f"{i.address:#x} {i.mnemonic} {i.op_str}")


if __name__ == "__main__":
    unittest.main()
